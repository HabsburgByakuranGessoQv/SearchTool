#if SEARCHTOOL_RUST_LITERAL_EXPERIMENT
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Search.Engine;

public sealed partial class CompiledCondition
{
    private NativeLiteralProgram? nativeLiteral;
    private static long nativeLiteralCompleted;
    internal static long NativeLiteralCompleted => Interlocked.Read(ref nativeLiteralCompleted);

    private void InitializeNativeLiteral()
    {
        // Entire eligibility decision happens before opening/consuming a reader.
        // Small literal lists remain on the proven vectorized managed path.
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            roots.Length != 1 || roots[0].Kind != ConditionKind.Words || roots[0].Children.Length != 0 ||
            rootSources[0] != MatchSource.Body || (scopedRoots | nestedLineRoots | lineByLineRoots | nearRoots) != 0 ||
            hasWholeWords || patternIds.Length != 0 || fuzzyPatterns.Length != 0 ||
            words.Length is < 32 or > 1024 || literalIds.Length != words.Length ||
            words.Sum(w => (long)w.Length) > 65_536 || words.Any(w => w.Length is < 1 or > 4096) ||
            comparisons.Any(c => c != StringComparison.Ordinal) ||
            positiveRoots.Any(r => r != 1) || wordRoots.Any(r => r != 1))
            return;
        nativeLiteral = NativeLiteralProgram.TryCreate(words);
    }

    private async Task<MatchEvaluation> EvaluateNativeLiteralAsync(TextReader reader, bool complete, int maxEvidence,
        CancellationToken token, Func<bool>? completionProvider, bool explain, ulong activeRoots, TextLineBreaks lineBreaks)
    {
        ArgumentNullException.ThrowIfNull(reader);
        token.ThrowIfCancellationRequested();
        using var scan = NewScan(maxEvidence, null, explain, activeRoots, lineBreaks: lineBreaks);
        using var native = nativeLiteral!.Start(maxEvidence);
        var buffer = new char[BlockSize];
        long units = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var n = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (n == 0) break;
            native.Feed(buffer, n);
            units = checked(units + n);
        }
        var coverage = completionProvider?.Invoke() ?? complete;
        token.ThrowIfCancellationRequested();
        var result = native.Finish(words, units, coverage, maxEvidence);
        token.ThrowIfCancellationRequested();
        scan.ImportNativeLiteral(result);
        var evaluation = scan.Finish(coverage, token);
        Interlocked.Increment(ref nativeLiteralCompleted);
        if (Environment.GetEnvironmentVariable("FILESEARCH_RUST_LITERAL_RECEIPTS") == "1")
        {
            // Candidate-only telemetry to the owned test process. No text,
            // rule, path or user identifier is written, and no network.
            try { Console.Error.WriteLine($"RUST_LITERAL_COMPLETED units={units} words={words.Length} complete={coverage}"); }
            catch (IOException) { }
        }
        return evaluation;
    }
}

internal sealed record NativeLiteralResult(long Count, bool[] Flags, MatchOccurrence[] Evidence);

internal sealed class NativeLiteralProgram
{
    private readonly NativeLiteralApi api;
    private readonly NativeLiteralHandle program;
    private NativeLiteralProgram(NativeLiteralApi api, NativeLiteralHandle program)
        => (this.api, this.program) = (api, program);

    internal static unsafe NativeLiteralProgram? TryCreate(string[] words)
    {
        var api = NativeLiteralApi.Instance.Value;
        if (api is null) return null; // no native component in this candidate
        var flat = string.Concat(words);
        var ends = new nuint[words.Length];
        nuint total = 0;
        for (int i = 0; i < words.Length; i++) { total += (nuint)words[i].Length; ends[i] = total; }
        nint p = 0;
        int code;
        fixed (char* text = flat)
        fixed (nuint* positions = ends)
            code = api.Compile(text, total, positions, (nuint)ends.Length, &p);
        if (code != 0 || p == 0)
        {
            if (p != 0) api.FreeProgram(p);
            return null; // compilation rejected before source consumption
        }
        return new(api, new NativeLiteralHandle(p, api.FreeProgram));
    }

    internal unsafe NativeLiteralScan Start(int cap)
    {
        nint p = 0;
        bool added = false;
        try
        {
            program.DangerousAddRef(ref added);
            NativeLiteralApi.Check(api.NewScan(program.DangerousGetHandle(), (nuint)cap, &p));
        }
        finally { if (added) program.DangerousRelease(); }
        if (p == 0) throw new IOException("Native scan handle missing.");
        return new(api, new NativeLiteralHandle(p, api.FreeScan));
    }
}

internal sealed class NativeLiteralHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly NativeLiteralApi.FreeDelegate release;
    internal NativeLiteralHandle(nint value, NativeLiteralApi.FreeDelegate release) : base(true)
    {
        this.release = release;
        SetHandle(value);
    }
    protected override bool ReleaseHandle() { release(handle); return true; }
}

internal sealed class NativeLiteralScan(NativeLiteralApi api, NativeLiteralHandle handle) : IDisposable
{
    internal unsafe void Feed(char[] buffer, int n)
    {
        // Single caller. The handle is never disposed concurrently.
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            fixed (char* text = buffer)
                NativeLiteralApi.Check(api.Feed(handle.DangerousGetHandle(), text, (nuint)n));
        }
        finally { if (added) handle.DangerousRelease(); }
    }

    internal unsafe NativeLiteralResult Finish(string[] words, long units, bool complete, int cap)
    {
        var hits = new NativeLiteralApi.Hit[cap];
        var flags = new byte[words.Length];
        NativeLiteralApi.Info info = default;
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            fixed (NativeLiteralApi.Hit* h = hits)
            fixed (byte* f = flags)
                NativeLiteralApi.Check(api.Finish(handle.DangerousGetHandle(), complete ? 1u : 0u, h, (nuint)cap, f, (nuint)flags.Length, &info));
            // The successful native finish consumed the scan.
            handle.SetHandleAsInvalid();
        }
        finally { if (added) handle.DangerousRelease(); }
        if (info.Units != (ulong)units || info.Complete != (complete ? 1u : 0u) || info.Reserved != 0 ||
            info.Count > long.MaxValue || info.Written != Math.Min(info.Count, (ulong)cap) ||
            flags.Any(f => f > 1) || (info.Count == 0) != !flags.Any(f => f != 0))
            throw new IOException("Native literal result metadata differs.");
        var evidence = new MatchOccurrence[(int)info.Written];
        for (int i = 0; i < evidence.Length; i++)
        {
            var h = hits[i];
            if (h.Reserved != 0 || h.Word >= words.Length || flags[h.Word] == 0 ||
                h.Length != (ulong)words[h.Word].Length || h.Offset > info.Units || h.Length > info.Units - h.Offset ||
                (i > 0 && (h.Offset < hits[i-1].Offset || h.Offset == hits[i-1].Offset && h.Length <= hits[i-1].Length)))
                throw new IOException("Native literal span differs.");
            evidence[i] = new((long)h.Offset, (int)h.Length, words[h.Word]) { RuleIndexes = [0] };
        }
        return new((long)info.Count, flags.Select(f => f != 0).ToArray(), evidence);
    }
    public void Dispose() => handle.Dispose();
}

internal sealed unsafe class NativeLiteralApi
{
    [StructLayout(LayoutKind.Sequential)] internal struct Hit { public ulong Offset, Length; public uint Word, Reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct Info { public ulong Units, Count, Written; public uint Complete, Reserved; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint VersionDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int CompileDelegate(char* flat, nuint n, nuint* ends, nuint m, nint* output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FreeDelegate(nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ScanDelegate(nint program, nuint cap, nint* output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int FeedDelegate(nint scan, char* text, nuint n);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int FinishDelegate(nint scan, uint complete, Hit* hits, nuint cap, byte* flags, nuint m, Info* info);

    internal static readonly Lazy<NativeLiteralApi?> Instance = new(Load);
    internal readonly CompileDelegate Compile;
    internal readonly FreeDelegate FreeProgram, FreeScan;
    internal readonly ScanDelegate NewScan;
    internal readonly FeedDelegate Feed;
    internal readonly FinishDelegate Finish;

    private NativeLiteralApi(nint module)
    {
        T Export<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
        if (Export<VersionDelegate>("fs_literal_abi_v1")() != 1) throw new EntryPointNotFoundException("Literal ABI mismatch.");
        Compile = Export<CompileDelegate>("fs_literal_compile_v1");
        FreeProgram = Export<FreeDelegate>("fs_literal_program_free_v1");
        FreeScan = Export<FreeDelegate>("fs_literal_scan_free_v1");
        NewScan = Export<ScanDelegate>("fs_literal_scan_new_v1");
        Feed = Export<FeedDelegate>("fs_literal_feed_v1");
        Finish = Export<FinishDelegate>("fs_literal_finish_with_words_v1");
    }
    private static NativeLiteralApi? Load()
    {
        // No PATH or arbitrary environment-provided module. A candidate's
        // fixed sibling DLL is the only possible native implementation.
        var path = Path.Combine(AppContext.BaseDirectory, "searchtool_literal_core.dll");
        if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out var module)) return null;
        try { return new(module); } // pin the module for process lifetime
        catch (EntryPointNotFoundException) { NativeLibrary.Free(module); return null; }
    }
    internal static void Check(int code)
    {
        // Never retry the managed algorithm after consuming part of a reader.
        if (code != 0) throw new IOException($"Native literal scan failed ({code}).");
    }
}
#endif
