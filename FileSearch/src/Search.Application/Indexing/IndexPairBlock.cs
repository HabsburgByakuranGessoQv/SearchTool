#if SEARCHTOOL_RUST_INDEX_EXPERIMENT
using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Search.Application.Indexing;

internal enum IndexPairMode { Original, Managed, Native }

// Experimental bounded block projection. Only ordinal pair deduplication is
// accelerated; the actual term comparer, budgets, ranges and source leases
// remain with IndexTextAnalyzer. No retained native handle to document text.
internal sealed class IndexPairBlock(IndexPairMode mode, int memoLimit = 65_536) : IDisposable
{
    private const int Block = 8192;
    private const uint None = uint.MaxValue;
    [StructLayout(LayoutKind.Sequential)]
    internal struct Pair { internal uint First, Second, End; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Info { internal uint Written, Last; }
    private Pair[]? scratch;
    private ulong[]? asciiMemo;
    private HashSet<ulong>? other;
    private ContextHandle? context;
    private static long nativeBlocks;
    internal static long NativeBlocks => Interlocked.Read(ref nativeBlocks);
    internal static bool NativeAvailable => NativeApi.Instance.Value is not null;
    internal Pair this[int index] => scratch![index];

    internal bool TryCollect(char[] input, int count, string? previous, out int written, out Rune last)
    {
        written = 0; last = default;
        if (count is < 1 or > Block || input.Length < count || mode == IndexPairMode.Original)
            return false;
        var api = mode == IndexPairMode.Native ? NativeApi.Instance.Value : null;
        if (mode == IndexPairMode.Native && api is null) return false;
        var prior = previous is null ? None : (uint)Rune.GetRuneAt(previous, 0).Value;
        var output = scratch ??= ArrayPool<Pair>.Shared.Rent(Block);
        Info info;
        if (api is null)
        {
            if (!CollectManaged(input.AsSpan(0, count), prior, output, out info)) return false;
        }
        else
        {
            info = default;
            int status;
            unsafe
            {
                if (context is null)
                {
                    nint handle = 0;
                    var opened = api.New((uint)memoLimit, &handle);
                    if (opened != 0 || handle == 0)
                    {
                        if (handle != 0) api.Free(handle);
                        throw new IOException("Native index memo could not be created.");
                    }
                    context = new ContextHandle(handle, api.Free);
                }
                bool borrowed = false;
                try
                {
                    context.DangerousAddRef(ref borrowed);
                    fixed (char* source = input)
                    fixed (Pair* destination = output)
                        status = api.Collect(context.DangerousGetHandle(), source, (uint)count, prior, destination, Block, &info);
                }
                finally { if (borrowed) context.DangerousRelease(); }
            }
            if (status == 1) return false; // discard all tentative output
            if (status != 0) throw new IOException($"Native index block failed ({status}).");
        }
        if (info.Written > count || !Scalar(info.Last) ||
            Rune.DecodeLastFromUtf16(input.AsSpan(0, count), out last, out _) != OperationStatus.Done ||
            (uint)last.Value != info.Last) throw new IOException("Index block result differs.");
        uint end = 0;
        for (var i = 0; i < (int)info.Written; i++)
        {
            var p = output[i];
            if (!Scalar(p.First) || !Scalar(p.Second) || p.End <= end || p.End > count)
                throw new IOException("Index pair position differs.");
            end = p.End;
            var prefix = input.AsSpan(0, (int)end);
            if (Rune.DecodeLastFromUtf16(prefix, out var second, out var width) != OperationStatus.Done ||
                (uint)second.Value != p.Second) throw new IOException("Index pair suffix differs.");
            if (prefix.Length == width)
            {
                if (p.First != prior) throw new IOException("Index pair prior scalar differs.");
            }
            else if (Rune.DecodeLastFromUtf16(prefix[..^width], out var first, out _) != OperationStatus.Done ||
                (uint)first.Value != p.First) throw new IOException("Index pair prefix differs.");
        }
        written = (int)info.Written;
        if (api is not null) Interlocked.Increment(ref nativeBlocks);
        return true;
    }

    // Like-for-like managed competitor: same persistent, bounded exact
    // memo, ASCII bitmap, first encounter order and validation overhead.
    private bool CollectManaged(ReadOnlySpan<char> input, uint previous, Pair[] output, out Info info)
    {
        info = default;
        if (memoLimit is < 1 or > 65_536) throw new ArgumentOutOfRangeException(nameof(memoLimit));
        var ascii = asciiMemo ??= new ulong[256];
        var position = 0; var written = 0;
        while (position < input.Length)
        {
            if (Rune.DecodeFromUtf16(input[position..], out var rune, out var width) != OperationStatus.Done)
            {
                // The original path must consume the rejected block. Drop
                // tentative keys rather than suppress a term on a later call.
                Array.Clear(ascii); other?.Clear();
                return false;
            }
            position += width;
            var scalar = (uint)rune.Value;
            if (previous != None)
            {
                bool fresh;
                if (previous < 128 && scalar < 128)
                {
                    var key = (int)(previous * 128 + scalar);
                    var mask = 1UL << (key & 63);
                    ref var slot = ref ascii[key >> 6];
                    fresh = (slot & mask) == 0; slot |= mask;
                }
                else
                {
                    var key = ((ulong)previous << 21) | scalar;
                    var memo = other ??= new();
                    fresh = memo.Count < memoLimit ? memo.Add(key) : !memo.Contains(key);
                }
                if (fresh) output[written++] = new() { First = previous, Second = scalar, End = (uint)position };
            }
            previous = scalar;
        }
        info = new() { Written = (uint)written, Last = previous };
        return true;
    }
    private static bool Scalar(uint value) => value <= 0x10ffff && value is not (>= 0xd800 and <= 0xdfff);
    internal static string Term(Pair pair) => string.Create(
        (pair.First < 0x10000 ? 1 : 2) + (pair.Second < 0x10000 ? 1 : 2), pair,
        static (span, p) => new Rune((int)p.Second).EncodeToUtf16(span[new Rune((int)p.First).EncodeToUtf16(span)..]));
    public void Dispose()
    {
        context?.Dispose(); context = null;
        if (scratch is { } buffer) { scratch = null; ArrayPool<Pair>.Shared.Return(buffer, clearArray: true); }
        other?.Clear(); other = null;
        if (asciiMemo is { } ascii) Array.Clear(ascii);
        asciiMemo = null;
    }

    private sealed class ContextHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly NativeApi.FreeDelegate release;
        internal ContextHandle(nint value, NativeApi.FreeDelegate free) : base(true)
        { release = free; SetHandle(value); }
        protected override bool ReleaseHandle() { release(handle); return true; }
    }
    private sealed unsafe class NativeApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint VersionDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int CollectDelegate(
            nint context, char* source, uint length, uint prior, Pair* output, uint capacity, Info* info);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int NewDelegate(uint limit, nint* output);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FreeDelegate(nint context);
        internal static readonly Lazy<NativeApi?> Instance = new(Load);
        internal readonly CollectDelegate Collect;
        internal readonly NewDelegate New;
        internal readonly FreeDelegate Free;
        private NativeApi(nint module)
        {
            var version = Marshal.GetDelegateForFunctionPointer<VersionDelegate>(NativeLibrary.GetExport(module, "fs_index_pair_abi_v2"));
            if (version() != 2) throw new EntryPointNotFoundException("Index pair ABI mismatch.");
            Collect = Marshal.GetDelegateForFunctionPointer<CollectDelegate>(NativeLibrary.GetExport(module, "fs_index_pair_collect_v2"));
            New = Marshal.GetDelegateForFunctionPointer<NewDelegate>(NativeLibrary.GetExport(module, "fs_index_pair_context_new_v2"));
            Free = Marshal.GetDelegateForFunctionPointer<FreeDelegate>(NativeLibrary.GetExport(module, "fs_index_pair_context_free_v2"));
        }
        private static NativeApi? Load()
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return null;
            var path = Path.Combine(AppContext.BaseDirectory, "searchtool_literal_core.dll");
            if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out var module)) return null;
            try { return new(module); } // process lifetime; fixed sibling candidate
            catch (EntryPointNotFoundException) { NativeLibrary.Free(module); return null; }
        }
    }
}
#endif
