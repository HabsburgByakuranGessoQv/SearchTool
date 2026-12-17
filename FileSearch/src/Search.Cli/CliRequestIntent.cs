using System.Text.Json;
using Search.Contracts;

namespace Search.Cli;

// Compare submitted intent, not the newly frozen external source values. A retry
// with the same durable key must keep the original task and its original snapshot.
// All unrelated/new request fields remain in the JSON comparison and fail closed.
internal static class CliRequestIntent
{
    internal static bool Same(ScanRequest submitted, ScanRequest accepted) =>
        JsonSerializer.Serialize(Normalize(submitted, submission: true), Protocol.Json) ==
        JsonSerializer.Serialize(Normalize(accepted, submission: false), Protocol.Json);

    private static ScanRequest Normalize(ScanRequest request, bool submission)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SelectedRules is null || request.SelectedRules.Length > 64) throw Invalid();
        var nodes = 0;
        return request with
        {
            Content = request.Content is null ? null : Body(request.Content, 0),
            NameCondition = request.NameCondition is null ? null : Name(request.NameCondition, 0),
            SelectedRules = request.SelectedRules.Select(rule =>
            {
                if (rule is null) throw Invalid();
                return rule.ForExecution() with { Condition = Body(rule.Condition, 0),
                    NameCondition = rule.NameCondition is null ? null : Name(rule.NameCondition, 0) };
            }).ToArray()
        };

        RuleCondition Body(RuleCondition value, int depth)
        {
            Bound(value, depth);
            if (value.WordList is { } reference)
                return value with { Type = ConditionType.WordList, Words = [], Children = [], WordListSource = null,
                    WordList = submission && value.WordListSource is { } original ? reference with { PreviewSha256 = original.Sha256 } : reference };
            if (value.Children is null) throw Invalid();
            return value with { Children = value.Children.Select(child => Body(child, depth + 1)).ToArray(),
                FileHash = value.FileHash is { Source: not FileHashSourceKind.Values } hash ?
                    hash with { Values = [], Snapshot = null } : value.FileHash };
        }
        NameCondition Name(NameCondition value, int depth)
        {
            Bound(value, depth);
            if (value.WordList is { } reference)
                // Name-list resolution replaces the whole name expression. Its
                // stable intent is the exact reference in this name-only position.
                return new() { Type = NameConditionType.WordList, WordList = submission && value.WordListSource is { } original
                    ? reference with { PreviewSha256 = original.Sha256 } : reference };
            if (value.Children is null) throw Invalid();
            return value with { Children = value.Children.Select(child => Name(child, depth + 1)).ToArray() };
        }
        void Bound(object? value, int depth)
        { if (value is null || depth > 32 || ++nodes > 8192) throw Invalid(); }
    }
    private static InvalidDataException Invalid() => new("任务回复中的条件意图无法确认。");
}
