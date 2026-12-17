using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Worker.Filters;

internal static class FilterModuleReader
{
    internal static FilterWorkerResponse Read(FilterWorkerRequest request, string sourcePath)
    {
        FilterWorkerContract.Validate(request);
        RestrictedFilterProcess.Require();
        if (RuntimeInformation.ProcessArchitecture.ToString() != request.Architecture)
            throw new InvalidDataException("IFilter进程位数不一致。");
        var modulePath = LocalSourcePathPolicy.Validate(request.ModulePath);
        // Initial deployment scope: an explicitly approved same-architecture DLL
        // directly in the actual process System directory. No third-party folders.
        if (!string.Equals(Path.GetDirectoryName(modulePath), Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(modulePath), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("当前IFilter执行范围只接受已批准的系统目录模块。");
        using var modulePin = OpenOrdinary(modulePath, 128L * 1024 * 1024);
        using (var pe = new PEReader(modulePin, PEStreamOptions.LeaveOpen))
        {
            if (pe.PEHeaders.PEHeader is null || (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0 ||
                pe.PEHeaders.CoffHeader.Machine != (request.Architecture == "X64" ? Machine.Amd64 : Machine.I386))
                throw new InvalidDataException("IFilter模块不是对应位数DLL。");
        }
        modulePin.Position = 0;
        if (Convert.ToHexString(SHA256.HashData(modulePin)) != request.ModuleSha256)
            throw new IOException("IFilter批准模块内容已变化。");
        using var sourcePin = OpenOrdinary(LocalSourcePathPolicy.Validate(sourcePath), FilterWorkerContract.MaximumSourceBytes);
        if (sourcePin.Length != request.SourceBytes || Convert.ToHexString(SHA256.HashData(sourcePin)) != request.SourceSha256)
            throw new IOException("IFilter输入身份不一致。");

        if (!SetDefaultDllDirectories(0x800)) throw new IOException("无法限制IFilter依赖加载目录。");
        var module = LoadLibraryEx(modulePath, IntPtr.Zero, 0x800);
        if (module == IntPtr.Zero) throw new IOException("无法加载批准的IFilter模块。");
        // Intentionally retained until this one-shot worker exits. A filter may own
        // native background threads; FreeLibrary here could unmap live code.
        object? factoryObject = null, filterObject = null;
        using var sourceStream = new FilterInputStream(sourcePin);
        try
        {
            var entry = GetProcAddress(module, "DllGetClassObject");
            if (entry == IntPtr.Zero) throw new InvalidDataException("IFilter模块没有类工厂入口。");
            var getFactory = Marshal.GetDelegateForFunctionPointer<GetClassObject>(entry);
            var classId = request.FilterClass; var factoryId = new Guid("00000001-0000-0000-C000-000000000046");
            var status = getFactory(ref classId, ref factoryId, out var factoryPointer);
            if (status != 0 || factoryPointer == IntPtr.Zero)
            {
                if (factoryPointer != IntPtr.Zero) Marshal.Release(factoryPointer);
                throw new IOException("IFilter类工厂不可用。");
            }
            try { factoryObject = Marshal.GetObjectForIUnknown(factoryPointer); }
            finally { Marshal.Release(factoryPointer); }
            var factory = (IFilterClassFactory)factoryObject;
            var filterId = typeof(IFilterNative).GUID;
            status = factory.CreateInstance(IntPtr.Zero, ref filterId, out var filterPointer);
            if (status != 0 || filterPointer == IntPtr.Zero)
            {
                if (filterPointer != IntPtr.Zero) Marshal.Release(filterPointer);
                throw new IOException("IFilter实例不可用。");
            }
            try { filterObject = Marshal.GetObjectForIUnknown(filterPointer); }
            finally { Marshal.Release(filterPointer); }
            if (filterObject is not IFilterPersistStream persistent || filterObject is not IFilterNative filter)
                throw new InvalidDataException("IFilter未提供只读流载入接口；不会放宽权限或改用文件路径载入。");
            if (persistent.Load(sourceStream) != 0)
                throw new IOException("IFilter未成功载入有界只读流。");
            var extracted = FilterTextReader.Read(new NativeFilterTextSource(filter), CancellationToken.None);
            return new(FilterWorkerContract.Format, request.RequestId, request.ModuleSha256, request.FilterClass,
                request.SourceSha256, request.SourceBytes, request.Architecture, extracted.Chunks, extracted.SkippedValues);
        }
        finally
        {
            // Any hung native release is still subject to the supervisor's deadline.
            try
            {
                if (filterObject is not null && Marshal.IsComObject(filterObject)) Marshal.FinalReleaseComObject(filterObject);
            }
            finally
            {
                // Revoke all cursors before closing the input pin, even on release failure.
                sourceStream.Dispose();
                if (factoryObject is not null && Marshal.IsComObject(factoryObject)) Marshal.FinalReleaseComObject(factoryObject);
            }
        }
    }
    private static FileStream OpenOrdinary(string path, long maximum)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
            throw new IOException("IFilter输入或模块不是已驻留普通文件。");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maximum) { stream.Dispose(); throw new IOException("IFilter输入或模块超出预算。"); }
        return stream;
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetClassObject(ref Guid classId, ref Guid interfaceId, out IntPtr result);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
}
[ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFilterClassFactory
{
    [PreserveSig] int CreateInstance(IntPtr outer, ref Guid interfaceId, out IntPtr result);
    [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool value);
}
