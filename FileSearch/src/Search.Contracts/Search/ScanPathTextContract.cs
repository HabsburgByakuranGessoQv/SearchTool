namespace Search.Contracts;

public static class ScanPathTextContract
{
    public const int LegacyMaximumRoots = 64;
    public const int MaximumRoots = 256;
    public static void Validate(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!PreviewLayoutContract.WellFormed(path))
            throw new ArgumentException("位置包含无法安全识别的文字，请重新选择。");
    }

    public static void ValidateRequest(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Roots is { Length: > MaximumRoots } || request.ExcludedRoots is { Length: > 256 })
            throw new ArgumentException("查找或排除的位置数量超过限制。", nameof(request));
        _ = FolderPathFilterContract.Copy(request.FolderFilter);
        foreach (var path in (request.Roots ?? []).Concat(request.ExcludedRoots ?? []))
            if (path is not null) Validate(path);
        Text(request.NameContains);
        foreach (var extension in request.Extensions ?? []) Text(extension);
        var nodes = 0;
        Content(request.Content, 1, ref nodes);
        Name(request.NameCondition, 1, ref nodes);
        foreach (var rule in request.SelectedRules ?? [])
        {
            if (rule is null) continue;
            Text(rule.Id); Text(rule.Name);
            Content(rule.Condition, 1, ref nodes);
            Name(rule.NameCondition, 1, ref nodes);
        }
    }

    private static void Content(RuleCondition? condition, int depth, ref int nodes)
    {
        if (condition is null) return;
        Limit(depth, ref nodes);
        foreach (var word in condition.Words ?? []) Text(word);
        Text(condition.FuzzyText?.Text);
        Reference(condition.WordList, condition.WordListSource);
        if (condition.FileHash is { } hash)
        {
            if (hash.Reference?.Path is { } path) Validate(path);
            if (hash.Snapshot?.Path is { } source) Validate(source);
            foreach (var value in hash.Values ?? []) Text(value);
        }
        foreach (var child in condition.Children ?? []) Content(child, depth + 1, ref nodes);
    }

    private static void Name(NameCondition? condition, int depth, ref int nodes)
    {
        if (condition is null) return;
        Limit(depth, ref nodes);
        Text(condition.Text);
        foreach (var part in condition.Parts ?? []) if (part is not null) Text(part.Text);
        Reference(condition.WordList, condition.WordListSource);
        foreach (var child in condition.Children ?? []) Name(child, depth + 1, ref nodes);
    }

    private static void Reference(WordListReference? reference, WordListSnapshot? source)
    {
        if (reference?.Path is { } path) Validate(path);
        if (source?.Path is { } sourcePath) Validate(sourcePath);
    }

    private static void Text(string? value)
    {
        if (value is not null && !PreviewLayoutContract.WellFormed(value))
            throw new ArgumentException("查找条件包含无法识别的文字，请重新输入。");
    }

    private static void Limit(int depth, ref int nodes)
    {
        if (depth > 64 || ++nodes > 16384) throw new ArgumentException("规则结构无效或超过限制。");
    }
}
