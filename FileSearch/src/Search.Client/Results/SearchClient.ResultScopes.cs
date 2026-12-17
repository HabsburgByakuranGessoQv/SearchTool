using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<ResultScopeProgress> BeginResultScopeAsync(BeginResultScopeCommand command, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        StartControlContract.ValidateKey(command.CommandId);
        var copy = command with { Definition = ResultScopeContract.CopyDefinition(command.Definition) };
        ResultScopeContract.ValidateFingerprint(copy.Fingerprint);
        var progress = ValidateProgress(await CallAsync<ResultScopeProgress>("beginResultScope", copy, token).ConfigureAwait(false), copy.CommandId);
        RequireSameScope(progress.Scope, ResultScopeContract.Reference(copy.CommandId, copy.Definition, copy.Fingerprint));
        return progress;
    }

    public async Task<ResultScopeProgress> AppendResultScopeAsync(AppendResultScopeCommand command, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        StartControlContract.ValidateKey(command.CommandId);
        if (command.StartOrdinal < 0 || command.StartOrdinal % ResultScopeContract.BatchSize != 0 ||
            command.Members is null || command.Members.Length is < 1 or > ResultScopeContract.BatchSize)
            throw new ArgumentException("结果范围未完整准备，请重新选择。");
        var copy = command with { Members = command.Members.ToArray() };
        foreach (var member in copy.Members) ResultScopeContract.ValidateMember(member, long.MaxValue);
        if (JsonSerializer.SerializeToUtf8Bytes(copy, Protocol.Json).Length > ResultScopeContract.MaximumAppendBytes)
            throw new ArgumentException("本次选择过大，请重新选择。");
        return ValidateProgress(await CallAsync<ResultScopeProgress>("appendResultScope", copy, token).ConfigureAwait(false), copy.CommandId);
    }

    public async Task<ResultScopeReference> SealResultScopeAsync(SealResultScopeCommand command, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        StartControlContract.ValidateKey(command.CommandId);
        var scope = await CallAsync<ResultScopeReference>("sealResultScope", command, token).ConfigureAwait(false);
        try
        {
            scope = ResultScopeContract.CopyReference(scope);
            if (scope.Id != command.CommandId) throw new ArgumentException("结果范围不一致。");
            return scope;
        }
        catch (ArgumentException error) { throw new InvalidDataException("返回的结果范围无法确认，请重试。", error); }
    }

    public async Task<JobInfo> StartWithinResultsAsync(ScanRequest request, ResultScopeDefinition definition,
        IReadOnlyList<ResultMemberReference>? members, string commandId, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ScanPathTextContract.ValidateRequest(request);
        // Reject unsupported intent before creating or appending durable scope rows.
        LinkedScanSelectionContract.RequireAvailable(request);
        FilterReaderSelectionContract.RequireAvailable(request);
        ConverterReaderSelectionContract.RequireAvailable(request);
        StartControlContract.ValidateKey(commandId);
        token.ThrowIfCancellationRequested();
        // Freeze caller-owned arrays before the first RPC; later form and selection edits belong to the next scan.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json);
        if (bytes.Length > 256 * 1024) throw new ArgumentException("查找条件过多，请拆成较小的规则集。");
        var frozen = JsonSerializer.Deserialize<ScanRequest>(bytes, Protocol.Json) ?? throw new ArgumentException("查找条件无效。");
        var source = ResultScopeContract.CopyDefinition(definition);
        var selected = members?.ToArray();
        if (frozen.Roots is null || frozen.Roots.Length != 0 || frozen.ResultScope is null)
            throw new ArgumentException("请重新选择查找范围。");
        var fingerprint = await Task.Run(() => ResultScopeContract.Fingerprint(source, selected, token), token).ConfigureAwait(false);
        var expected = ResultScopeContract.Reference(commandId, source, fingerprint);
        RequireSameScope(frozen.ResultScope with { Id = commandId }, expected);
        var progress = await BeginResultScopeAsync(new(commandId, source, fingerprint), token).ConfigureAwait(false);
        if (!progress.Sealed && source.Kind == ResultScopeKind.Selected)
        {
            for (var start = 0; start < selected!.Length;)
            {
                token.ThrowIfCancellationRequested();
                var batch = new ResultMemberReference[Math.Min(ResultScopeContract.BatchSize, selected.Length - start)];
                Array.Copy(selected, start, batch, 0, batch.Length);
                progress = await AppendResultScopeAsync(new(commandId, start, batch), token).ConfigureAwait(false);
                RequireSameScope(progress.Scope, expected);
                if (progress.StoredCount < start + batch.Length) throw new InvalidDataException("结果范围尚未完整保存。");
                start += batch.Length;
            }
        }
        var sealedScope = await SealResultScopeAsync(new(commandId), token).ConfigureAwait(false);
        RequireSameScope(sealedScope, expected);
        token.ThrowIfCancellationRequested();
        var job = await StartAsync(frozen with { ResultScope = sealedScope }, commandId, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(job.Id) || job.CommandId != commandId || job.Request?.Roots is not { Length: 0 } ||
            job.Request.ResultScope != sealedScope)
            throw new InvalidDataException("返回的扫描与本次结果范围不一致，请确认状态。");
        return job;
    }

    private static ResultScopeProgress ValidateProgress(ResultScopeProgress value, string commandId)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(value);
            var scope = ResultScopeContract.CopyReference(value.Scope);
            if (scope.Id != commandId || value.StoredCount < 0 || value.StoredCount > scope.Count ||
                value.Sealed && value.StoredCount != scope.Count) throw new ArgumentException("结果范围状态不一致。");
            return value with { Scope = scope };
        }
        catch (ArgumentException error) { throw new InvalidDataException("返回的结果范围无法确认，请重试。", error); }
    }

    private static void RequireSameScope(ResultScopeReference actual, ResultScopeReference expected)
    {
        if (ResultScopeContract.CopyReference(actual) != expected)
            throw new InvalidDataException("返回的结果范围与本次选择不一致。");
    }
}
