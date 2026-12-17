namespace Search.Contracts;

public static class ReferenceFileListSourceContract
{
    public const int MaximumSnapshotBytes = 2 * 1024 * 1024;
    public const int MaximumEncodedCharacters = (MaximumSnapshotBytes + 2) / 3 * 4;
    public static bool Has(ScanRequest request) => request.SelectedRules?.Any(rule => rule?.BodyFileListSnapshot is not null) == true;

    public static void ValidateSaveSupport(IEnumerable<RuleSet> current, IEnumerable<RuleSet> requested, bool supported)
    {
        if (!supported && (current.Any(rule => rule.BodyFileListSnapshot is not null) || requested.Any(rule => rule.BodyFileListSnapshot is not null)))
            throw new ArgumentException("当前保存调用不能保留FILELIST完整来源，请使用支持该来源的规则编辑入口。");
    }

    public static byte[]? Read(RuleSet rule)
    {
        if (rule.BodyFileListSnapshot is not { } encoded) return null;
        if (rule.NameOnly || rule.BodyTextSource is not null || encoded.Length is < 1 or > MaximumEncodedCharacters)
            throw new ArgumentException("FILELIST 来源与规则类型不一致或超过限制。");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException error) { throw new ArgumentException("FILELIST 来源快照无法识别。", error); }
        if (bytes.Length is < 1 or > MaximumSnapshotBytes || Convert.ToBase64String(bytes) != encoded)
            throw new ArgumentException("FILELIST 来源快照不是完整规范记录。");
        return bytes;
    }
}
