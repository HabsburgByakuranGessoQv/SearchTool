using System.Diagnostics;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed record ShellApplication(string Executable, string Name);
public readonly record struct ShellMenuPosition(int X, int Y)
{
    public void Validate()
    {
        if (X is < -1000000 or > 1000000 || Y is < -1000000 or > 1000000)
            throw new ArgumentOutOfRangeException(nameof(ShellMenuPosition), "系统菜单位置无效。");
    }
}
public sealed record ShellOperationResult(int HelperProcessId, string Apartment, string State)
{
    public ShellApplication[] Applications { get; init; } = [];
    public int UnavailableItems { get; init; }
}

/// <summary>Only the owned helper is reclaimed; applications opened by Windows remain independent.</summary>
public sealed class ShellClient : IDisposable
{
    private static readonly SemaphoreSlim Slots = new(4);
    private readonly string executable;
    private readonly TimeSpan timeout;
    private readonly object gate = new();
    private readonly HashSet<OwnedHelper> helpers = [];
    private bool disposed;

    public ShellClient(string? workerPath = null, TimeSpan? startupTimeout = null)
    {
        executable = Path.GetFullPath(workerPath ?? Path.Combine(AppContext.BaseDirectory, "worker", "Search.Worker.exe"));
        if (!string.Equals(Path.GetFileName(executable), "Search.Worker.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("系统操作组件名称不正确。", nameof(workerPath));
        timeout = startupTimeout ?? TimeSpan.FromSeconds(20);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(startupTimeout));
    }
    public Task<ShellOperationResult> OpenAsync(string path, CancellationToken cancellationToken = default) => Task.Run(() => InvokeAsync("open", path, cancellationToken), cancellationToken);
    public Task<ShellOperationResult> RevealAsync(string path, CancellationToken cancellationToken = default) => Task.Run(() => InvokeAsync("reveal", path, cancellationToken), cancellationToken);
    public Task<ShellOperationResult> RevealSelectionAsync(string[] paths, CancellationToken cancellationToken = default)
    {
        var copy = ShellRevealSelection.Validate(paths);
        return Task.Run(() => InvokeAsync("revealSelection", copy[0], cancellationToken, revealPaths: copy), cancellationToken);
    }
    public Task<ShellOperationResult> PropertiesAsync(string path, CancellationToken cancellationToken = default) => Task.Run(() => InvokeAsync("properties", path, cancellationToken), cancellationToken);
    public Task<ShellOperationResult> ShowContextMenuAsync(string path, CancellationToken cancellationToken = default, ShellMenuPosition? position = null)
        => ShowContextMenuAsync([path], cancellationToken, position);

    public Task<ShellOperationResult> ShowContextMenuAsync(string[] paths, CancellationToken cancellationToken = default, ShellMenuPosition? position = null)
    {
        position?.Validate();
        var copy = ShellMenuSelection.Validate(paths);
        return Task.Run(() => InvokeAsync("contextMenu", copy[0], cancellationToken, menuPosition: position, menuPaths: copy), cancellationToken);
    }
    public Task<ShellOperationResult> GetOpenWithApplicationsAsync(string path, CancellationToken cancellationToken = default) => Task.Run(() => InvokeAsync("applications", path, cancellationToken), cancellationToken);
    public Task<ShellOperationResult> OpenWithProgramAsync(string path, string program, CancellationToken cancellationToken = default) => Task.Run(() => InvokeAsync("openProgram", path, cancellationToken, program), cancellationToken);
    public Task<ShellOperationResult> OpenInEditorAsync(string path, string program, string[] template, long? line, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        var copy = template.ToArray();
        _ = ExternalEditorArguments.Build(copy, ValidatePath(path), line);
        return Task.Run(() => InvokeAsync("openEditor", path, cancellationToken, program, copy, line), cancellationToken);
    }
    public Task<ShellOperationResult> OpenAssociatedAsync(string path, string program, CancellationToken cancellationToken = default) => Task.Run(() => InvokeAsync("openAssociated", path, cancellationToken, program), cancellationToken);

    private async Task<ShellOperationResult> InvokeAsync(string action, string path, CancellationToken cancellationToken, string? program = null,
        string[]? editorTemplate = null, long? editorLine = null, ShellMenuPosition? menuPosition = null, string[]? menuPaths = null,
        string[]? revealPaths = null)
    {
        path = ValidatePath(path);
        if (action is "openProgram" or "openAssociated" or "openEditor") program = ValidateProgramPath(program!);
        cancellationToken.ThrowIfCancellationRequested();
        if (!await Slots.WaitAsync(0, cancellationToken).ConfigureAwait(false)) throw new IOException("系统操作窗口较多，请关闭部分窗口后重试。");
        var owned = new OwnedHelper();
        Process? process = null; var monitoring = false;
        try
        {
            lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
            if (!File.Exists(executable)) throw new FileNotFoundException("系统操作组件缺失，请使用完整的软件目录。");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(executable)!
            };
            start.ArgumentList.Add("shell");
            process = new Process { StartInfo = start };
            owned.Process = process;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!process.Start()) throw new IOException("无法启动系统操作组件。");
                helpers.Add(owned);
            }
            if (action == "contextMenu") AllowSetForegroundWindow((uint)process.Id);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            var id = Guid.NewGuid().ToString("N");
            var payload = action == "openEditor"
                ? JsonSerializer.SerializeToElement(new { path, program, template = editorTemplate, line = editorLine }, Protocol.Json)
                : action == "contextMenu" ? JsonSerializer.SerializeToElement(new { path, paths = menuPaths, menuPosition }, Protocol.Json)
                : action == "revealSelection" ? JsonSerializer.SerializeToElement(new { path, paths = revealPaths }, Protocol.Json)
                : JsonSerializer.SerializeToElement(new { path, program }, Protocol.Json);
            await Frames.WriteAsync(process.StandardInput.BaseStream,
                new RpcRequest(action, id, payload), deadline.Token).ConfigureAwait(false);
            var response = await Frames.ReadAsync<RpcResponse>(process.StandardOutput.BaseStream, deadline.Token).ConfigureAwait(false);
            if (response.RequestId != id) throw new InvalidDataException("系统操作响应不一致。");
            if (!response.Ok) throw new IOException(response.Error ?? "系统操作未完成。");
            var result = response.Payload.Deserialize<ShellOperationResult>(Protocol.Json) ?? throw new InvalidDataException("系统操作响应为空。");
            if (result.HelperProcessId != process.Id || result.Apartment != "STA" || result.State is not ("dispatched" or "window" or "cancelled"))
                throw new InvalidDataException("系统操作响应无效。");
            if (action == "revealSelection" && (!response.Payload.TryGetProperty("unavailableItems", out var unavailable) ||
                unavailable.ValueKind != JsonValueKind.Number || !unavailable.TryGetInt32(out var unavailableValue) ||
                unavailableValue != result.UnavailableItems) ||
                result.UnavailableItems < 0 || result.UnavailableItems > (revealPaths?.Length ?? 0) ||
                action != "revealSelection" && result.UnavailableItems != 0)
                throw new InvalidDataException("系统定位结果无效。");
            if (result.Applications is null || result.Applications.Length > 128 || result.Applications.Any(application =>
                application is null || string.IsNullOrWhiteSpace(application.Name) || application.Name.Length > 512 || !ValidProgram(application.Executable)))
                throw new InvalidDataException("本机应用列表无效。");
            monitoring = true;
            _ = MonitorAsync(owned);
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("系统操作没有及时响应，请先确认操作结果后再重试。"); }
        catch (JsonException error) { throw new IOException("系统操作组件响应格式不正确。", error); }
        catch (InvalidDataException error) { throw new IOException(error.Message, error); }
        catch (EndOfStreamException error) { throw new IOException("系统操作没有返回结果，请先确认操作结果后再重试。", error); }
        finally
        {
            if (!monitoring)
            {
                if (process is not null)
                {
                    if (!StopOnlyHelper(process))
                    {
                        monitoring = true;
                        _ = MonitorAsync(owned);
                    }
                }
                if (!monitoring) Release(owned, disposeProcess: true);
            }
        }
    }

    private async Task MonitorAsync(OwnedHelper owned)
    {
        try { await owned.Process!.WaitForExitAsync().ConfigureAwait(false); }
        finally { Release(owned, disposeProcess: true); }
    }

    private void Release(OwnedHelper owned, bool disposeProcess)
    {
        lock (gate) helpers.Remove(owned);
        if (Interlocked.Exchange(ref owned.Released, 1) == 0) Slots.Release();
        if (disposeProcess) owned.Process?.Dispose();
    }
    private sealed class OwnedHelper { public Process? Process; public int Released; }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    public static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > 32760 || path.Contains('\0') || !Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal) ||
            path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("请选择本机的完整文件或文件夹路径。");
        return Path.GetFullPath(path);
    }

    public static string ValidateProgramPath(string path)
    {
        var full = ValidatePath(path);
        if (!string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择本机的应用程序（.exe）。", nameof(path));
        return full;
    }
    private static bool ValidProgram(string path)
    {
        try { ValidateProgramPath(path); return true; }
        catch (ArgumentException) { return false; }
    }

    private static bool StopOnlyHelper(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: false);
            return process.WaitForExit(3000);
        }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception)
        {
            try { return process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
    }
    public void Dispose()
    {
        OwnedHelper[] owned;
        lock (gate) { if (disposed) return; disposed = true; owned = helpers.ToArray(); }
        foreach (var helper in owned)
        {
            if (helper.Process is null || StopOnlyHelper(helper.Process)) Release(helper, disposeProcess: false);
        }
    }
}
