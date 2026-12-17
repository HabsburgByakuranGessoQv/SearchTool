using System.Text.Json.Serialization;

namespace Search.Contracts;

// Request-local selection only. It never installs, invokes or changes a converter.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DocumentReaderSelection
{
    [JsonRequired]
    public string[] DisabledExtensions { get; init; } = [];

    public static DocumentReaderSelection? Copy(DocumentReaderSelection? value)
    {
        if (value is null) return null;
        if (value.DisabledExtensions is null || value.DisabledExtensions.Length > 64)
            throw new ArgumentException("停用文档转换的类型最多64种。");
        var extensions = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in value.DisabledExtensions)
        {
            if (item is null || item.Length is < 2 or > 17 || item[0] != '.' ||
                item.Skip(1).Any(character => !char.IsAsciiLetterOrDigit(character)))
                throw new ArgumentException("停用类型请使用 .pdf 这样的后缀，不接受路径或通配符。");
            extensions.Add(item.ToLowerInvariant());
        }
        return extensions.Count == 0 ? null : new() { DisabledExtensions = extensions.ToArray() };
    }

    public static DocumentReaderSelection? Parse(string text)
    {
        if (text.Length > 2048) throw new ArgumentException("停用文档转换的类型过长。");
        return Copy(new() { DisabledExtensions = text.Split([';', ',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries) });
    }

    public static bool Same(DocumentReaderSelection? left, DocumentReaderSelection? right) =>
        (Copy(left)?.DisabledExtensions ?? []).SequenceEqual(Copy(right)?.DisabledExtensions ?? [], StringComparer.Ordinal);

    public static bool IsDisabled(DocumentReaderSelection? value, string extension) =>
        value?.DisabledExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase) == true;
}
