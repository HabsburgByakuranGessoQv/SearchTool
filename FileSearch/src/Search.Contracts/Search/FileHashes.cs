namespace Search.Contracts;

public enum FileHashAlgorithm { Md5, Sha1, Sha256, Sha512 }
public enum FileHashSourceKind { Values, SampleFile, ListFile }
public sealed record FileHashValue(FileHashAlgorithm Algorithm, string Value);

public sealed record FileHashCondition
{
    public FileHashAlgorithm[] Algorithms { get; init; } = [FileHashAlgorithm.Sha256];
    public string[] Values { get; init; } = [];
    public FileHashSourceKind Source { get; init; }
    public WordListReference? Reference { get; init; }
    public FileHashSnapshot? Snapshot { get; init; }
}

public sealed record FileHashSnapshot
{
    public string Path { get; init; } = "";
    public long Bytes { get; init; }
    public DateTimeOffset Modified { get; init; }
    public DateTimeOffset LoadedAt { get; init; }
    public string Sha256 { get; init; } = "";
    public string Encoding { get; init; } = "";
    public int Entries { get; init; }
}

/// <summary>Validates portable comparison data without opening its source.</summary>
public static class FileHashContract
{
    public const string Provider = "文件校验";
    public static string Label(FileHashAlgorithm algorithm) => algorithm switch
    {
        FileHashAlgorithm.Md5 => "MD5", FileHashAlgorithm.Sha1 => "SHA-1",
        FileHashAlgorithm.Sha256 => "SHA-256", FileHashAlgorithm.Sha512 => "SHA-512",
        _ => throw Invalid()
    };
    public static int Length(FileHashAlgorithm algorithm) => algorithm switch
    {
        FileHashAlgorithm.Md5 => 32, FileHashAlgorithm.Sha1 => 40,
        FileHashAlgorithm.Sha256 => 64, FileHashAlgorithm.Sha512 => 128,
        _ => throw Invalid()
    };
    public static bool IsValue(string? value, FileHashAlgorithm algorithm) =>
        value is not null && value.Length == Length(algorithm) && value.All(Uri.IsHexDigit);

    public static FileHashValue[] CopyValues(FileHashValue[] values)
    {
        if (values is null || values.Length is < 1 or > 4 || values.Any(value => value is null ||
            !Enum.IsDefined(value.Algorithm) || !IsValue(value.Value, value.Algorithm)) ||
            values.Select(value => value.Algorithm).Distinct().Count() != values.Length) throw Invalid();
        return values.Select(value => value with { Value = value.Value.ToUpperInvariant() }).ToArray();
    }

    public static string[] ParseValues(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 1048576) throw Invalid();
        var values = text.Split([',', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (values.Length is < 1 or > 4096) throw Invalid();
        return values;
    }

    public static FileHashCondition Copy(FileHashCondition condition, bool template = false)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (!Enum.IsDefined(condition.Source) || condition.Algorithms is null ||
            condition.Algorithms.Length is < 1 or > 4 || condition.Algorithms.Any(a => !Enum.IsDefined(a)) ||
            condition.Algorithms.Distinct().Count() != condition.Algorithms.Length || condition.Values is null ||
            condition.Values.Length > 4096) throw Invalid();
        var algorithms = condition.Algorithms.ToArray();
        var values = condition.Values.Select(value => value is not null && algorithms.Any(a => IsValue(value, a))
            ? value.ToUpperInvariant() : throw Invalid()).ToArray();
        if (condition.Source == FileHashSourceKind.Values)
        {
            if (values.Length == 0 || condition.Reference is not null || condition.Snapshot is not null) throw Invalid();
            return condition with { Algorithms = algorithms, Values = values };
        }
        var reference = WordListContract.CopyReference(condition.Reference ?? throw Invalid());
        if (condition.Source == FileHashSourceKind.SampleFile && reference.Encoding != WordListEncoding.Automatic) throw Invalid();
        var snapshot = condition.Snapshot;
        if (snapshot is null)
        {
            if (values.Length != 0) throw Invalid();
        }
        else
        {
            if (snapshot.Path != reference.Path || snapshot.Bytes < 0 || snapshot.Modified == default ||
                snapshot.LoadedAt == default || !IsValue(snapshot.Sha256, FileHashAlgorithm.Sha256) ||
                snapshot.Encoding is null || snapshot.Encoding.Length > 32 || values.Length == 0 ||
                snapshot.Entries != values.Length || condition.Source == FileHashSourceKind.ListFile &&
                (snapshot.Bytes is < 1 or > 1048576 || snapshot.Encoding.Length == 0) ||
                condition.Source == FileHashSourceKind.SampleFile && (values.Length != algorithms.Length || snapshot.Encoding.Length != 0 ||
                algorithms.Any(a => values.Count(v => IsValue(v, a)) != 1) ||
                algorithms.Contains(FileHashAlgorithm.Sha256) && !values.Contains(snapshot.Sha256, StringComparer.OrdinalIgnoreCase))) throw Invalid();
        }
        return condition with
        {
            Algorithms = algorithms, Values = template ? [] : values, Reference = reference,
            Snapshot = template ? null : snapshot is null ? null : snapshot with { }
        };
    }

    private static ArgumentException Invalid() => new("文件校验条件无效。请选择校验方式，并填写完整校验值或选择本机文件。");
}
