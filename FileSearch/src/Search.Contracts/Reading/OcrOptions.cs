using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum OcrProviderKind { Windows, Tesseract }

// Optional module contract. Not yet part of ScanRequest or a selectable capability.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OcrOptions
{
    public bool Enabled { get; init; }
    public OcrProviderKind Provider { get; init; }
    public string[] Languages { get; init; } = [];

    public static OcrOptions Copy(OcrOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Enum.IsDefined(value.Provider) || value.Languages is null || value.Languages.Length > 4 ||
            value.Enabled && value.Languages.Length == 0 || value.Provider == OcrProviderKind.Windows && value.Languages.Length > 1)
            throw new ArgumentException("OCR提供器或语言选择无效；启用时必须明确选择语言。");
        var languages = value.Languages.ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var language in languages)
            if (language is null || language.Length is < 2 or > 32 || !char.IsAsciiLetter(language[0]) ||
                language.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_') || !seen.Add(language))
                throw new ArgumentException("OCR语言标识无效，不接受路径、表达式或重复语言。");
        // Tesseract documents that language order affects recognition. Do not sort.
        return value with { Languages = languages };
    }

    public static void RequireAvailable(OcrOptions options, IReadOnlyCollection<string> available)
    {
        var value = Copy(options);
        if (!value.Enabled) return;
        ArgumentNullException.ThrowIfNull(available);
        foreach (var language in value.Languages)
            if (!available.Contains(language, StringComparer.Ordinal))
                throw new InvalidOperationException("所选OCR语言在此设备或已验证模型中不可用；不会自动下载或替换语言。");
    }
}
