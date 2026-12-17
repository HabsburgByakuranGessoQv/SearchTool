using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Application;
using Search.Client;
using Search.Client.RulePackages;
using Search.Contracts;

namespace Search.CoreHost;

internal sealed class RulePackageOperationException(string message, Exception? inner = null) : IOException(message, inner);

internal sealed class RulePackageRpc(string directory, Func<RuleSnapshot> snapshot, Func<RuleSaveCommand, RuleSaveResponse> save)
{
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly RulePackageJournal journal = new(directory);
    private readonly DesktopRuleOrganizationFile organization = new(directory);
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record Backup(string Id, RuleSnapshot Snapshot, Dictionary<string, RuleOrganizationInfo> Organization);
    private sealed record FinishBackup([property: JsonRequired] string Id, [property: JsonRequired] string? Path);
    // Serialized by writes. Only the currently open picker can consume the snapshot.
    private Backup? pendingBackup;
    private sealed record FilePath([property: JsonRequired] string Path);
    private sealed record Inspect([property: JsonRequired] string Path, [property: JsonRequired] string Sha256, [property: JsonRequired] int Index);
    private sealed record Import([property: JsonRequired] string Path, [property: JsonRequired] string Sha256,
        [property: JsonRequired] string Token, [property: JsonRequired] int[] Indices);
    private sealed record Rollback([property: JsonRequired] string Token, [property: JsonRequired] string BatchSha256);
    private sealed record Observation([property: JsonRequired] string OperationId);

    internal static bool IsCommand(string command) => command is "rulePackageState" or "rulePackagePreview" or "rulePackageInspect" or
        "rulePackageBeginBackup" or "rulePackageFinishBackup" or "rulePackageExport" or "rulePackagePlan" or "rulePackageImport" or "rulePackageRollbackPlan" or "rulePackageRollback" or "rulePackageObserve" or "rulePackageEndObservation";

    internal async Task<object> RunAsync(RpcRequest request, CancellationToken token)
    {
        await writes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return request.Command switch
            {
                "rulePackageState" => State(request.Payload),
                "rulePackagePreview" => await PreviewAsync(Read<FilePath>(request.Payload), request.RequestId, token).ConfigureAwait(false),
                "rulePackageInspect" => await InspectAsync(Read<Inspect>(request.Payload), token).ConfigureAwait(false),
                "rulePackageBeginBackup" => BeginBackup(request.Payload),
                "rulePackageFinishBackup" => await FinishBackupAsync(Read<FinishBackup>(request.Payload), token).ConfigureAwait(false),
                "rulePackageExport" => await ExportAsync(Read<FilePath>(request.Payload).Path, CaptureBackup(), token).ConfigureAwait(false),
                "rulePackagePlan" => await ImportAsync(Read<Import>(request.Payload), token, previewOnly: true).ConfigureAwait(false),
                "rulePackageImport" => await ImportAsync(Read<Import>(request.Payload), token, previewOnly: false).ConfigureAwait(false),
                "rulePackageRollbackPlan" => RollbackLatest(Read<Rollback>(request.Payload), token, previewOnly: true),
                "rulePackageRollback" => RollbackLatest(Read<Rollback>(request.Payload), token),
                "rulePackageObserve" or "rulePackageEndObservation" => Observe(Read<Observation>(request.Payload), request.Command == "rulePackageEndObservation"),
                _ => throw new ArgumentException("规则包操作无效。")
            };
        }
        finally { writes.Release(); }
    }

    private object State(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || payload.EnumerateObject().Any()) throw new ArgumentException("规则包读取请求无效。");
        var state = journal.Load();
        return new
        {
            token = snapshot().Token,
            lastCount = state.LastConfirmed.Length,
            lastBatchSha256 = state.LastConfirmed.Length == 0 ? null : BatchHash(state.LastConfirmed),
            pending = state.Pending is { } pending ? new { pending.OperationId, pending.Action, count = pending.Rules.Length,
                protectsOrganization = pending.Action == RulePackageAction.Rollback || pending.Rules.Any(rule => rule.OrganizationHash is not null) } : null
        };
    }

    private async Task<object> PreviewAsync(FilePath input, string requestId, CancellationToken token)
    {
        var (contents, sha256) = await ReadPackageAsync(input.Path, null, token).ConfigureAwait(false);
        var current = snapshot();
        var available = RuleSaveContract.MaximumRules - current.Rules.Length;
        var organizationCapacity = contents.Organization is null ? (int?)null :
            RuleOrganizationContract.MaximumRules - organization.Load().Count;
        var rows = contents.Rules.Select((rule, index) =>
        {
            var saved = contents.Organization?[rule.Id];
            return new { index, rule.Name, enabled = saved?.Enabled ?? true, group = saved?.Group, tags = saved?.Tags };
        }).ToArray();
        var preview = new { sha256, current.Token, available, organizationCapacity, backup = contents.Organization is not null, rows };
        var frame = new RpcResponse(requestId, true, JsonSerializer.SerializeToElement(preview, Protocol.Json));
        if (JsonSerializer.SerializeToUtf8Bytes(frame, Protocol.Json).Length > Protocol.MaxFrameBytes)
            throw new InvalidDataException("规则包预览超过容量，请分批备份。");
        return preview;
    }

    private async Task<object> InspectAsync(Inspect input, CancellationToken token)
    {
        RuleSaveContract.ValidateHash(input.Sha256);
        var (contents, sha256) = await ReadPackageAsync(input.Path, input.Sha256, token).ConfigureAwait(false);
        if (input.Index < 0 || input.Index >= contents.Rules.Length) throw new ArgumentException("规则包内序号无效。");
        var rule = contents.Rules[input.Index];
        return new { input.Index, sha256, rule, organization = contents.Organization?.GetValueOrDefault(rule.Id) };
    }

    private object BeginBackup(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || payload.EnumerateObject().Any()) throw new ArgumentException("规则备份请求无效。");
        pendingBackup = null;
        var backup = CaptureBackup();
        pendingBackup = backup;
        return new { backup.Id, backup.Snapshot.Token, count = backup.Snapshot.Rules.Length };
    }

    private async Task<object> FinishBackupAsync(FinishBackup input, CancellationToken token)
    {
        if (pendingBackup is not { } backup || input.Id != backup.Id)
            throw new RulePackageOperationException("备份选择已失效，请重新选择。");
        pendingBackup = null;
        if (input.Path is null) return new { cancelled = true };
        return await ExportAsync(input.Path, backup, token).ConfigureAwait(false);
    }

    private Backup CaptureBackup()
    {
        var current = snapshot();
        if (current.Rules.Length == 0) throw new RulePackageOperationException("没有已保存的规则集可导出。");
        var saved = organization.Load();
        if (snapshot().Token != current.Token) throw new RulePackageOperationException("规则在备份期间发生变化，请重试。");
        var records = current.Rules.ToDictionary(rule => rule.Id, rule =>
        {
            var value = saved.GetValueOrDefault(rule.Id) ?? RuleOrganization.Default;
            return new RuleOrganizationInfo(value.Group, value.Tags, value.Enabled);
        }, StringComparer.Ordinal);
        return new(Guid.NewGuid().ToString("N"), current, records);
    }

    private async Task<object> ExportAsync(string path, Backup backup, CancellationToken token)
    {
        var current = backup.Snapshot;
        token.ThrowIfCancellationRequested();
        await RulePackageStorage.WriteBackupAsync(path, current.Rules, backup.Organization, directory, AppContext.BaseDirectory).ConfigureAwait(false);
        return new { count = current.Rules.Length, current.Token };
    }

    private async Task<object> ImportAsync(Import input, CancellationToken token, bool previewOnly)
    {
        RuleSaveContract.ValidateHash(input.Sha256);
        RequireIdle();
        var (contents, _) = await ReadPackageAsync(input.Path, input.Sha256, token).ConfigureAwait(false);
        var current = CheckToken(input.Token);
        if (input.Indices is not { Length: > 0 and <= RuleSaveContract.MaximumRules } ||
            input.Indices.Distinct().Count() != input.Indices.Length || input.Indices.Any(i => i < 0 || i >= contents.Rules.Length) ||
            input.Indices.Length > RuleSaveContract.MaximumRules - current.Rules.Length)
            throw new ArgumentException("所选规则无效或超过可保存数量。");
        var selected = input.Indices.Order().Select(i => contents.Rules[i]).ToArray();
        var reserved = organization.Load().Keys;
        Dictionary<string, RuleOrganization>? additions = null;
        RuleSet[] copies;
        if (contents.Organization is { } sourceOrganization)
        {
            var prepared = RulePackageBackupImport.Prepare(new(contents.Rules, sourceOrganization), selected, current.Rules, reserved);
            (copies, additions) = prepared;
        }
        else
        {
            var used = current.Rules.Concat(contents.Rules).Select(rule => rule.Id).Concat(reserved).ToHashSet(StringComparer.Ordinal);
            copies = RulePackageNames.NameNewImports(selected.Select(rule =>
            {
                string id;
                do { id = Guid.NewGuid().ToString("N"); } while (!used.Add(id));
                return rule with { Id = id };
            }).ToArray(), current.Rules);
        }
        var command = PrepareSave(current.Token, [.. current.Rules, .. copies]);
        token.ThrowIfCancellationRequested();
        // No identity is reserved until confirmation. Import repeats every validation.
        if (previewOnly)
            return new { input.Sha256, current.Token, count = copies.Length, backup = additions is not null,
                names = copies.Take(12).Select(rule => rule.Name).ToArray() };
        var pending = additions is null ? journal.BeginImport(copies) : journal.BeginImport(copies, additions);
        try
        {
            if (additions is not null) organization.AddImported(additions, pending);
            using var guard = organization.GuardUnchangedImports(pending.Rules, forImport: true);
            var result = Publish(command, pending, retainPreparedOrganization: additions is not null);
            return new { result.Token, ids = pending.Rules.Select(rule => rule.Id).ToArray() };
        }
        catch (Exception error) when (error is not RulePackageOperationException and not OutOfMemoryException)
        { throw PendingResult(error); }
    }

    private object RollbackLatest(Rollback input, CancellationToken token, bool previewOnly = false)
    {
        RuleSaveContract.ValidateHash(input.BatchSha256);
        var state = RequireIdle();
        if (state.LastConfirmed.Length == 0 || BatchHash(state.LastConfirmed) != input.BatchSha256)
            throw new RulePackageOperationException("最近确认的导入批次已变化，请重新读取。");
        var current = CheckToken(input.Token);
        RuleSet[] remaining;
        try { remaining = RulePackageRollback.Prepare(current.Rules, state.LastConfirmed); }
        catch (IOException error) { throw new RulePackageOperationException(error.Message, error); }
        var command = PrepareSave(current.Token, remaining);
        using var guard = organization.GuardUnchangedImports(state.LastConfirmed);
        token.ThrowIfCancellationRequested();
        if (previewOnly)
            return new { count = state.LastConfirmed.Length, names = state.LastConfirmed.Take(12).Select(rule => rule.Name).ToArray() };
        var pending = journal.BeginRollback(state.LastConfirmed);
        var result = Publish(command, pending, retainPreparedOrganization: false);
        return new { result.Token, ids = pending.Rules.Select(rule => rule.Id).ToArray() };
    }

    private object Observe(Observation input, bool end)
    {
        var pending = journal.Load().Pending;
        if (pending is null || pending.OperationId != input.OperationId) throw new RulePackageOperationException("待确认登记已变化，请重新读取。");
        if (end)
        {
            journal.EndObservation(pending);
            return new { outcome = "ended" };
        }
        var current = snapshot();
        if (pending.Action == RulePackageAction.Import)
        {
            var (matching, missing, changed) = RulePackageJournal.InspectImport(current.Rules, pending.Rules);
            if (matching != pending.Rules.Length) return new { outcome = "pending", matching, missing, changed };
            using var guard = organization.GuardUnchangedImports(pending.Rules, forImport: true);
            journal.Resolve(pending, applied: true);
        }
        else
        {
            if (!RulePackageRollback.ConfirmAbsent(current.Rules, pending.Rules)) return new { outcome = "pending" };
            journal.Resolve(pending, applied: true);
        }
        return new { outcome = "confirmed", current.Token };
    }

    private RuleSaveResponse Publish(RuleSaveCommand command, PendingRulePackage pending, bool retainPreparedOrganization)
    {
        RuleSaveResponse response;
        try
        {
            using var guard = journal.GuardPending(pending);
            response = save(command);
        }
        catch (RuleTextPreservationException) when (!retainPreparedOrganization)
        {
            journal.Resolve(pending, applied: false);
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { throw PendingResult(error); }
        if (!response.Saved)
        {
            if (!retainPreparedOrganization) journal.Resolve(pending, applied: false);
            throw new RulePackageOperationException(retainPreparedOrganization
                ? "规则目录已变化，规则未写入；整理设置可能已准备，请只读核对登记。"
                : "规则目录已变化，本次未写入，请重新读取。");
        }
        try
        {
            if (RuleSaveContract.Hash(response.Rules) != RuleSaveContract.Hash(command.Rules)) throw new IOException("规则内容回读与提交不一致。");
            journal.Resolve(pending, applied: true);
            return response;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { throw PendingResult(error); }
    }

    private RulePackageJournalState RequireIdle()
    {
        var state = journal.Load();
        if (state.Pending is not null) throw new RulePackageOperationException("有未确认的规则包操作，请先只读核对。");
        return state;
    }

    private RuleSnapshot CheckToken(string expected)
    {
        RuleSaveContract.ValidateHash(expected);
        var current = snapshot();
        if (current.Token != expected) throw new RulePackageOperationException("规则目录已变化，请重新读取后再操作。");
        return current;
    }

    private static async Task<(RulePackageStorage.Contents Contents, string Sha256)> ReadPackageAsync(string path, string? expected, CancellationToken token)
    {
        var value = await RulePackageStorage.ReadStampedAsync(path, token).ConfigureAwait(false);
        if (expected is not null && value.Sha256 != expected) throw new InvalidDataException("规则包文件已变化，请重新预览。");
        return value;
    }

    private static RuleSaveCommand PrepareSave(string token, RuleSet[] rules)
    {
        SearchClient.ValidateRuleNamesForSave(rules);
        RuleSaveContract.ValidateSize(rules);
        foreach (var rule in rules) RuleTemplates.ValidateRule(RuleTemplates.CopyRule(rule, template: true));
        return new(token, rules) { SupportsTextSources = true, SupportsLegacyRowCounting = true, SupportsLegacyPerLine = true, SupportsFileListSources = true };
    }

    private static T Read<T>(JsonElement value) => value.Deserialize<T>(Json) ?? throw new ArgumentException("规则包请求格式无效。");
    private static string BatchHash(ImportedRuleIdentity[] rules) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rules, Protocol.Json)));
    private static RulePackageOperationException PendingResult(Exception error) => new("规则包结果未确认，请只读核对登记。", error);
}
