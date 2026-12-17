using System.Text.Json;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

internal static class ReferenceFileListRpc
{
    // Use the very same typed serialization as WPF's pending-save journal.
    // This operation does not read source files or mutate the rule store.
    internal static string RuleHash(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            !payload.TryGetProperty("condition", out var condition) || condition.ValueKind != JsonValueKind.Object ||
            payload.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != payload.EnumerateObject().Count())
            throw new ArgumentException("词表组合缺少唯一的保存身份或条件。");
        var rule = payload.Deserialize<RuleSet>(Protocol.Json);
        if (rule is null || string.IsNullOrWhiteSpace(rule.Id) || rule.Id.Length > 256 ||
            rule.Condition is null || ReferenceFileListSourceContract.Read(rule) is null)
            throw new ArgumentException("词表组合保存身份无效。");
        RuleSaveContract.ValidateSize([rule]);
        return RuleSaveContract.Hash([rule]);
    }

    internal static async Task<object> RunAsync(IWordListReader reader, RpcRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Command == "fileListInspect")
            return ReferenceFileListEditing.Inspect(ReferenceFileListProtocol.ReadSnapshot(request.Payload).Snapshot, token);
        if (request.Command == "fileListRevise")
            return Fits(ReferenceFileListEditing.Revise(ReferenceFileListProtocol.ReadRevision(request.Payload), token));
        if (request.Command == "fileListDiscover")
        {
            var discovery = ReferenceFileListProtocol.ReadDiscovery(request.Payload);
            return ReferenceFileListPreparation.Discover(discovery.Expression, discovery.Wildcards, !discovery.LegacyPaths, discovery.OuterOptions);
        }
        var prepare = ReferenceFileListProtocol.ReadPreparation(request.Payload);
        var selections = prepare.Sources.Select(source => new ReferenceFileListSelection(source.Reference,
            source.Wildcards, source.RequireAll, source.NormalizeQuotes) { LegacyLineLength = source.LegacyLineLength,
                LegacyDefaultNearGap = source.LegacyDefaultNearGap, LegacyLikeProfile = source.LegacyLikeProfile }).ToArray();
        var expansion = await ReferenceFileListPreparation.PrepareAsync(reader, prepare.Expression, prepare.Wildcards, selections, token, prepare.OuterOptions, prepare.LegacyPaths);
        var rule = ReferenceFileListRules.Bind(new RuleSet { Name = "FILELIST 条件" }, prepare.Expression, prepare.Wildcards, expansion, token);
        return Fits(rule);

        RuleSet Fits(RuleSet prepared)
        {
            RuleSaveContract.ValidateSize([prepared]);
            var response = new RpcResponse(request.RequestId, true, JsonSerializer.SerializeToElement(prepared, Protocol.Json));
            if (JsonSerializer.SerializeToUtf8Bytes(response, Protocol.Json).Length > Protocol.MaxFrameBytes)
                throw new ArgumentException("FILELIST 完整来源过大，请分批准备。");
            token.ThrowIfCancellationRequested();
            return prepared;
        }
    }
}
