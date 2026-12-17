using System.Runtime.InteropServices;

namespace Search.Worker.Filters;

// This adapter neither discovers nor activates a COM server. It may only receive an
// explicitly approved instance inside the separately supervised restricted worker.
internal sealed class NativeFilterTextSource(IFilterNative filter) : IFilterTextSource
{
    private FilterStatChunk current;
    public int Initialize()
    {
        current = default;
        // Do not request SEARCH_LINKS or property expansion. DISABLE_EMBEDDED is
        // defense in depth only, never a replacement for process access restrictions.
        var attribute = new FilterFullPropertySpec
        {
            PropertySet = StorageProperties,
            Property = new FilterPropertySpec { Kind = 1, Value = 19 } // PID_STG_CONTENTS
        };
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<FilterFullPropertySpec>());
        try
        {
            Marshal.StructureToPtr(attribute, memory, false);
            return filter.Init(2048, 1, memory, out _);
        }
        finally { Marshal.FreeHGlobal(memory); }
    }
    public int NextChunk(out FilterChunkDescriptor descriptor)
    {
        // GetChunk may retain descriptor members on CHUNK_NO_BREAK. Do not zero the
        // native structure between calls and do not dereference filter-owned strings.
        var status = filter.GetChunk(ref current);
        if (status == 0 && (current.Flags != 1 || current.Attribute.PropertySet != StorageProperties ||
            current.Attribute.Property.Kind != 1 || current.Attribute.Property.Value != 19))
            throw new InvalidDataException("IFilter返回非明确正文块，不跨属性拼接文字。");
        descriptor = new(current.Id, current.BreakType, current.Flags, current.Locale,
            current.SourceId, current.SourceStart, current.SourceLength);
        return status;
    }
    public int ReadText(char[] buffer, out uint length)
    {
        if (buffer.Length is < 1 or > 4096) throw new ArgumentException("IFilter读取缓冲区无效。");
        var memory = Marshal.AllocHGlobal(checked(buffer.Length * sizeof(char)));
        try
        {
            Marshal.Copy(new char[buffer.Length], 0, memory, buffer.Length);
            // Avoid a length-controlled automatic marshal copy from an untrusted COM
            // return count. Copy only after checking the actual fixed allocation.
            length = (uint)buffer.Length;
            var status = filter.GetText(ref length, memory);
            if (length > buffer.Length) throw new InvalidDataException("IFilter返回长度越界。");
            if (status == FilterTextReader.NoMoreText) { length = 0; return status; }
            if (status == 0 || status == FilterTextReader.LastText)
                Marshal.Copy(memory, buffer, 0, (int)length);
            return status;
        }
        finally { Marshal.FreeHGlobal(memory); }
    }
    private static readonly Guid StorageProperties = new("B725F130-47EF-101A-A5F1-02608C9EEBAC");
}

[StructLayout(LayoutKind.Sequential)]
internal struct FilterPropertySpec { public uint Kind; public nuint Value; }
[StructLayout(LayoutKind.Sequential)]
internal struct FilterFullPropertySpec { public Guid PropertySet; public FilterPropertySpec Property; }
[StructLayout(LayoutKind.Sequential)]
internal struct FilterStatChunk
{
    public uint Id, BreakType, Flags, Locale;
    public FilterFullPropertySpec Attribute;
    public uint SourceId, SourceStart, SourceLength;
}
[StructLayout(LayoutKind.Sequential)]
internal struct FilterRegion { public uint Chunk, Start, Extent; }

[ComImport, Guid("89BCB740-6119-101A-BCB7-00DD010655AF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFilterNative
{
    [PreserveSig] int Init(uint flags, uint count, IntPtr attributes, out uint outputFlags);
    [PreserveSig] int GetChunk(ref FilterStatChunk chunk);
    [PreserveSig] int GetText(ref uint count, IntPtr text);
    [PreserveSig] int GetValue(out IntPtr value);
    [PreserveSig] int BindRegion(FilterRegion region, ref Guid interfaceId, out IntPtr result);
}
