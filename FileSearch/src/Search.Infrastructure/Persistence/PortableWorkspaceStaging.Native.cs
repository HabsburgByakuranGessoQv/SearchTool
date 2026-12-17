using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class PortableWorkspaceStaging
{
    // The incomplete store is never exposed as an imported package. The wrapper
    // can only serialize a completely captured, independently validated snapshot.
    public static PortableWorkspaceExportSnapshot CaptureNative(PortableWorkspaceExportCommand request,
        IResultStore store, IResultScopeStore scopes, IPortableResultSource source, DateTimeOffset savedAt,
        CancellationToken cancellationToken = default, Action<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(store); ArgumentNullException.ThrowIfNull(scopes); ArgumentNullException.ThrowIfNull(source);
        var copy = PortableWorkspaceExportContract.Copy(request);
        var header = new PortableWorkspaceHeader(copy.SearchGroups is null ? 2 : 3, copy.Kind,
            Guid.NewGuid().ToString("N"), savedAt, copy.Sessions.Length, copy.ActiveJobId)
            { SearchGroups = PortableSearchHistory.Copy(copy.SearchGroups, copy.Sessions.Select(session => session.JobId)) };
        PortableWorkspaceContract.ValidateHeader(header);
        cancellationToken.ThrowIfCancellationRequested();
        var stage = new PortableWorkspaceStaging();
        try
        {
            using var interruption = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(stage.connection.Handle!));
            using (var transaction = stage.connection.BeginTransaction())
            {
                long records = 0, bytes = 4096 + PortableWorkspaceArchive.EncodeRecord(new() { Kind = "header", Header = header }).Length;
                for (var ordinal = 0; ordinal < copy.Sessions.Length; ordinal++)
                {
                    var selection = copy.Sessions[ordinal];
                    var job = source.ReadPortableJob(selection.JobId, selection.Boundary, cancellationToken);
                    var session = new PortableWorkspaceSession(job, selection.Boundary, selection.SelectionKind,
                        selection.Query, 0, 0, selection.IncludeHistory, selection.View)
                        { AnnotationBoundary = CaptureAnnotationBoundary(selection, source, cancellationToken) };
                    if (selection.Query.IssueGroup is not null)
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.IssueGroupFormat) };
                    if (IssueGroupFilter.IsFailureDetail(selection.Query.IssueGroup))
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.FailureGroupFormat) };
                    // Validate the exact detached values that will be saved, not
                    // mutable objects retained by an interchangeable source.
                    session = Decode(PortableWorkspaceArchive.EncodeRecord(new() { Kind = "session", Session = session })).Session!;
                    job = session.Job;
                    if (job.Request.ExpandCompoundTar)
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.CompoundTarRequestFormat) };
                    if (LegacyFuzzyBudget.Exceeded(job.Request))
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.ExpandedFuzzyFormat) };
                    if (LegacyFuzzyBudget.Exceeded147(job.Request))
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.LargeFuzzyFormat) };
                    if (job.Request.Roots is { Length: > ScanPathTextContract.LegacyMaximumRoots })
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.LargeRootFormat) };
                    if (job.Request.LinkedScan is not null)
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.LinkedScanRequestFormat) };
                    if (LinkedScanSelectionContract.HasDriveRoot(job.Request.LinkedScan))
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.LinkedDriveRootFormat) };
                    if (ReferenceFileListSourceContract.Has(job.Request))
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.FileListSourceFormat) };
                    if (job.Request.FilterReaders is not null)
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.FilterReaderRequestFormat) };
                    if (job.Request.ConverterReaders is not null)
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.ConverterReaderRequestFormat) };
                    if (job.Request.CompressedDocumentMode == CompressedDocumentReadMode.Deep)
                        header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.DeepRequestFormat) };
                    PortableSearchHistory.ValidateTask(header.SearchGroups, job.Id, job.Started);
                    var validation = new PortableSessionValidation(session, PortableWorkspaceContract.Format);
                    if (job.Id != selection.JobId || job.LastSequence != selection.Boundary) throw Invalid("来源任务边界改变。");
                    stage.Execute("INSERT INTO Session VALUES($job,$ordinal,$started,$kind,0,$history,$payload)", transaction,
                        ("$job", job.Id), ("$ordinal", ordinal), ("$started", job.Started.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                        ("$kind", (int)selection.SelectionKind), ("$history", selection.IncludeHistory ? 1 : 0), ("$payload", Array.Empty<byte>()));
                    long sessionRecords = 0, included = 0, membersSeen = 0;
                    if (selection.Scope is { } scope)
                    {
                        if (scopes.GetResultScope(scope.Id, cancellationToken) != scope) throw Invalid("来源范围已变化。");
                        var definition = PortableWorkspaceExportContract.Definition(selection);
                        var fingerprint = ResultScopeContract.Seed(definition);
                        var selected = selection.SelectionKind == ResultScopeKind.Selected;
                        if (!selected && fingerprint != scope.Fingerprint) throw Invalid("视图筛选与冻结范围不一致。");
                        long memberCursor = -1;
                        string? previousId = null;
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var page = scopes.ReadResultScopePage(scope.Id, memberCursor, ResultScopeContract.BatchSize, cancellationToken);
                            if (page.Items is null || page.Items.Length > ResultScopeContract.BatchSize ||
                                page.Items.Length > selection.ExpectedCount - membersSeen ||
                                page.NextCursor is { } next && (page.Items.Length == 0 || next <= memberCursor))
                                throw Invalid("来源范围分页不完整。");
                            var members = page.Items.Select(member => new ResultMemberReference(member.ItemId, member.Sequence)).ToArray();
                            if (selected)
                            {
                                if (members.Length != Math.Min(ResultScopeContract.BatchSize, selection.ExpectedCount - membersSeen))
                                    throw Invalid("所选结果分页不完整。");
                                foreach (var member in members)
                                {
                                    if (previousId is not null && StringComparer.Ordinal.Compare(previousId, member.ItemId) >= 0)
                                        throw Invalid("所选结果重复或顺序改变。");
                                    previousId = member.ItemId;
                                }
                                fingerprint = ResultScopeContract.AppendFingerprint(fingerprint, membersSeen, members);
                            }
                            if (members.Length != 0)
                            {
                                var identities = page.Items.ToDictionary(member => member.ItemId, StringComparer.Ordinal);
                                var snapshots = new HashSet<string>(StringComparer.Ordinal);
                                long after = 0;
                                while (true)
                                {
                                    var versions = source.ReadPortableVersions(job.Id, selection.Boundary, members,
                                        selection.IncludeHistory, after, cancellationToken: cancellationToken);
                                    if (versions.Items is null || versions.Items.Length > PortableResultSourceContract.PageSize ||
                                        versions.NextSequence is not null && versions.Items.Length == 0)
                                        throw Invalid("来源历史分页不完整。");
                                    long last = after;
                                    foreach (var result in CaptureAnnotations(versions.Items, session, source, cancellationToken))
                                    {
                                        var payload = PortableWorkspaceArchive.EncodeRecord(new() { Kind = "result", Result = result });
                                        var captured = Decode(payload).Result ?? throw Invalid("来源记录内容缺失。");
                                        validation.Validate(captured);
                                        var item = captured.Item;
                                        if (item.LegacyMailName)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.LegacyMailPresentationFormat) };
                                        // Capture is private until complete: upgrade the eventual header
                                        // when any selected/history/dependency record requires this route.
                                        if (item.FailureKind is not null)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.FailureKindFormat) };
                                        if (item.SelectedContentSource is not null)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.SelectedContentSourceFormat) };
                                        if (item.LinkedSource is not null)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.LinkedFileSourceFormat) };
                                        if (item.LinkedSource is { } linked && LinkedFileSourceContract.IsDriveRoot(linked.ScopePath))
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.LinkedDriveRootFormat) };
                                        if (item.ArchiveMember?.Route is not null)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.CompoundTarRouteFormat) };
                                        if (item.SelectedContentSource?.Filter is not null)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.FilterContentSourceFormat) };
                                        if (item.SelectedContentSource?.Converter is not null)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.ConverterContentSourceFormat) };
                                        if (item.JointContentRejection is not null)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.JointContentRejectionFormat) };
                                        if (item.Provider == UnselectedContentSource.RejectedProvider)
                                            header = header with { Format = Math.Max(header.Format, PortableWorkspaceContract.JointRejectionDecisionFormat) };
                                        if (!identities.TryGetValue(item.Id, out var identity) || item.Sequence <= last || item.Sequence > identity.Sequence)
                                            throw Invalid("来源历史超出所选版本。");
                                        var role = item.Sequence == identity.Sequence ? PortableResultRole.Snapshot :
                                            selection.IncludeHistory ? PortableResultRole.History : PortableResultRole.Dependency;
                                        if (captured.Role != role) throw Invalid("来源记录角色不一致。");
                                        if (role == PortableResultRole.Snapshot)
                                        {
                                            if (!snapshots.Add(item.Id) || item.Path != identity.Path || item.IsDirectory != identity.IsDirectory ||
                                                JsonSerializer.Serialize(item.ArchiveMember, Protocol.Json) != JsonSerializer.Serialize(identity.ArchiveMember, Protocol.Json) ||
                                                JsonSerializer.Serialize(item.MailAttachment, Protocol.Json) != JsonSerializer.Serialize(identity.MailAttachment, Protocol.Json))
                                                throw Invalid("来源结果身份已变化。");
                                            included++;
                                        }
                                        last = item.Sequence;
                                        if (++records > PortableWorkspaceContract.MaximumRecords) throw Invalid("保存历史超过记录容量。");
                                        sessionRecords++;
                                        AddBytes(payload.Length);
                                        stage.Execute("INSERT INTO Record VALUES($job,$seq,$item,$role,$path,$display,$base,$deferred,$payload)",
                                            transaction, ("$job", item.JobId), ("$seq", item.Sequence), ("$item", item.Id), ("$role", (int)role),
                                            ("$path", item.Path), ("$display", item.DisplayPath), ("$base", item.Recheck?.FromSequence),
                                            ("$deferred", item.DeferredSearch is null ? 0 : 1), ("$payload", payload));
                                        stage.InsertViewOrder(item, selection.Query.Sort, transaction);
                                    }
                                    progress?.Invoke(records);
                                    if (versions.NextSequence is null) break;
                                    if (versions.NextSequence != last || last <= after) throw Invalid("来源历史游标无效。");
                                    after = last;
                                }
                                if (snapshots.Count != members.Length) throw Invalid("来源结果缺失。");
                            }
                            membersSeen += members.Length;
                            if (page.NextCursor is null) break;
                            if (selected && page.NextCursor != membersSeen - 1) throw Invalid("所选范围游标无效。");
                            memberCursor = page.NextCursor.Value;
                        }
                        if (membersSeen != selection.ExpectedCount || selected && fingerprint != scope.Fingerprint ||
                            scopes.GetResultScope(scope.Id, cancellationToken) != scope)
                            throw Invalid("来源范围或完整性已变化。");
                    }
                    else if (selection.SelectionKind != ResultScopeKind.Selected)
                    {
                        var page = store.Query(selection.Query with { Cursor = null, PageSize = 1 }, cancellationToken);
                        if (page.Boundary != selection.Boundary || page.Total != 0 ||
                            !ResultAnnotationFilters.ResponseMatches(selection.Query.AnnotationFilter, page.AnnotationBoundary))
                            throw Invalid("空结果范围已无法确认。");
                    }
                    if (included != selection.ExpectedCount) throw Invalid("保存结果数量不一致。");
                    session = session with { RecordCount = sessionRecords, IncludedCount = included };
                    _ = new PortableSessionValidation(session, PortableWorkspaceContract.Format);
                    var encoded = PortableWorkspaceArchive.EncodeRecord(new() { Kind = "session", Session = session });
                    AddBytes(encoded.Length);
                    stage.Execute("UPDATE Session SET IncludedCount=$count,Payload=$payload WHERE JobId=$job", transaction,
                        ("$count", included), ("$payload", encoded), ("$job", job.Id));
                }
                stage.ValidateRelationships(transaction, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();

                void AddBytes(int length)
                {
                    if (bytes > PortableWorkspaceContract.MaximumBytes - sizeof(int) - length) throw Invalid("会话文件超过容量。");
                    bytes += sizeof(int) + length;
                }
            }
            PortableWorkspaceContract.ValidateHeader(header);
            stage.Execute("PRAGMA query_only=ON;");
            cancellationToken.ThrowIfCancellationRequested();
            return new PortableWorkspaceExportSnapshot(stage, header, copy.Sessions.Select(session => session.JobId).ToArray());
        }
        catch (Exception error)
        {
            try { stage.Dispose(); }
            catch (Exception cleanup) { error.Data["PortableWorkspace.StageCleanup"] = cleanup; }
            if (error is SqliteException { SqliteErrorCode: 9 } && cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException("会话来源捕获已取消。", error, cancellationToken);
            if (error is SqliteException { SqliteErrorCode: 19 })
                throw new InvalidDataException("会话来源记录重复或引用无效，原结果保持不变。", error);
            throw;
        }
    }
}
