using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading.Filters;

// Registration is evidence, not approval or a statement that extraction works.
// No HKCU/merged ClassesRoot fallback, DLL loading, installation or invocation occurs.
internal sealed record ObservedFilterRegistration(string Extension, Guid PersistentHandler, Guid FilterClass,
    string ModulePath, string ModuleSha256, Architecture Architecture, string ThreadingModel);

internal static class FilterRegistrationReader
{
    private const string FilterInterface = "{89BCB740-6119-101A-BCB7-00DD010655AF}";
    internal static ObservedFilterRegistration? Read(string extension)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var architecture = RuntimeInformation.ProcessArchitecture;
        var view = architecture switch
        {
            Architecture.X64 => RegistryView.Registry64,
            Architecture.X86 => RegistryView.Registry32,
            _ => throw new NotSupportedException("当前IFilter路线仅核查与进程同位数的x86/x64注册。")
        };
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        return Resolve(extension, architecture, (key, name) =>
        {
            using var entry = machine.OpenSubKey("SOFTWARE\\Classes\\" + key, writable: false);
            if (entry?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not { } value) return null;
            if (entry.GetValueKind(name) != RegistryValueKind.String || value is not string text)
                throw new InvalidDataException("IFilter注册值必须为不展开环境变量的字符串。");
            return text;
        }, InspectModule);
    }

    internal static ObservedFilterRegistration? Resolve(string extension, Architecture architecture,
        Func<string, string, string?> read, Func<string, Architecture, (string Path, string Hash)> inspect)
    {
        ArgumentNullException.ThrowIfNull(read); ArgumentNullException.ThrowIfNull(inspect);
        if (architecture is not (Architecture.X86 or Architecture.X64) || extension is null || extension.Length is < 2 or > 17 ||
            extension[0] != '.' || !extension.AsSpan(1).ToArray().All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("IFilter文件类型或进程位数无效。");
        extension = extension.ToLowerInvariant();
        var persistentValue = Value(read(extension + "\\PersistentHandler", ""));
        if (persistentValue is null) return null; // no guessed ProgID/extension default filter
        var persistent = Identifier(persistentValue);
        var classValue = Value(read("CLSID\\" + persistent.ToString("B") + "\\PersistentAddinsRegistered\\" + FilterInterface, ""));
        if (classValue is null) return null;
        var filter = Identifier(classValue);
        var serverKey = "CLSID\\" + filter.ToString("B") + "\\InprocServer32";
        var module = Value(read(serverKey, "")) ?? throw new InvalidDataException("IFilter进程内模块未登记。");
        var threading = Value(read(serverKey, "ThreadingModel")) ?? "Apartment";
        if (threading is not ("Apartment" or "Both" or "Free" or "Neutral"))
            throw new InvalidDataException("IFilter线程模型无法确认。");
        if (!Path.IsPathFullyQualified(module) || module.Contains('%') || module.Contains('"') ||
            !string.Equals(Path.GetExtension(module), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("IFilter模块须为明确本机DLL路径，不接受展开或命令行。");
        var observed = inspect(module, architecture);
        if (observed.Hash.Length != 64 || !observed.Hash.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("IFilter模块摘要无效。");
        return new(extension, persistent, filter, observed.Path, observed.Hash, architecture, threading);
    }

    private static (string Path, string Hash) InspectModule(string path, Architecture architecture)
    {
        var full = LocalSourcePathPolicy.Validate(path);
        if ((File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
            throw new IOException("IFilter模块不是本机普通已驻留文件。");
        using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 64 or > 128 * 1024 * 1024) throw new InvalidDataException("IFilter模块大小超出核查范围。");
        using (var pe = new PEReader(input, PEStreamOptions.LeaveOpen))
        {
            var machine = pe.PEHeaders.CoffHeader.Machine;
            if (pe.PEHeaders.PEHeader is null ||
                machine != (architecture == Architecture.X64 ? Machine.Amd64 : Machine.I386) ||
                (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0)
                throw new InvalidDataException("IFilter模块格式/位数与隔离进程不一致。");
        }
        input.Position = 0;
        return (full, Convert.ToHexString(SHA256.HashData(input)));
    }
    private static string? Value(string? value)
    {
        if (value is null) return null;
        if (value.Length is < 1 or > 4096 || value.Any(char.IsControl)) throw new InvalidDataException("IFilter注册字符串无效。");
        return value;
    }
    private static Guid Identifier(string value) => Guid.TryParseExact(value, "B", out var id) && id != Guid.Empty
        ? id : throw new InvalidDataException("IFilter注册身份无效。");
}
