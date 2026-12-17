using System.Text;
using System.Text.Json;

namespace Search.Contracts;

// The producer and consumer use one policy. A malformed reply cannot turn missing
// observations or incomplete reads into a confirmed disappearance.
public static class ScanComparisonDecisions
{
    public static ScanComparisonDecision Evaluate(ScanComparisonContext context,
        ScanComparisonObservation? earlier, ScanComparisonObservation? later)
    {
        ValidateContext(context);
        earlier = CopyObservation(earlier, context.Earlier);
        later = CopyObservation(later, context.Later);
        if (earlier is null && later is null || earlier is not null && later is not null && LocationKey(earlier) != LocationKey(later))
            throw Invalid();
        var reasons = new HashSet<ScanComparisonReason>();
        if (context.Earlier.LocationsHash != context.Later.LocationsHash) reasons.Add(ScanComparisonReason.LocationsDiffer);
        if (context.Earlier.ConditionsHash != context.Later.ConditionsHash) reasons.Add(ScanComparisonReason.ConditionsDiffer);
        if (!Finished(context.Earlier) || !Finished(context.Later)) reasons.Add(ScanComparisonReason.ScanNotFinished);
        // A recheck is a later observation, not a fact from the original scan time.
        var earlierThrough = earlier?.RecheckedAt ?? context.Earlier.Finished;
        var laterFrom = later?.RecheckedAt ?? context.Later.Started;
        if (earlierThrough is null || earlierThrough > laterFrom)
            reasons.Add(ScanComparisonReason.ObservationTimesOverlap);
        Inspect(earlier, true, reasons);
        Inspect(later, false, reasons);
        if (earlier is not null && later is not null)
        {
            if (string.IsNullOrWhiteSpace(earlier.Provider) || string.IsNullOrWhiteSpace(later.Provider) ||
                !StringComparer.Ordinal.Equals(earlier.Provider, later.Provider))
                reasons.Add(ScanComparisonReason.ReaderIdentityUnconfirmed);
            if (earlier.ArchiveMember is { } oldMember && later.ArchiveMember is { } newMember &&
                oldMember.ContainerSha256 != newMember.ContainerSha256 ||
                earlier.MailAttachment is { } oldAttachment && later.MailAttachment is { } newAttachment &&
                oldAttachment.MessageSha256 != newAttachment.MessageSha256)
                reasons.Add(ScanComparisonReason.ContainerVersionChanged);
        }
        var change = (earlier?.Match, later?.Match) switch
        {
            (MatchStatus.Matched, MatchStatus.Matched) => ScanComparisonChange.StillMatched,
            (MatchStatus.Matched, MatchStatus.NotMatched or null) => ScanComparisonChange.NoLongerMatched,
            (MatchStatus.NotMatched or null, MatchStatus.Matched) => ScanComparisonChange.NewMatch,
            (MatchStatus.NotMatched, MatchStatus.NotMatched) => ScanComparisonChange.StillNotMatched,
            _ => ScanComparisonChange.Undetermined
        };
        return new(change, reasons.Count == 0 && change != ScanComparisonChange.Undetermined,
            reasons.Order().ToArray());
    }

    public static ScanComparisonPage ValidatePage(ScanComparisonPage page, ScanComparisonQuery request,
        ScanComparisonContext? expectedContext = null)
    {
        request = ScanComparisonQueryContract.Copy(request);
        if (page is null) throw Invalid();
        ValidateContext(page.Context);
        if (page.Context.Earlier.JobId != request.EarlierJobId || page.Context.Later.JobId != request.LaterJobId ||
            request.EarlierBoundary is { } left && page.Context.Earlier.Boundary != left ||
            request.LaterBoundary is { } right && page.Context.Later.Boundary != right ||
            expectedContext is not null && page.Context != expectedContext ||
            page.Rows is null || page.Rows.Length > request.PageSize ||
            page.ExaminedPairs < page.Rows.Length || page.ExaminedPairs > ScanComparisonQueryContract.MaximumExaminedPairs ||
            page.NextCursor is not null && (page.NextCursor.Length is < 1 or > ScanComparisonQueryContract.MaximumCursorCharacters ||
                !PreviewLayoutContract.WellFormed(page.NextCursor) || page.NextCursor.Any(char.IsControl) ||
                page.ExaminedPairs == 0 || page.NextCursor == request.Cursor)) throw Invalid();
        var rows = new ScanComparisonRow[page.Rows.Length];
        ScanComparisonObservation? previous = null;
        for (var index = 0; index < rows.Length; index++)
        {
            var row = page.Rows[index] ?? throw Invalid();
            var earlier = CopyObservation(row.Earlier, page.Context.Earlier);
            var later = CopyObservation(row.Later, page.Context.Later);
            var expected = Evaluate(page.Context, earlier, later);
            if (row.Decision is null || row.Decision.Reasons is null || row.Decision.Change != expected.Change ||
                row.Decision.Confirmed != expected.Confirmed || !row.Decision.Reasons.SequenceEqual(expected.Reasons) ||
                request.Change is { } change && expected.Change != change || request.ConfirmedOnly && !expected.Confirmed) throw Invalid();
            var position = earlier ?? later ?? throw Invalid();
            if (previous is not null && ComparePositions(previous, position) >= 0) throw Invalid();
            previous = position; rows[index] = new(earlier, later, expected);
        }
        return page with { Context = page.Context with { Earlier = page.Context.Earlier with { }, Later = page.Context.Later with { } }, Rows = rows };
    }
    public static void ValidateContext(ScanComparisonContext context)
    {
        if (context is null) throw Invalid();
        ValidateStamp(context.Earlier); ValidateStamp(context.Later);
        if (context.Earlier.JobId == context.Later.JobId || context.Earlier.Started > context.Later.Started) throw Invalid();
    }
    private static void ValidateStamp(ScanComparisonStamp stamp)
    {
        if (stamp is null || !ScanComparisonQueryContract.Id(stamp.JobId) || stamp.Boundary < 0 || stamp.Started == default ||
            stamp.Finished < stamp.Started || !Enum.IsDefined(stamp.Status) || !Hash(stamp.LocationsHash) || !Hash(stamp.ConditionsHash)) throw Invalid();
    }
    private static ScanComparisonObservation? CopyObservation(ScanComparisonObservation? item, ScanComparisonStamp stamp)
    {
        if (item is null) return null;
        if (item.JobId != stamp.JobId || !ScanComparisonQueryContract.Id(item.ItemId) || item.Sequence <= 0 || item.Sequence > stamp.Boundary ||
            !Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage) ||
            item.SourceHash is not null && !Hash(item.SourceHash) ||
            item.Provider is not null && (item.Provider.Length > 128 || !PreviewLayoutContract.WellFormed(item.Provider)) ||
            item.Reason is not null && (item.Reason.Length > 65536 || !PreviewLayoutContract.WellFormed(item.Reason)) ||
            item.RecheckedAt is { } observed && observed < stamp.Started ||
            item.RecheckedAt.HasValue != item.SourceRelation.HasValue || item.SourceRelation is { } relation && !Enum.IsDefined(relation))
            throw Invalid();
        _ = LocationKey(item);
        return item with
        {
            ArchiveMember = item.ArchiveMember is null ? null : ArchiveMemberContract.Copy(item.ArchiveMember),
            MailAttachment = item.MailAttachment is null ? null : MailAttachmentContract.Copy(item.MailAttachment)
        };
    }
    public static string LocationKey(ScanComparisonObservation item)
    {
        if (item is null || item.Path is not { Length: > 0 and <= 32767 } || !PreviewLayoutContract.WellFormed(item.Path) ||
            item.Path.Contains('\0') || item.ArchiveMember is not null && item.MailAttachment is not null) throw Invalid();
        if (item.ArchiveMember is { } archive)
        {
            archive = ArchiveMemberContract.Copy(archive);
            if (item.IsDirectory || item.Path != archive.ContainerPath || item.ItemId != ArchiveMemberContract.ResultId(archive)) throw Invalid();
            return JsonSerializer.Serialize(new object[] { archive.Route is null ? "archive" : "archive-compound", item.Path, archive.EntryIndex, archive.EntryName }, Protocol.Json);
        }
        if (item.MailAttachment is { } mail)
        {
            mail = MailAttachmentContract.Copy(mail);
            if (item.IsDirectory || item.Path != mail.MessagePath || item.ItemId != MailAttachmentContract.ResultId(mail)) throw Invalid();
            return JsonSerializer.Serialize(new object[] { "mail", item.Path, mail.PartIndex, mail.Name }, Protocol.Json);
        }
        return JsonSerializer.Serialize(new object[] { item.IsDirectory ? "folder" : "file", item.Path }, Protocol.Json);
    }
    public static int ComparePositions(ScanComparisonObservation left, ScanComparisonObservation right)
    {
        static int Binary(string first, string second) => Encoding.UTF8.GetBytes(first).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(second));
        static (int Kind, int Ordinal, string Name) Member(ScanComparisonObservation item) =>
            item.ArchiveMember is { } archive ? (archive.Route is null ? 2 : 4, archive.EntryIndex, archive.EntryName) :
            item.MailAttachment is { } mail ? (3, mail.PartIndex, mail.Name) : (item.IsDirectory ? 1 : 0, -1, "");
        var compared = Binary(left.Path, right.Path);
        if (compared != 0) return compared;
        var first = Member(left); var second = Member(right);
        compared = first.Kind.CompareTo(second.Kind);
        if (compared == 0) compared = first.Ordinal.CompareTo(second.Ordinal);
        return compared == 0 ? Binary(first.Name, second.Name) : compared;
    }
    private static void Inspect(ScanComparisonObservation? item, bool earlier, HashSet<ScanComparisonReason> reasons)
    {
        if (item is null)
        {
            reasons.Add(earlier ? ScanComparisonReason.EarlierObservationMissing : ScanComparisonReason.LaterObservationMissing); return;
        }
        if (item.Coverage != ReadCoverage.Complete || item.Match == MatchStatus.Undetermined || item.HasDeferredRead)
            reasons.Add(earlier ? ScanComparisonReason.EarlierReadIncomplete : ScanComparisonReason.LaterReadIncomplete);
        if (item.SourceRelation == RecheckSourceRelation.Unavailable)
            reasons.Add(earlier ? ScanComparisonReason.EarlierSourceUnavailable : ScanComparisonReason.LaterSourceUnavailable);
        if (item.Reason is ResultItem.ChangedDuringReadReason or ResultItem.ChangedDuringReadWithCleanupReason)
            reasons.Add(ScanComparisonReason.SourceChangedDuringRead);
        if (item.Coverage == ReadCoverage.Excluded && item.Reason is ArchiveMemberContract.RetiredReason or MailAttachmentContract.RetiredReason)
            reasons.Add(ScanComparisonReason.RetiredObservation);
    }
    private static bool Finished(ScanComparisonStamp stamp) =>
        stamp.Finished is not null && stamp.Status is JobStatus.Completed or JobStatus.CompletedWithIssues;
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static ArgumentException Invalid() => new("扫描对照的观察、边界或变化结论无法确认。");
}

