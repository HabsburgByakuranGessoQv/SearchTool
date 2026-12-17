using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Client.ConditionFiles;

internal sealed record ConditionLocationSpelling([property: JsonRequired] string RootsText,
    [property: JsonRequired] string ExcludedText, string[]? LiteralRoots, string[]? LiteralExcluded)
{
    internal ConditionLocationSpelling Copy()
    {
        if (RootsText is null || ExcludedText is null || RootsText.Length > 65536 || ExcludedText.Length > 65536)
            throw new IOException("活动条件的位置原文无效或过长。");
        var copy = new ConditionLocationSpelling(RootsText, ExcludedText, LiteralRoots?.ToArray(), LiteralExcluded?.ToArray());
        copy.ValidateLiteralLines();
        return copy;
    }

    internal string Hash() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, Protocol.Json)));

    internal bool MatchesConcrete(ScanRequest request) =>
        Matches(RootsText, LiteralRoots, request.Roots) && Matches(ExcludedText, LiteralExcluded, request.ExcludedRoots);

    private static bool Matches(string text, string[]? literalPaths, string[] concrete)
    {
        var literal = (literalPaths ?? []).ToHashSet(StringComparer.Ordinal);
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return lines.SequenceEqual(concrete, StringComparer.Ordinal) &&
            lines.All(line => literal.Contains(line) || line == line.Trim() && !line.Contains('%') && !line.Contains('$'));
    }

    internal void ValidateLiteralLines()
    {
        if ((LiteralRoots is null) != (LiteralExcluded is null))
            throw new ArgumentException("暂存位置标记不完整。");
        Validate(RootsText, LiteralRoots);
        Validate(ExcludedText, LiteralExcluded);

        static void Validate(string text, string[]? paths)
        {
            if (text is null) throw new ArgumentException("暂存位置文字缺失。");
            if (paths is null) return;
            var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || !lines.Contains(path) || !seen.Add(path))
                    throw new ArgumentException("暂存位置标记与原文不一致。");
                ScanPathTextContract.Validate(path);
            }
        }
    }
}
