using Search.Contracts;
using Search.Engine;

namespace Search.Application;

public static class NameConditions
{
    public static NameCondition Copy(NameCondition condition)
    {
        var nodes = 0;
        var parts = 0;
        var characters = 0;
        return CopyNode(condition, 1, ref nodes, ref parts, ref characters);
    }

    public static CompiledNameCondition Compile(NameCondition condition, bool matchCase,
        bool normalizePathSeparators = false) => CompiledNameCondition.Compile(ToEngine(Copy(condition), normalizePathSeparators), matchCase);

    public static void ValidateTemplate(NameCondition condition) =>
        _ = CompiledNameCondition.Compile(ToEngine(Copy(condition), false, true));

    public static NameCondition ToTemplate(NameCondition condition) => RestoreReference(Copy(condition));

    private static NameCondition RestoreReference(NameCondition condition)
    {
        if (condition.WordList is { } reference)
            return condition with
            {
                Type = NameConditionType.WordList, Text = "", Parts = [], Children = [],
                FromStart = false, ToEnd = false, WholeWords = false, WordListSource = null,
                WordList = reference with { PreviewSha256 = condition.WordListSource?.Sha256 ?? reference.PreviewSha256 }
            };
        return condition with { Children = condition.Children.Select(RestoreReference).ToArray() };
    }

    private static NameCondition CopyNode(NameCondition condition, int depth, ref int nodes, ref int parts, ref int characters)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (depth > 8 || ++nodes > NameCondition.MaximumNodes || !Enum.IsDefined(condition.Type) || condition.Text is null ||
            condition.Parts is null || condition.Children is null || condition.Parts.Length > 64 || condition.Children.Length > 64 ||
            (parts += condition.Parts.Length) > NameCondition.MaximumParts) throw Invalid();
        AddText(condition.Text, ref characters);
        WordListReference? reference = null;
        WordListSnapshot? source = null;
        if (condition.WordList is { } supplied)
        {
            reference = WordListContract.CopyReference(supplied);
            if (condition.Type == NameConditionType.WordList)
            {
                if (condition.WordListSource is not null || condition.Text.Length != 0 || condition.Parts.Length != 0 ||
                    condition.Children.Length != 0 || condition.FromStart || condition.ToEnd || condition.WholeWords) throw Invalid();
                return condition with { WordList = reference, WordListSource = null, Parts = [], Children = [] };
            }
            if (condition.Type != NameConditionType.Any || condition.WordListSource is null) throw Invalid();
            source = WordListContract.CopySnapshot(condition.WordListSource, reference);
            if (source.Entries != condition.Children.Length) throw Invalid();
        }
        else if (condition.Type == NameConditionType.WordList || condition.WordListSource is not null) throw Invalid();
        var group = condition.Type is NameConditionType.All or NameConditionType.Any or NameConditionType.Not;
        if (group)
        {
            if (condition.Text.Length != 0 || condition.Parts.Length != 0 || condition.Children.Length == 0 ||
                condition.Type == NameConditionType.Not && condition.Children.Length != 1 ||
                condition.FromStart || condition.ToEnd || condition.WholeWords) throw Invalid();
        }
        else if (condition.Children.Length != 0) throw Invalid();
        if (condition.Type == NameConditionType.Pattern)
        {
            if (condition.Text.Length != 0 || !condition.Parts.Any(part => part?.Type is NamePartType.Text or
                NamePartType.AnyText or NamePartType.OneCharacter or NamePartType.LegacyCharacter)) throw Invalid();
        }
        else if (!group)
        {
            if (condition.Parts.Length != 0 || condition.FromStart || condition.ToEnd) throw Invalid();
            if (condition.Type == NameConditionType.NoExtension)
            {
                if (condition.Text.Length != 0 || condition.WholeWords) throw Invalid();
            }
            else if (condition.Text.Length == 0) throw Invalid();
        }
        var copiedParts = new NamePart[condition.Parts.Length];
        for (var i = 0; i < copiedParts.Length; i++)
        {
            var part = condition.Parts[i];
            if (part is null || !Enum.IsDefined(part.Type) || part.Text is null ||
                (part.Type == NamePartType.Text ? part.Text.Length == 0 : part.Text.Length != 0)) throw Invalid();
            AddText(part.Text, ref characters);
            copiedParts[i] = part with { };
        }
        var children = new NameCondition[condition.Children.Length];
        for (var i = 0; i < children.Length; i++)
            children[i] = CopyNode(condition.Children[i], depth + 1, ref nodes, ref parts, ref characters);
        return condition with { Parts = copiedParts, Children = children, WordList = reference, WordListSource = source };
    }

    private static NameExpression ToEngine(NameCondition condition, bool normalizePathSeparators = false, bool template = false)
    {
        if (template && condition.WordList is not null) return new(NameExpressionKind.NoExtension);
        if (condition.Type == NameConditionType.WordList) throw new ArgumentException("请先读取词表，再开始扫描。");
        return new((NameExpressionKind)condition.Type)
        {
            Text = Normalize(condition.Text, normalizePathSeparators),
            Parts = condition.Parts.Select(part => new NameSegment((NameSegmentKind)part.Type, Normalize(part.Text, normalizePathSeparators))).ToArray(),
            Children = condition.Children.Select(child => ToEngine(child, normalizePathSeparators, template)).ToArray(),
            FromStart = condition.FromStart, ToEnd = condition.ToEnd, WholeWords = condition.WholeWords
        };
    }

    private static string Normalize(string text, bool normalizePathSeparators) =>
        normalizePathSeparators ? text.Replace('/', Path.DirectorySeparatorChar) : text;

    private static void AddText(string text, ref int characters)
    {
        if (text.Length > 1024 || (characters += text.Length) > 8192) throw Invalid();
    }

    private static ArgumentException Invalid() => new("名称条件无效或超过限制，请检查文字和组合条件。");
}
