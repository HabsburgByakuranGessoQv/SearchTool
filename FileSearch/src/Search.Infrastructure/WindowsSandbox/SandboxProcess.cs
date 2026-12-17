using System.ComponentModel;
using System.Collections;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.Reading;
using static Search.Infrastructure.Runtime.ReaderFaultPolicy;

namespace Search.Infrastructure.WindowsSandbox;

internal sealed record SandboxOutcome(int ExitCode, string? Failure);
internal sealed record SandboxTextSlice(string Text, bool HasMore);
internal sealed class ReaderUnavailableException() : IOException("读取组件暂不可用，请稍后重试。");

/// <summary>Privileges and process-tree budgets are independent and both fail closed.</summary>
[SupportedOSPlatform("windows")]
internal sealed class SandboxProcess : IDisposable
{
    // Concurrent worker profiles can grant access to the same staged assets.
    private static readonly object GrantGate = new();
    private readonly string profile = "FileSearch.Reader." + Guid.NewGuid().ToString("N");
    private readonly List<(string Path, bool Directory, FileSystemAccessRule Rule)> grants = [];
    private readonly WorkerReservation reservation;
    private readonly bool restrictChildProcesses;
    private readonly object workerGate = new();
    private bool running, exitConfirmed = true, disposeRequested, disposeStarted, cleanupUncertain, cleanupComplete, profileAttempted, profileOwned;
    private bool scratchCreationUncertain, grantUncertain;
    private string? scratchCandidate;
    private FileStream? javaBootstrapPin;
    private SafeKernelHandle? retainedJob, retainedProcess, retainedThread;
    private readonly List<PipeProbe> retainedPipeProbes = [];
    private Native.ProcessInformation createdInfo;
    private IntPtr sid;
    private readonly string scratchRoot;
    public string ScratchDirectory { get; }
    internal static string DefaultScratchRoot => Path.Combine(Path.GetTempPath(), "FileSearch", "SandboxWorkspace");

    internal bool WorkerExitConfirmed { get { lock (workerGate) return !running && exitConfirmed; } }
    internal bool StagingCleanupAllowed { get { lock (workerGate) return !running && exitConfirmed && cleanupComplete; } }

    public SandboxProcess(string? temporaryRoot = null, WorkerReservation? reservation = null, bool restrictChildProcesses = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        this.restrictChildProcesses = restrictChildProcesses;
        this.reservation = reservation ?? WorkerReservation.Acquire();
        this.reservation.Bind(this);
        try
        {
            scratchRoot = LocalSourcePathPolicy.Validate(temporaryRoot ?? DefaultScratchRoot);
            profileAttempted = true;
            var result = Native.CreateAppContainerProfile(profile, profile, "FileSearch document reader", IntPtr.Zero, 0, out sid);
            if (result != 0) throw new COMException("Unable to create reader profile.", result);
            profileOwned = true;
            CreatePrivateDirectory(scratchRoot);
            var scratch = Path.Combine(scratchRoot, Guid.NewGuid().ToString("N"));
            scratchCandidate = scratch;
            scratchCreationUncertain = true;
            CreatePrivateDirectory(scratch, requireNew: true);
            ScratchDirectory = scratch;
            scratchCreationUncertain = false;
            Grant(ScratchDirectory, FileSystemRights.Modify, directory: true);
            SetLowIntegrity(ScratchDirectory);
        }
        catch (Exception original)
        {
            try { Dispose(); }
            catch (Exception cleanup) { ThrowReadCleanupFailure(original, cleanup, CancellationToken.None); throw; }
            throw;
        }
    }

    public static void CreatePrivateDirectory(string path, bool requireNew = false)
    {
        var full = LocalSourcePathPolicy.Validate(path);
        var parent = Path.GetDirectoryName(full) ?? throw new IOException("Private reader directory needs a parent.");
        if (string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full)!), StringComparison.OrdinalIgnoreCase))
            throw new IOException("A volume root cannot be a private reader directory.");
        LocalSourcePathPolicy.Validate(parent);
        if (!Native.GetVolumeInformation(Path.GetPathRoot(full)!, null, 0, out _, out _, out var volumeFlags, null, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect private reader volume.");
        if ((volumeFlags & 0x8) == 0)
            throw new UnauthorizedAccessException("Private reader directory requires persistent access controls.");
        Directory.CreateDirectory(parent);
        LocalSourcePathPolicy.Validate(parent);
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("No Windows identity");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var bytes = security.GetSecurityDescriptorBinaryForm();
        var descriptor = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, descriptor, bytes.Length);
            var attributes = new Native.SecurityAttributes { Length = Marshal.SizeOf<Native.SecurityAttributes>(), SecurityDescriptor = descriptor };
            if (!Native.CreateDirectory(full, ref attributes))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 183 || requireNew) throw new Win32Exception(error, "Cannot create private reader directory.");
            }
        }
        finally { Marshal.FreeHGlobal(descriptor); }
        LocalSourcePathPolicy.Validate(full);
        var directory = new DirectoryInfo(full);
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Private reader directory cannot be a link.");
        var actual = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var actualOwner = actual.GetOwner(typeof(SecurityIdentifier));
        var rules = actual.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if ((!owner.Equals(actualOwner) && identity.Owner?.Equals(actualOwner) != true) ||
            !actual.AreAccessRulesProtected || rules.Length != 1 || rules[0].IsInherited ||
            rules[0].AccessControlType != AccessControlType.Allow || !owner.Equals(rules[0].IdentityReference) ||
            rules[0].FileSystemRights != FileSystemRights.FullControl ||
            rules[0].InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
            rules[0].PropagationFlags != PropagationFlags.None)
            throw new UnauthorizedAccessException("Private reader directory has unexpected access settings.");
    }

    public void Grant(string path, FileSystemRights rights, bool directory)
    {
        lock (workerGate)
        {
            if (running || disposeRequested || disposeStarted || !exitConfirmed || grantUncertain) throw new IOException("读取组件暂不可用，请稍后重试。");
            var rule = new FileSystemAccessRule(new SecurityIdentifier(sid), rights,
                directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None,
                PropagationFlags.None, AccessControlType.Allow);
            grants.Add((path, directory, rule));
            grantUncertain = true;
            lock (GrantGate)
            {
                if (directory)
                {
                    var info = new DirectoryInfo(path); var security = info.GetAccessControl();
                    security.AddAccessRule(rule); info.SetAccessControl(security);
                }
                else
                {
                    var info = new FileInfo(path); var security = info.GetAccessControl();
                    security.AddAccessRule(rule); info.SetAccessControl(security);
                }
            }
            grantUncertain = false;
        }
    }

    internal string StageJavaBootstrap(string source)
    {
        lock (workerGate)
        {
            if (running || disposeRequested || !exitConfirmed || javaBootstrapPin is not null)
                throw new ReaderUnavailableException();
            var target = Path.Combine(ScratchDirectory, "reader-bootstrap.jar");
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyTo(output);

            // The worker can load the verified bootstrap, while the pin prevents replacement.
            javaBootstrapPin = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            return target;
        }
    }

    public Task<SandboxOutcome> RunAsync(string executable, IReadOnlyList<string> arguments,
        string outputFile, TimeSpan timeout, CancellationToken cancellationToken,
        ProcessPriorityClass priority = ProcessPriorityClass.Normal)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return JavaRuntimePath.CanLaunch(executable)
            ? RunCoreAsync(executable, arguments, outputFile, timeout, cancellationToken, priority, null)
            : Task.FromResult(new SandboxOutcome(-1, JavaRuntimePath.Unsupported));
    }

    // Opt-in native worker path; existing Java/probe callers retain their defaults.
    internal Task<SandboxOutcome> RunCleanAsync(string executable, IReadOnlyList<string> arguments,
        string outputFile, TimeSpan timeout, CancellationToken token, long maximumOutputBytes)
    {
        if (!restrictChildProcesses || maximumOutputBytes is < 1 or > 64L * 1024 * 1024 ||
            timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentException("受限组件执行预算或子进程限制无效。");
        var environment = RestrictedWorkerEnvironment.Create(executable, ScratchDirectory, Environment.SystemDirectory);
        return RunCoreAsync(executable, arguments, outputFile, timeout, token, ProcessPriorityClass.BelowNormal, null,
            environment, maximumOutputBytes);
    }

    // Diagnostic only: exchange a deliberately invalid request with the restricted
    // worker. No user file handle or production MCP authorization is involved.
    internal Task<SandboxOutcome> RunPipeProbeAsync(string executable, TimeSpan timeout, CancellationToken token)
        => RunPipeProbeCoreAsync(executable, null, 0, null, timeout, token, holdInput: false, wrongPeer: false, ready: null, limiter: null);

    // Synthetic diagnostic only. This is not an authorization or a production read.
    // Takes ownership of source, including if cancellation or process cleanup is uncertain.
    internal Task<SandboxOutcome> RunPipeHashProbeAsync(string executable, McpPinnedPath source, long length,
        string expectedHash, TimeSpan timeout, CancellationToken token)
        => RunPipeProbeCoreAsync(executable, source, length, expectedHash, timeout, token, holdInput: false, wrongPeer: false, ready: null, limiter: null);

    internal Task<SandboxOutcome> RunPacedHashProbeAsync(string executable, McpPinnedPath source, long length,
        string expectedHash, ISourceReadLimiter limiter, TimeSpan timeout, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (limiter is null || length is < 0 or > 64L * 1024 * 1024 || expectedHash is not { Length: 64 } || !expectedHash.All(Uri.IsHexDigit))
        {
            var error = new ArgumentException("受限读取参数无效。");
            McpAcquisitionCleanup.DisposeAll([source], error);
            throw error;
        }
        return RunPipeProbeCoreAsync(executable, source, length, expectedHash, timeout, token,
            holdInput: false, wrongPeer: false, ready: null, limiter);
    }

    internal async Task<SandboxTextSlice> RunPacedTextProbeAsync(string executable, McpPinnedPath source, long length,
        string expectedHash, long offset, int characters, ISourceReadLimiter limiter, TimeSpan timeout, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (limiter is null || length is < 0 or > 64L * 1024 * 1024 || expectedHash is not { Length: 64 } ||
            !expectedHash.All(Uri.IsHexDigit) || offset < 0 || characters is < 1 or > 65536)
        {
            var error = new ArgumentException("受限读取参数无效。"); McpAcquisitionCleanup.DisposeAll([source], error); throw error;
        }
        SandboxTextSlice? result = null;
        await RunPipeProbeCoreAsync(executable, source, length, expectedHash, timeout, token,
            holdInput: false, wrongPeer: false, ready: null, limiter, new TextSpec(offset, characters, expectedHash),
            value => result = value).ConfigureAwait(false);
        return result ?? throw new IOException("受限文本读取结果无法确认。");
    }

    private sealed record TextSpec(long Offset, int Characters, string Hash);

    internal Task<SandboxOutcome> RunPipeTimeoutProbeAsync(string executable, McpPinnedPath source, TimeSpan timeout)
        => RunPipeProbeCoreAsync(executable, source, 0, null, timeout, CancellationToken.None, holdInput: true, wrongPeer: false, ready: null, limiter: null);

    internal Task<SandboxOutcome> RunWrongPeerProbeAsync(string executable, McpPinnedPath source, TimeSpan timeout)
        => RunPipeProbeCoreAsync(executable, source, 0, null, timeout, CancellationToken.None, holdInput: false, wrongPeer: true, ready: null, limiter: null);

    internal Task<SandboxOutcome> RunPipeCancellationProbeAsync(string executable, McpPinnedPath source,
        TaskCompletionSource ready, CancellationToken token)
        => RunPipeProbeCoreAsync(executable, source, 0, null, TimeSpan.FromSeconds(15), token,
            holdInput: true, wrongPeer: false, ready, limiter: null);

    private async Task<SandboxOutcome> RunPipeProbeCoreAsync(string executable, McpPinnedPath? source, long length,
        string? expectedHash, TimeSpan timeout, CancellationToken token, bool holdInput, bool wrongPeer, TaskCompletionSource? ready,
        ISourceReadLimiter? limiter, TextSpec? text = null, Action<SandboxTextSlice>? acceptText = null)
    {
        PipeProbe probe;
        try
        {
            SecurityIdentifier container;
            lock (workerGate)
            {
                if (disposeRequested || disposeStarted || sid == IntPtr.Zero) throw new ObjectDisposedException(nameof(SandboxProcess));
                container = new SecurityIdentifier(sid);
            }
            probe = new PipeProbe(source, length, holdInput, container, ready, limiter, text);
        }
        catch (Exception error) { if (source is not null) McpAcquisitionCleanup.DisposeAll([source], error); throw; }
        CancellationTokenSource operationStop;
        try { operationStop = CancellationTokenSource.CreateLinkedTokenSource(token); }
        catch (Exception error) { McpAcquisitionCleanup.DisposeAll([probe], error); throw; }
        using var operationStopOwner = operationStop;
        Exception? operationFailure = null;
        try
        {
            if (wrongPeer) probe.ConnectWrongPeer();
            var command = text is not null ? "mcp-source-text-paced" : limiter is null ? "mcp-source-hash-pipe" : "mcp-source-hash-paced";
            var outcome = await RunCoreAsync(executable, [command, probe.Name], Path.Combine(ScratchDirectory, "unused"),
                timeout, operationStop.Token, ProcessPriorityClass.Normal, probe).ConfigureAwait(false);
            if (holdInput && outcome.Failure == "ParserTimeout") return outcome;
            if (outcome.Failure is not null) throw new IOException("受限读取组件未在时限内完成。");
            token.ThrowIfCancellationRequested();
            var reply = await probe.Completion!.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            if (reply.RequestId != probe.Id || outcome.Failure is not null ||
                (source is null ? outcome.ExitCode != 1 || reply.Ok || reply.ErrorCode != "HashFailed" :
                    outcome.ExitCode != 0 || !reply.Ok || reply.Payload.GetProperty("length").GetInt64() != length ||
                    !StringComparer.OrdinalIgnoreCase.Equals(reply.Payload.GetProperty("sha256").GetString(), expectedHash)))
                throw new IOException("受限读取组件的管道响应无法确认。");
            source?.Verify();
            token.ThrowIfCancellationRequested();
            if (text is not null)
            {
                if (!reply.Payload.TryGetProperty("text", out var content) || content.ValueKind != JsonValueKind.String ||
                    content.GetString() is not { } value || value.Length > text.Characters || !PreviewLayoutContract.WellFormed(value) ||
                    !reply.Payload.TryGetProperty("hasMore", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new IOException("受限文本读取结果无法确认。");
                if (value.Length == 0 && more.GetBoolean()) throw new IOException("受限文本读取未推进。");
                acceptText?.Invoke(new(value, more.GetBoolean()));
            }
            return outcome;
        }
        catch (Exception error) { operationFailure = error; throw; }
        finally
        {
            Exception? cancellationFailure = null;
            try { operationStop.Cancel(); } // Do not leave a limiter wait alive after timeout or failure.
            catch (Exception error) { cancellationFailure = error; }
            var prior = operationFailure is null ? cancellationFailure : cancellationFailure is null ? operationFailure : new AggregateException(operationFailure, cancellationFailure);
            if (!probe.PossibleChild || WorkerExitConfirmed) McpAcquisitionCleanup.DisposeAll([probe], prior);
            else
            {
                lock (workerGate)
                {
                    retainedPipeProbes.Add(probe); // Keep pipe ownership while worker state is unresolved.
                }
            }
            if (cancellationFailure is not null)
            {
                ThrowReadCleanupFailure(operationFailure, cancellationFailure, token);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancellationFailure).Throw();
            }
        }
    }

    private async Task<SandboxOutcome> RunCoreAsync(string executable, IReadOnlyList<string> arguments,
        string outputFile, TimeSpan timeout, CancellationToken cancellationToken,
        ProcessPriorityClass priority, PipeProbe? probe, Dictionary<string, string>? cleanEnvironment = null,
        long maximumOutputBytes = 8L * 1024 * 1024)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var priorityFlags = priority switch
        {
            ProcessPriorityClass.BelowNormal => 0x00004000u,
            ProcessPriorityClass.Normal => 0x00000020u,
            ProcessPriorityClass.AboveNormal => 0x00008000u,
            _ => throw new ArgumentOutOfRangeException(nameof(priority), "Reader priority must remain below High and Realtime.")
        };
        nuint size = 0;
        var attributeCount = restrictChildProcesses ? 3u : 2u;
        Native.InitializeProcThreadAttributeList(IntPtr.Zero, attributeCount, 0, ref size);
        if (size == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Size process attributes");
        var attributes = IntPtr.Zero;
        var capabilitiesPointer = IntPtr.Zero;
        var environmentPointer = IntPtr.Zero;
        var jobListPointer = IntPtr.Zero;
        var childPolicyPointer = IntPtr.Zero;
        SafeKernelHandle? job = null, process = null, thread = null;
        var started = false; var attributesInitialized = false;
        var creationUnknown = false; var processCreated = false; var stopped = false; var stopWaitAttempted = false;
        Exception? operationFailure = null;
        lock (workerGate)
        {
            if (disposeRequested || disposeStarted || running || !exitConfirmed) throw new IOException("读取组件暂不可用，请稍后重试。");
            createdInfo = default;
            running = true;
        }
        try
        {
            attributes = Marshal.AllocHGlobal(checked((int)size));
            capabilitiesPointer = Marshal.AllocHGlobal(Marshal.SizeOf<Native.SecurityCapabilities>());
            Check(Native.InitializeProcThreadAttributeList(attributes, attributeCount, 0, ref size), "Initialize process attributes");
            attributesInitialized = true;
            var capabilities = new Native.SecurityCapabilities { Sid = sid };
            Marshal.StructureToPtr(capabilities, capabilitiesPointer, false);
            Check(Native.UpdateProcThreadAttribute(attributes, 0, (nuint)0x20009, capabilitiesPointer,
                (nuint)Marshal.SizeOf<Native.SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero), "Set AppContainer capabilities");
            if (restrictChildProcesses)
            {
                childPolicyPointer = Marshal.AllocHGlobal(sizeof(uint));
                Marshal.WriteInt32(childPolicyPointer, 1);
                Check(Native.UpdateProcThreadAttribute(attributes, 0, (nuint)0x2000E, childPolicyPointer,
                    sizeof(uint), IntPtr.Zero, IntPtr.Zero), "Restrict reader child processes");
            }
            job = Native.CreateJobObject(IntPtr.Zero, null); Check(!job.IsInvalid, "Create worker job");
            var limits = new Native.ExtendedLimit
            {
                Basic = new() { Flags = 0x2000 | 0x100 | 0x200 | 0x8, MaxProcesses = 8 },
                ProcessMemory = 768u * 1024 * 1024, JobMemory = 1024u * 1024 * 1024
            };
            Check(Native.SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Native.ExtendedLimit>()), "Set worker limits");
            jobListPointer = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobListPointer, job.DangerousGetHandle());
            Check(Native.UpdateProcThreadAttribute(attributes, 0, (nuint)0x2000D, jobListPointer,
                (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero), "Set worker Job at creation");
            var info = new Native.StartupInfoEx { Startup = new() { Size = (uint)Marshal.SizeOf<Native.StartupInfoEx>() }, Attributes = attributes };
            var command = new StringBuilder(string.Join(' ', new[] { executable }.Concat(arguments).Select(Quote)));
            var environment = cleanEnvironment ?? Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .ToDictionary(pair => (string)pair.Key, pair => pair.Value?.ToString() ?? "", StringComparer.OrdinalIgnoreCase);
            if (cleanEnvironment is null)
            {
            foreach (var option in new[] { "JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS", "CLASSPATH", "JAVA_HOME", "JDK_HOME" }) environment.Remove(option);
            environment["TEMP"] = environment["TMP"] = ScratchDirectory;
            environment["JAVA_HOME"] = Path.GetDirectoryName(Path.GetDirectoryName(executable))!;
            environment["PATH"] = Path.GetDirectoryName(executable) + ";" + Environment.SystemDirectory;
            }
            environmentPointer = Marshal.StringToHGlobalUni(string.Join('\0', environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => pair.Key + "=" + pair.Value)) + "\0\0");
            process = new SafeKernelHandle(); thread = new SafeKernelHandle();
            creationUnknown = true;
            probe?.MarkPossibleChild();
            var createdSuccessfully = Native.CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false,
                0x80000 | 0x4 | 0x08000000 | 0x400 | priorityFlags, environmentPointer, ScratchDirectory, ref info, out createdInfo);
            if (!createdSuccessfully) { creationUnknown = false; probe?.MarkNoChild(); Check(false, "Start restricted reader"); }
            process.Adopt(createdInfo.Process); createdInfo.Process = IntPtr.Zero;
            thread.Adopt(createdInfo.Thread); createdInfo.Thread = IntPtr.Zero;
            processCreated = true; creationUnknown = false;
            Check(Native.IsProcessInJob(process, job, out var isInJob), "Read worker Job membership");
            if (!isInJob) throw new InvalidOperationException("Reader Job membership could not be verified");
            var actualPriority = Native.GetPriorityClass(process);
            Check(actualPriority != 0, "Read reader priority");
            if (actualPriority != priorityFlags) throw new InvalidOperationException("Reader process priority could not be verified.");
            Check(Native.OpenProcessToken(process, 8, out var token), "Open reader token");
            using (token)
            {
                Check(Native.GetTokenInformation(token, 29, out var isContainer, sizeof(int), out _), "Read AppContainer token");
                if (isContainer == 0) throw new InvalidOperationException("Reader isolation could not be verified");
            }
            if (restrictChildProcesses)
            {
                Check(Native.GetProcessMitigationPolicy(process, 13, out var childPolicy, sizeof(uint)), "Read reader child process policy");
                if ((childPolicy & 1) == 0 || (childPolicy & 4) != 0)
                    throw new InvalidOperationException("Reader child process isolation could not be verified.");
            }
            if (probe is not null)
            {
                using var target = new SafeProcessHandle(process.DangerousGetHandle(), ownsHandle: false);
                probe.TransferSource(target);
            }
            if (Native.ResumeThread(thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            started = true;
            probe?.Start(process, cancellationToken);
            var watch = Stopwatch.StartNew();
            string? failure = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wait = Native.WaitForSingleObject(process, 0);
                if (wait == 0) break;
                if (wait != 258) throw new Win32Exception(Marshal.GetLastWin32Error(), "Wait for reader");
                if (probe?.Completion is { IsFaulted: true } failed) await failed.ConfigureAwait(false);
                if (watch.Elapsed >= timeout) { failure = "ParserTimeout"; break; }
                if (TooLarge(outputFile, maximumBytes: maximumOutputBytes) || TooLarge(outputFile + ".writing", maximumBytes: maximumOutputBytes)) { failure = "ContentLimitReached"; break; }
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
            if (failure is not null)
            {
                Check(Native.TerminateJobObject(job, 1460), "Stop reader job");
                stopWaitAttempted = true;
                await WaitForStoppedAsync(job, process).ConfigureAwait(false);
                stopped = true;
            }
            Check(Native.GetExitCodeProcess(process, out var code), "Read worker exit code");
            if (TooLarge(outputFile, maximumBytes: maximumOutputBytes)) failure = "ContentLimitReached";
            if (probe is not null && failure is null)
            {
                try { await probe.Completion!.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false); }
                catch (TimeoutException error) { throw new IOException($"受限读取管道未完成（工作进程退出码 {unchecked((int)code)}）。", error); }
            }
            return new(unchecked((int)code), failure);
        }
        catch (Exception error) { operationFailure = error; throw; }
        finally
        {
            Exception? cleanupFailure = null;
            var confirmed = !creationUnknown && !processCreated;
            try
            {
                if (!started && processCreated && process is not null) Native.TerminateProcess(process, 1);
                if (job is not null && !job.IsInvalid)
                {
                    Native.TerminateJobObject(job, 1);
                    if (processCreated && process is not null && !stopped && !stopWaitAttempted)
                        await WaitForStoppedAsync(job, process).ConfigureAwait(false);
                }
                if (processCreated && process is not null && job is not null)
                    confirmed = stopped || ConfirmStopped(job, process);
            }
            catch (Exception error) { cleanupFailure = error; }
            finally
            {
                if (confirmed) { thread?.Dispose(); process?.Dispose(); job?.Dispose(); }
                else { retainedThread = thread; retainedProcess = process; retainedJob = job; }
                if (attributesInitialized) Native.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes); Marshal.FreeHGlobal(capabilitiesPointer);
                if (jobListPointer != IntPtr.Zero) Marshal.FreeHGlobal(jobListPointer);
                if (childPolicyPointer != IntPtr.Zero) Marshal.FreeHGlobal(childPolicyPointer);
                if (environmentPointer != IntPtr.Zero) Marshal.FreeHGlobal(environmentPointer);
                lock (workerGate) { exitConfirmed = confirmed; running = false; }
            }
            if (!confirmed && cleanupFailure is null) cleanupFailure = new IOException("读取组件尚未停止，请稍后重试。");
            if (cleanupFailure is not null)
            {
                ThrowReadCleanupFailure(operationFailure, cleanupFailure, cancellationToken);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private sealed class PipeProbe : IDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly McpPinnedPath? source;
        private readonly long length;
        private readonly bool holdInput;
        private readonly TaskCompletionSource? ready;
        private readonly ISourceReadLimiter? limiter;
        private readonly TextSpec? text;
        private NamedPipeClientStream? wrongPeer;
        private IntPtr remote;
        internal PipeProbe(McpPinnedPath? source, long length, bool holdInput, SecurityIdentifier container, TaskCompletionSource? ready, ISourceReadLimiter? limiter, TextSpec? text)
        {
            this.source = source; this.length = length; this.holdInput = holdInput; this.ready = ready; this.limiter = limiter; this.text = text;
            Name = "FileSearch-" + Guid.NewGuid().ToString("N");
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new IOException("当前用户身份无法确认。");
            var owner = identity.Owner ?? throw new IOException("当前所有者无法确认。");
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(owner);
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(container, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
            var descriptor = security.GetSecurityDescriptorBinaryForm();
            var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
            try
            {
                var attributes = new Native.SecurityAttributes { Length = Marshal.SizeOf<Native.SecurityAttributes>(), SecurityDescriptor = pinned.AddrOfPinnedObject(), InheritHandle = false };
                var handle = Native.CreateNamedPipe(@"\\.\pipe\" + Name, 0x00000003 | 0x40000000 | 0x00080000,
                    0x00000008, 1, 0, 0, 0, ref attributes);
                if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error, "Create sandbox probe pipe"); }
                try { pipe = new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
                catch { handle.Dispose(); throw; }
            }
            finally { pinned.Free(); }
        }
        internal string Name { get; }
        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal Task<RpcResponse>? Completion { get; private set; }
        internal bool PossibleChild { get; private set; }
        internal void MarkPossibleChild() => PossibleChild = true;
        internal void MarkNoChild() => PossibleChild = false;
        internal void ConnectWrongPeer()
        {
            wrongPeer = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.Asynchronous);
            wrongPeer.Connect(1000);
        }
        internal void TransferSource(SafeProcessHandle target)
        { if (source is not null) remote = source.DuplicateReadHandleTo(target); }
        internal void Start(SafeKernelHandle process, CancellationToken token)
        {
            Completion = Task.Run(async () =>
            {
                await pipe.WaitForConnectionAsync(CancellationToken.None).ConfigureAwait(false);
                if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid == 0 ||
                    pid != Native.GetProcessId(process) || Native.WaitForSingleObject(process, 0) != 258 ||
                    !Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var confirmed) || confirmed != pid)
                    throw new IOException("受限读取组件的连接身份无法确认。");
                ready?.TrySetResult();
                if (limiter is not null) return await RunPacedAsync(limiter, token).ConfigureAwait(false);
                var request = new RpcRequest("hash", Id, JsonSerializer.SerializeToElement(new { handle = remote.ToInt64(), length }, Protocol.Json));
                if (!holdInput) await Frames.WriteAsync(pipe, request, CancellationToken.None).ConfigureAwait(false);
                return await Frames.ReadAsync<RpcResponse>(pipe, CancellationToken.None).ConfigureAwait(false);
            });
            _ = Completion.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        private async Task<RpcResponse> RunPacedAsync(ISourceReadLimiter rate, CancellationToken token)
        {
            if (source is null || length is < 0 or > 64L * 1024 * 1024) throw new IOException("受限读取范围无效。");
            var begin = text is null
                ? new RpcRequest("hashBegin", Id, JsonSerializer.SerializeToElement(new { handle = remote.ToInt64(), length }, Protocol.Json))
                : new RpcRequest("textBegin", Id, JsonSerializer.SerializeToElement(new { handle = remote.ToInt64(), length,
                    offset = text.Offset, characters = text.Characters, sha256 = text.Hash }, Protocol.Json));
            await Frames.WriteAsync(pipe, begin, token).ConfigureAwait(false);
            var accepted = await Frames.ReadAsync<RpcResponse>(pipe, token).ConfigureAwait(false);
            if (!accepted.Ok || accepted.RequestId != Id || accepted.Payload.ValueKind != JsonValueKind.Object ||
                accepted.Payload.EnumerateObject().Count() != 1 || !accepted.Payload.TryGetProperty("ready", out var readyValue) ||
                readyValue.ValueKind != JsonValueKind.True) throw new IOException("受限读取准备状态无法确认。");
            using var chunks = new RemoteChunkStream(pipe, Id, length, text);
            var buffer = new byte[16384]; long total = 0;
            try
            {
                while (true)
                {
                    var read = await rate.ReadAsync(chunks, buffer, token).ConfigureAwait(false);
                    chunks.ThrowIfFailed();
                    if (read < 0 || read > buffer.Length || total + read > length) throw new IOException("受限读取长度无法确认。");
                    total += read;
                    if (read == 0) break;
                }
                if (total != length || chunks.Hash is null) throw new IOException("受限读取摘要无法确认。");
                return new RpcResponse(Id, true, text is null
                    ? JsonSerializer.SerializeToElement(new { length = total, sha256 = chunks.Hash }, Protocol.Json)
                    : JsonSerializer.SerializeToElement(new { length = total, sha256 = chunks.Hash, text = chunks.Text, hasMore = chunks.HasMore }, Protocol.Json));
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); }
        }

        // The limiter counts the admitted source bytes; this stream exchanges only
        // counts and the final digest. An uncertain request is conservatively charged.
        private sealed class RemoteChunkStream(Stream pipe, string id, long expected, TextSpec? text) : Stream
        {
            private long offset;
            private Exception? failure;
            internal string? Hash { get; private set; }
            internal string? Text { get; private set; }
            internal bool HasMore { get; private set; }
            internal void ThrowIfFailed()
            { if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw(); }
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            {
                if (buffer.IsEmpty) return 0;
                try
                {
                    var request = new RpcRequest(text is null ? "hashNext" : "textNext", id, JsonSerializer.SerializeToElement(new { count = buffer.Length }, Protocol.Json));
                    await Frames.WriteAsync(pipe, request, token).ConfigureAwait(false);
                    var response = await Frames.ReadAsync<RpcResponse>(pipe, token).ConfigureAwait(false);
                    if (!response.Ok || response.RequestId != id || response.Payload.ValueKind != JsonValueKind.Object ||
                        !response.Payload.TryGetProperty("read", out var value) || !value.TryGetInt32(out var count) ||
                        count < 0 || count > buffer.Length || offset + count > expected) throw new IOException("受限读取结果无效。");
                    if (count == 0)
                    {
                        if (offset != expected || response.Payload.EnumerateObject().Count() != (text is null ? 2 : 4) ||
                            !response.Payload.TryGetProperty("sha256", out var digest) || digest.ValueKind != JsonValueKind.String ||
                            digest.GetString() is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)) throw new IOException("受限读取摘要无效。");
                        Hash = hash;
                        if (text is not null)
                        {
                            if (!response.Payload.TryGetProperty("text", out var content) || content.ValueKind != JsonValueKind.String ||
                                content.GetString() is not { } textValue || textValue.Length > text.Characters || !PreviewLayoutContract.WellFormed(textValue) ||
                                !response.Payload.TryGetProperty("hasMore", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                throw new IOException("受限文本响应无效。");
                            Text = textValue; HasMore = more.GetBoolean();
                        }
                    }
                    else if (response.Payload.EnumerateObject().Count() != 1) throw new IOException("受限读取结果无效。");
                    offset += count;
                    return count;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { failure = error; return buffer.Length; }
            }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
        public void Dispose()
        {
            try
            {
                pipe.Dispose();
                if (wrongPeer is not null)
                {
                    int first;
                    try { first = Task.Run(wrongPeer.ReadByte).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
                    catch (IOException) { first = -1; }
                    if (first != -1) throw new InvalidDataException("未授权连接收到了读取请求。");
                }
            }
            finally { try { wrongPeer?.Dispose(); } finally { source?.Dispose(); } }
        }
    }

    internal static bool TooLarge(string path, Func<string, long>? lengthProbe = null, long maximumBytes = 8L * 1024 * 1024)
    {
        try { return (lengthProbe is null ? new FileInfo(path).Length : lengthProbe(path)) > maximumBytes; }
        // The worker atomically renames .writing to the final result between size polls.
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    private static bool ConfirmStopped(SafeKernelHandle job, SafeKernelHandle process)
    {
        var wait = Native.WaitForSingleObject(process, 0);
        if (wait == 258) return false;
        if (wait != 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Check reader exit");
        Check(Native.QueryInformationJobObject(job, 1, out var accounting, (uint)Marshal.SizeOf<Native.JobAccounting>(), IntPtr.Zero), "Check worker descendants");
        // shortcut: Job accounting can reach zero before a child's original handle is signaled.
        // Until every descendant can be tracked by identity, keep multi-process resources retained.
        if (accounting.TotalProcesses > 1) throw new ReaderUnavailableException();
        return accounting.ActiveProcesses == 0;
    }

    private static async Task WaitForStoppedAsync(SafeKernelHandle job, SafeKernelHandle process)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            if (ConfirmStopped(job, process)) return;
            if (deadline.Elapsed > TimeSpan.FromSeconds(3)) throw new TimeoutException("Reader descendants did not stop");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static string Quote(string value)
    {
        var result = new StringBuilder("\""); var slashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\') { slashes++; continue; }
            if (ch == '"') result.Append('\\', slashes * 2 + 1);
            else result.Append('\\', slashes);
            result.Append(ch); slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static void SetLowIntegrity(string path)
    {
        Check(Native.ConvertStringSecurityDescriptorToSecurityDescriptor("S:(ML;OICI;NW;;;LW)", 1, out var descriptor, out _), "Create temporary integrity label");
        try
        {
            Check(Native.GetSecurityDescriptorSacl(descriptor, out _, out var sacl, out _), "Read temporary integrity label");
            var error = Native.SetNamedSecurityInfo(path, 1, 0x10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, sacl);
            if (error != 0) throw new Win32Exception((int)error, "Set temporary integrity label");
        }
        finally { Native.LocalFree(descriptor); }
    }
    private static void Check(bool ok, string operation) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), operation); }

    public void Dispose()
    {
        lock (workerGate)
        {
            disposeRequested = true;
            if (running || !exitConfirmed || disposeStarted || cleanupUncertain || scratchCreationUncertain || grantUncertain) return;
            disposeStarted = true;
        }
        // shortcut: an unknown worker or failed cleanup keeps its reservation until host exit;
        // add identity-pinned recovery before retrying retained resources.
        if (!profileOwned)
        {
            if (!profileAttempted)
            {
                lock (workerGate) cleanupComplete = true;
                reservation.OwnerCleaned(this);
            }
            return;
        }
        Exception? cleanupFailure = null;
        try { javaBootstrapPin?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { cleanupFailure = error; }
        foreach (var grant in grants.AsEnumerable().Reverse())
        {
            try
            {
                LocalSourcePathPolicy.Validate(grant.Path);
                lock (GrantGate)
                {
                    if (grant.Directory)
                    {
                        var info = new DirectoryInfo(grant.Path); var security = info.GetAccessControl();
                        security.RemoveAccessRuleSpecific(grant.Rule); info.SetAccessControl(security);
                    }
                    else
                    {
                        var info = new FileInfo(grant.Path); var security = info.GetAccessControl();
                        security.RemoveAccessRuleSpecific(grant.Rule); info.SetAccessControl(security);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
        }
        try
        {
            if (ScratchDirectory is not null)
            {
                var target = Path.GetFullPath(ScratchDirectory);
                if (!StringComparer.Ordinal.Equals(Path.GetDirectoryName(target), scratchRoot) ||
                    !Guid.TryParseExact(Path.GetFileName(target), "N", out _)) throw new IOException("Unexpected reader scratch lease.");
                LocalSourcePathPolicy.Validate(target);
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
        try
        {
            if (sid != IntPtr.Zero)
            {
                if (Native.FreeSid(sid) != IntPtr.Zero) throw new InvalidOperationException("读取组件身份释放失败。");
                sid = IntPtr.Zero;
            }
            var result = Native.DeleteAppContainerProfile(profile);
            if (result != 0) throw new COMException("Unable to delete reader profile.", result);
        }
        catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
        if (cleanupFailure is not null)
        {
            lock (workerGate) cleanupUncertain = true;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
        lock (workerGate) cleanupComplete = true;
        reservation.OwnerCleaned(this);
    }

    private sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeKernelHandle() : base(true) { }
        public SafeKernelHandle(IntPtr value) : base(true) { SetHandle(value); }
        public void Adopt(IntPtr value) => SetHandle(value);
        protected override bool ReleaseHandle() => Native.CloseHandle(handle);
    }
    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct SecurityAttributes { public int Length; public IntPtr SecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle; }
        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
        [StructLayout(LayoutKind.Sequential)] internal struct SecurityCapabilities { public IntPtr Sid, Capabilities; public uint Count, Reserved; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct StartupInfo
        {
            public uint Size; public string? Reserved, Desktop, Title; public uint X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
            public ushort Show, ReservedSize; public IntPtr ReservedPointer, Input, Output, Error;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct StartupInfoEx { public StartupInfo Startup; public IntPtr Attributes; }
        [StructLayout(LayoutKind.Sequential)] internal struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
        [StructLayout(LayoutKind.Sequential)] internal struct BasicLimit
        { public long ProcessTime, JobTime; public uint Flags; public nuint MinWorkingSet, MaxWorkingSet; public uint MaxProcesses; public nuint Affinity; public uint Priority, Scheduling; }
        [StructLayout(LayoutKind.Sequential)] internal struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)] internal struct ExtendedLimit { public BasicLimit Basic; public IoCounters Io; public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory; }
        [StructLayout(LayoutKind.Sequential)] internal struct JobAccounting
        { public long User, Kernel, PeriodUser, PeriodKernel; public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses; }
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)] internal static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr capabilities, uint count, out IntPtr sid);
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)] internal static extern int DeleteAppContainerProfile(string name);
        [DllImport("advapi32.dll")] internal static extern IntPtr FreeSid(IntPtr sid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetVolumeInformation(string root, StringBuilder? volumeName, int volumeNameLength,
            out uint serial, out uint maxComponentLength, out uint flags, StringBuilder? fileSystemName, int fileSystemNameLength);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool InitializeProcThreadAttributeList(IntPtr list, uint count, uint flags, ref nuint size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")] internal static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation process);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeKernelHandle CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetInformationJobObject(SafeKernelHandle job, int kind, ref ExtendedLimit limits, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool QueryInformationJobObject(SafeKernelHandle job, int kind, out JobAccounting accounting, uint size, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsProcessInJob(SafeKernelHandle process, SafeKernelHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateJobObject(SafeKernelHandle job, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateProcess(SafeKernelHandle process, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint ResumeThread(SafeKernelHandle thread);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint GetPriorityClass(SafeKernelHandle process);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint GetProcessId(SafeKernelHandle process);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
        [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode,
            uint maxInstances, uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes attributes);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetProcessMitigationPolicy(SafeKernelHandle process, int policy, out uint value, nuint length);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint WaitForSingleObject(SafeKernelHandle process, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetExitCodeProcess(SafeKernelHandle process, out uint code);
        [DllImport("advapi32.dll", SetLastError = true)] internal static extern bool OpenProcessToken(SafeKernelHandle process, uint access, out SafeKernelHandle token);
        [DllImport("advapi32.dll", SetLastError = true)] internal static extern bool GetTokenInformation(SafeKernelHandle token, int kind, out int value, int size, out int returned);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string descriptor, uint revision, out IntPtr result, out uint size);
        [DllImport("advapi32.dll", SetLastError = true)] internal static extern bool GetSecurityDescriptorSacl(IntPtr descriptor, out bool present, out IntPtr sacl, out bool defaulted);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] internal static extern uint SetNamedSecurityInfo(string name, int type, uint information, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
        [DllImport("kernel32.dll")] internal static extern IntPtr LocalFree(IntPtr memory);
    }
}
