using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Search.Contracts;

namespace Search.Infrastructure.Reading;

// Re-read native defaults rather than .NET's cached TimeZoneInfo.Local.
// Only the digest is retained in cache keys; environment values never enter
// logs, persisted records or UI. Failure makes optional cache reuse ineligible.
internal static class DocumentParseEnvironment
{
    internal static string Read()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var locale = new StringBuilder(85);
        if (GetUserDefaultLocaleName(locale, locale.Capacity) == 0) throw Invalid();
        var language = GetUserDefaultUILanguage();
        var kind = GetDynamicTimeZoneInformation(out var zone);
        if (language == 0 || kind > 2) throw Invalid();
        var parts = new List<string>
        {
            "FileSearch.DocumentParseEnvironment.v1", locale.ToString(), language.ToString(CultureInfo.InvariantCulture),
            kind.ToString(CultureInfo.InvariantCulture), zone.KeyName ?? "", zone.StandardName ?? "", zone.DaylightName ?? "",
            zone.Bias.ToString(CultureInfo.InvariantCulture), zone.StandardBias.ToString(CultureInfo.InvariantCulture),
            zone.DaylightBias.ToString(CultureInfo.InvariantCulture), zone.DynamicDaylightDisabled ? "1" : "0",
            Date(zone.StandardDate), Date(zone.DaylightDate),
            CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name
        };
        foreach (var name in new[] { "TZ", "LANG", "LC_ALL", "LC_CTYPE", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS", "_JAVA_OPTIONS" })
        { parts.Add(name); parts.Add(Environment.GetEnvironmentVariable(name) ?? ""); }
        return Digest(parts);
    }

    internal static string Digest(IReadOnlyList<string> parts)
    {
        if (parts is null || parts.Count is < 1 or > 32) throw Invalid();
        var text = new StringBuilder(); var total = 0;
        foreach (var part in parts)
        {
            if (part is null || part.Length > 8192 || !PreviewLayoutContract.WellFormed(part) ||
                part.Length > 65536 - total) throw Invalid();
            total += part.Length;
            text.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
        }
        var bytes = Encoding.Unicode.GetBytes(text.ToString());
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string Date(SystemTime value) => string.Join(",", new[] { value.Year, value.Month, value.DayOfWeek,
        value.Day, value.Hour, value.Minute, value.Second, value.Milliseconds }.Select(part => part.ToString(CultureInfo.InvariantCulture)));
    private static IOException Invalid() => new("无法确认文档解析环境，本次不复用解析缓存。");
    [StructLayout(LayoutKind.Sequential)] private struct SystemTime
    { internal ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct DynamicZone
    {
        internal int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string? StandardName;
        internal SystemTime StandardDate;
        internal int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string? DaylightName;
        internal SystemTime DaylightDate;
        internal int DaylightBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string? KeyName;
        [MarshalAs(UnmanagedType.U1)] internal bool DynamicDaylightDisabled;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetUserDefaultLocaleName(StringBuilder name, int count);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern ushort GetUserDefaultUILanguage();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint GetDynamicTimeZoneInformation(out DynamicZone zone);
}

