using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<FileListSnapshotView> InspectFileListsAsync(string snapshot, CancellationToken token = default)
    {
        var request = ReferenceFileListProtocol.ReadSnapshot(JsonSerializer.SerializeToElement(new FileListSnapshotRequest(snapshot), Protocol.Json));
        var view = ReferenceFileListProtocol.ReadView(await CallAsync<JsonElement>("fileListInspect", request, token).ConfigureAwait(false));
        var bytes = ReferenceFileListSourceContract.Read(new() { BodyFileListSnapshot = snapshot })!;
        if (view.Sha256 != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)))
            throw new InvalidDataException("FILELIST保存来源身份不一致。");
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String ||
                (view.ExactPaths ? format.GetString() is not ("filesearch.reference-filelists/v2" or "filesearch.reference-filelists/v4" or "filesearch.reference-filelists/v6") :
                    format.GetString() is not ("filesearch.reference-filelists/v1" or "filesearch.reference-filelists/v5" or "filesearch.reference-filelists/v7")))
                throw new InvalidDataException("FILELIST保存来源的路径解释不一致。");
        }
        catch (JsonException error) { throw new InvalidDataException("FILELIST保存来源无法确认。", error); }
        return view;
    }
    public async Task<RuleSet> ReviseFileListsAsync(FileListRevisionRequest request, CancellationToken token = default)
    {
        if (request.AdditionalSnapshot is not null && JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json).Length > Protocol.MaxFrameBytes - 4096)
            request = await ReduceFileListRevisionAsync(request, token).ConfigureAwait(false);
        var frozen = ReferenceFileListProtocol.ReadRevision(JsonSerializer.SerializeToElement(request, Protocol.Json));
        var rule = await CallAsync<RuleSet>("fileListRevise", frozen, token).ConfigureAwait(false);
        ValidatePrepared(rule); return rule;
    }

    private async Task<FileListRevisionRequest> ReduceFileListRevisionAsync(FileListRevisionRequest request, CancellationToken token)
    {
        if (!request.ChangeOuterOptions && request.OuterOptions is not null)
            throw new ArgumentException("组合条件设置不完整，请重新核对。");
        var original = await InspectFileListsAsync(request.Snapshot, token).ConfigureAwait(false);
        if (!string.Equals(original.Sha256, request.ExpectedSha256, StringComparison.Ordinal))
            throw new ArgumentException("词表保存内容已变化，请重新打开编辑。");
        var additional = await InspectFileListsAsync(request.AdditionalSnapshot!, token).ConfigureAwait(false);
        if (original.ExactPaths != additional.ExactPaths) throw new ArgumentException("词表路径解释不一致，请重新预览。");
        var paths = await DiscoverFileListsAsync(new(request.Expression, request.Wildcards)
        { LegacyPaths = !original.ExactPaths, OuterOptions = request.ChangeOuterOptions ? request.OuterOptions : original.OuterOptions }, token).ConfigureAwait(false);
        var comparer = original.ExactPaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        string Key(string path) => original.ExactPaths ? WordListContract.SourcePathKey(path) : path;
        var originals = original.Sources.Select(source => source.Reference.Path).ToArray();
        var oldKeys = originals.Select(Key).ToHashSet(comparer);
        if (additional.Sources.Any(source => oldKeys.Contains(Key(source.Reference.Path))))
            throw new ArgumentException("新增词表与已保存来源重复，请重新选择。");
        var used = paths.Select(Key).ToHashSet(comparer);
        if (additional.Sources.Any(source => !used.Contains(Key(source.Reference.Path))))
            throw new ArgumentException("新增词表未被使用，请重新核对。");
        var retained = originals.Where(path => used.Contains(Key(path))).ToArray();
        if (retained.Length == originals.Length)
            throw new ArgumentException("词表内容合计过大，请分为多个规则集；原规则未改变。");
        if (retained.Length == 0)
        {
            request = request with { Snapshot = request.AdditionalSnapshot!, ExpectedSha256 = additional.Sha256,
                AdditionalSnapshot = null, ChangeOuterOptions = true,
                OuterOptions = request.ChangeOuterOptions ? request.OuterOptions : original.OuterOptions };
        }
        else
        {
            if (retained.Any(path => path.Contains('"'))) throw new ArgumentException("词表位置包含无法使用的字符，请重新选择。");
            var expression = string.Join(" OR ", retained.Select(path => "FILELIST \"" + path + "\""));
            var reduced = await ReviseFileListsAsync(new(request.Snapshot, original.Sha256, expression, original.Wildcards), token).ConfigureAwait(false);
            var snapshot = reduced.BodyFileListSnapshot ?? throw new InvalidDataException("缩减后的词表来源缺失。");
            var reducedView = await InspectFileListsAsync(snapshot, token).ConfigureAwait(false);
            var expected = original.Sources.Where(source => used.Contains(Key(source.Reference.Path))).ToArray();
            if (reducedView.ExactPaths != original.ExactPaths || reducedView.Expression != expression ||
                reducedView.Wildcards != original.Wildcards || reducedView.OuterOptions != original.OuterOptions ||
                !reducedView.Sources.SequenceEqual(expected))
                throw new InvalidDataException("保留的词表内容或设置无法确认，原规则未改变。");
            request = request with { Snapshot = snapshot, ExpectedSha256 = reducedView.Sha256 };
        }
        if (JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json).Length > Protocol.MaxFrameBytes - 4096)
            throw new ArgumentException("词表内容合计过大，请分为多个规则集；原规则未改变。");
        return request;
    }
    public async Task<string[]> DiscoverFileListsAsync(FileListDiscoveryRequest request, CancellationToken token = default)
    {
        var frozen = ReferenceFileListProtocol.ReadDiscovery(JsonSerializer.SerializeToElement(request, Protocol.Json));
        var paths = await CallAsync<string[]>("fileListDiscover", frozen, token).ConfigureAwait(false);
        if (paths is not { Length: > 0 and <= 16 }) throw new InvalidDataException("FILELIST 来源发现结果无效。");
        var copied = paths.Select(path => WordListContract.CopyReference(new() { Path = path }).Path).ToArray();
        if (copied.Select(WordListContract.SourcePathKey).Distinct(StringComparer.Ordinal).Count() != copied.Length)
            throw new InvalidDataException("FILELIST 来源重复。");
        return copied;
    }

    public async Task<RuleSet> PrepareFileListsAsync(FileListPrepareRequest request, CancellationToken token = default)
    {
        var frozen = ReferenceFileListProtocol.ReadPreparation(JsonSerializer.SerializeToElement(request, Protocol.Json));
        var rule = await CallAsync<RuleSet>("fileListPrepare", frozen, token).ConfigureAwait(false);
        ValidatePrepared(rule); return rule;
    }
    private static void ValidatePrepared(RuleSet rule)
    {
        if (rule is null || rule.NameOnly || rule.Condition is null || ReferenceFileListSourceContract.Read(rule) is null)
            throw new InvalidDataException("FILELIST 准备结果缺少完整来源。");
        RuleSaveContract.ValidateSize([rule]);
        ScanPathTextContract.ValidateRequest(new ScanRequest { SelectedRules = [rule] });
    }
}
