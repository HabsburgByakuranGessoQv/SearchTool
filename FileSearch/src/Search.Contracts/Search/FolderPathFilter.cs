using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Diagnostics;

namespace Search.Contracts;

public enum FolderExpressionMode { PlainText, RegularExpression, Boolean }

/// <summary>Explicit expressions matched against the containing folder, never the final file name.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FolderPathFilter
{
    public string[] Included { get; init; } = [];
    public string[] Excluded { get; init; } = [];
    public bool MatchCase { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public FolderExpressionMode Mode { get; init; }
    // Each additional leaf must also match. This is a flat conjunction, not an expression tree.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FolderPathFilter[]? Required { get; init; }
}

public static class FolderPathFilterContract
{
    public const int MaximumFragments = 32;
    public const int MaximumFragmentLength = 1024;
    public const int MaximumCharacters = 8192;
    public const int MaximumFilters = 33;
    public const int MaximumCombinedFragments = 128;
    public const int MaximumCombinedCharacters = 32768;

    public static FolderPathFilter? Copy(FolderPathFilter? value) => Combine(value, []);

    public static FolderPathFilter? CopySingle(FolderPathFilter? value)
    {
        if (value?.Required is { Length: > 0 }) throw new ArgumentException("单个公共组只能保存一组目录文字条件。");
        return Copy(value);
    }

    public static FolderPathFilter? Combine(FolderPathFilter? primary, IEnumerable<FolderPathFilter?> additional)
        => Combine(primary, additional, validateExpressions: true);

    // The matcher compiles each retained expression as it constructs its predicates.
    internal static FolderPathFilter? CopyForMatcher(FolderPathFilter? value)
        => Combine(value, [], validateExpressions: false);

    private static FolderPathFilter? Combine(FolderPathFilter? primary, IEnumerable<FolderPathFilter?> additional, bool validateExpressions)
    {
        ArgumentNullException.ThrowIfNull(additional);
        var leaves = new List<FolderPathFilter>(); var fragments = 0; var characters = 0;
        Add(primary);
        var inputs = 0;
        foreach (var filter in additional)
        {
            if (++inputs > MaximumFilters) throw Invalid();
            Add(filter);
        }
        if (leaves.Count == 0) return null;
        return leaves[0] with { Required = leaves.Count == 1 ? null : leaves.Skip(1).ToArray() };

        void Add(FolderPathFilter? filter)
        {
            if (filter is null) return;
            AddLeaf(filter);
            if (filter.Required is not { } required) return;
            if (required.Length >= MaximumFilters) throw Invalid();
            foreach (var child in required)
            {
                if (child is null || child.Required is { Length: > 0 }) throw Invalid();
                AddLeaf(child);
            }
        }
        void AddLeaf(FolderPathFilter filter)
        {
            if (!Enum.IsDefined(filter.Mode)) throw Invalid();
            var count = 0; var chars = 0;
            var included = Parts(filter.Included); var excluded = Parts(filter.Excluded);
            if (included.Length == 0 && excluded.Length == 0) return;
            if (leaves.Any(prior => prior.MatchCase == filter.MatchCase && prior.Mode == filter.Mode &&
                prior.Included.SequenceEqual(included, StringComparer.Ordinal) &&
                prior.Excluded.SequenceEqual(excluded, StringComparer.Ordinal))) return;
            if (leaves.Count == MaximumFilters || count > MaximumCombinedFragments - fragments ||
                chars > MaximumCombinedCharacters - characters) throw Invalid();
            fragments += count; characters += chars;
            leaves.Add(new() { Included = included, Excluded = excluded, MatchCase = filter.MatchCase, Mode = filter.Mode });

            string[] Parts(string[] parts)
            {
                if (parts is null || parts.Length > MaximumFragments - count) throw Invalid();
                count += parts.Length;
                var result = new string[parts.Length];
                for (var i = 0; i < parts.Length; i++)
                {
                    var part = parts[i];
                    if (part is null || part.Length is 0 or > MaximumFragmentLength ||
                        part.Any(char.IsControl) || !PreviewLayoutContract.WellFormed(part) ||
                        part.Length > MaximumCharacters - chars) throw Invalid();
                    chars += part.Length;
                    if (validateExpressions)
                    {
                        if (filter.Mode == FolderExpressionMode.RegularExpression) _ = CompileRegex(part, filter.MatchCase);
                        if (filter.Mode == FolderExpressionMode.Boolean) _ = FolderBooleanExpression.Compile(part, filter.MatchCase);
                    }
                    result[i] = filter.Mode == FolderExpressionMode.PlainText ? part.Replace('/', '\\') : part;
                }
                return result.Distinct(StringComparer.Ordinal).ToArray();
            }
        }
    }

    private static ArgumentException Invalid() => new("所在目录条件无效或过多：每组最多32段、8192字符；合计最多33组、128段、32768字符。");

    internal static Regex CompileRegex(string pattern, bool matchCase)
    {
        try { return new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking |
            (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromMilliseconds(100)); }
        catch (NotSupportedException error) { throw new ArgumentException("目录正则使用了不支持的回溯或条件构造，未降级为文字匹配。", error); }
    }
}

// Capture once per discovery/filter. No filesystem access; regex never prunes whole subtrees.
public sealed class FolderPathFilterPredicate
{
    private readonly (Func<string, bool>[] Included, Func<string, bool>[] Excluded)[] filters;
    private readonly bool hasExpressionBudget;
    public FolderPathFilterPredicate(FolderPathFilter? value)
    {
        var copy = FolderPathFilterContract.CopyForMatcher(value);
        FolderPathFilter[] leaves = copy is null ? [] : new[] { copy }.Concat(copy.Required ?? []).ToArray();
        hasExpressionBudget = leaves.Any(filter => filter.Mode != FolderExpressionMode.PlainText);
        filters = leaves.Select(filter => (filter.Included.Select(part => Matcher(part, filter)).ToArray(),
            filter.Excluded.Select(part => Matcher(part, filter)).ToArray())).ToArray();
    }
    public bool Matches(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (filters.Length == 0) return true;
        var spelling = folder.Replace('/', '\\');
        var started = hasExpressionBudget ? Stopwatch.GetTimestamp() : 0;
        foreach (var filter in filters)
        {
            foreach (var excluded in filter.Excluded)
                if (Evaluate(excluded)) return false;
            if (filter.Included.Length == 0) continue;
            var included = false;
            foreach (var candidate in filter.Included)
                if (Evaluate(candidate)) { included = true; break; }
            if (!included) return false;
        }
        return true;
        bool Evaluate(Func<string, bool> match)
        {
            if (hasExpressionBudget && Stopwatch.GetElapsedTime(started) > TimeSpan.FromMilliseconds(250))
                throw new TimeoutException("所在目录表达式超过单项匹配预算，未当作未命中处理。");
            var result = match(spelling);
            if (hasExpressionBudget && Stopwatch.GetElapsedTime(started) > TimeSpan.FromMilliseconds(250))
                throw new TimeoutException("所在目录表达式超过单项匹配预算，未当作未命中处理。");
            return result;
        }
    }

    private static Func<string, bool> Matcher(string part, FolderPathFilter filter)
    {
        if (filter.Mode == FolderExpressionMode.RegularExpression) return FolderPathFilterContract.CompileRegex(part, filter.MatchCase).IsMatch;
        if (filter.Mode == FolderExpressionMode.Boolean) return FolderBooleanExpression.Compile(part, filter.MatchCase);
        var comparison = filter.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return spelling => spelling.Contains(part, comparison);
    }
}
