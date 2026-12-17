namespace Search.Contracts;

public sealed record TextSourceObservation(long Bytes, DateTimeOffset Modified, DateTimeOffset Created,
    long PrefixBytes, string PrefixSha256, string Encoding, string? FileIdentity = null, long? ChangeTime = null);

/// <summary>Progress describes the observed prefix, not a resumable decoder or proof of unread content.</summary>
public sealed record DeferredTextCheck(int Format, long CharactersRead, long StableOffset, TextSourceObservation Source);

public enum RecheckSourceRelation { NoObservedChange, Changed, Unavailable }
public sealed record ResultRecheck(long FromSequence, DateTimeOffset ObservedAt, RecheckSourceRelation SourceRelation);
public enum RecheckOutcome { Committed, AlreadyCommitted, Superseded }
public sealed record CompleteResultRequest(string JobId, string ItemId, long Sequence);
public sealed record CompleteResultResponse(long BaseSequence, RecheckOutcome Outcome, ResultItem? Item, string? Reason = null);

public static class DeferredTextContract
{
    public const int Format = 1;
    public const int AsciiOnlyFormat = 2;
    // This marker describes observed ASCII only, not the encoding of the unread tail.
    public const string AsciiOnlyObservation = "x-filesearch-ascii-only-observation";
    public static DeferredTextCheck Copy(DeferredTextCheck value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Format is not (Format or AsciiOnlyFormat) || value.CharactersRead < 0 || value.StableOffset < 0 ||
            value.StableOffset > value.CharactersRead)
            throw new ArgumentException("按需检查记录无效，请重新扫描。");
        ValidateSource(value.Source);
        if (value.Format == AsciiOnlyFormat &&
            (!StringComparer.Ordinal.Equals(value.Source.Encoding, AsciiOnlyObservation) ||
             value.Source.PrefixBytes != 65536 || value.CharactersRead > 65536))
            throw new ArgumentException("按需检查记录无效，请重新扫描。");
        return value with { Source = value.Source with { } };
    }

    public static void ValidateSource(TextSourceObservation source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Bytes <= 65536 || source.PrefixBytes < 65536 || source.PrefixBytes > source.Bytes ||
            source.PrefixSha256 is null || source.PrefixSha256.Length != 64 || !source.PrefixSha256.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(source.Encoding) || source.Encoding.Length > 64 || source.Encoding.Any(char.IsControl) ||
            source.FileIdentity is { } identity && (identity.Length is < 1 or > 128 || identity.Any(char.IsControl)) ||
            source.ChangeTime < 0 || source.Modified == default || source.Created == default)
            throw new ArgumentException("文件观察记录无效，请重新扫描。");
    }

    public static void ValidateResult(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.DeferredSearch is { } pending)
        {
            _ = Copy(pending);
            if (item.Coverage != ReadCoverage.Deferred || item.IsDirectory || item.CountComplete ||
                item.Match == MatchStatus.Undetermined || item.SourceHash is not null || item.Provider != "text" ||
                item.ArchiveMember is not null || item.MailAttachment is not null || item.LinkedSource is not null ||
                item.FileHashes is not null || item.Recheck is not null || item.Size != pending.Source.Bytes ||
                item.Modified != pending.Source.Modified || item.Reason is not null)
                throw new ArgumentException("按需检查结果无效。");
        }
        else if (item.Coverage == ReadCoverage.Deferred)
            throw new ArgumentException("按需检查结果缺少读取记录。");
        if (item.Recheck is { } recheck && (recheck.FromSequence <= 0 || recheck.ObservedAt == default ||
            !Enum.IsDefined(recheck.SourceRelation) || item.Sequence != 0 && recheck.FromSequence >= item.Sequence))
            throw new ArgumentException("重新检查的结果来源无效。");
    }
}
