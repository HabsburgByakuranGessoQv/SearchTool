using Search.Contracts;

namespace Search.Application;

public static class ReferenceFileListRules
{
    public static RuleSet Bind(RuleSet rule, string expression, bool wildcards, ReferenceFileListExpansionResult expansion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(expansion);
        if (rule.NameOnly) throw new ArgumentException("FILELIST 正文来源不能绑定仅名称规则。");
        var condition = RuleTemplates.Copy(expansion.Condition);
        var bytes = ReferenceFileListSnapshot.Encode(expression, wildcards, expansion with { Condition = condition }, cancellationToken);
        // Copy the other rule fields first; validate the attached source below with this operation's cancellation.
        var result = RuleTemplates.CopyRule(rule with
        {
            Condition = condition, BodyTextSource = null, BodyFileListSnapshot = null
        }) with { BodyFileListSnapshot = Convert.ToBase64String(bytes) };
        Validate(result, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public static void Validate(RuleSet rule, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReferenceFileListSourceContract.Read(rule) is not { } bytes) return;
        var restored = ReferenceFileListSnapshot.Decode(bytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // Whole-rule scope controls are independent, as with ordinary retained word-list text.
        if (RuleTextSource.BodyKey(restored.Expansion.Condition) != RuleTextSource.BodyKey(rule.Condition))
            throw new ArgumentException("FILELIST 保存来源与当前条件不一致，请重新准备来源。");
        cancellationToken.ThrowIfCancellationRequested();
    }
}
