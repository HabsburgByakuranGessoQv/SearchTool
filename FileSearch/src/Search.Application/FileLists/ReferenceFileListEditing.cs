using System.Security.Cryptography;
using Search.Contracts;

namespace Search.Application;

/// <summary>Edits outer logic using saved evidence only; no reader is accepted or invoked.</summary>
public static class ReferenceFileListEditing
{
    public static FileListSnapshotView Inspect(string snapshot, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReferenceFileListSourceContract.Read(new() { BodyFileListSnapshot = snapshot })
            ?? throw new ArgumentException("缺少FILELIST来源。");
        var saved = ReferenceFileListSnapshot.Decode(bytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        cancellationToken.ThrowIfCancellationRequested();
        return new(hash, saved.Expression, saved.Wildcards,
            saved.Expansion.Sources.Select(source => new FileListSourceSelection(source.Reference with
                { PreviewSha256 = source.Conversion.Source.Sha256 }, source.Wildcards, source.RequireAll, source.NormalizeQuotes)
                { LegacyLineLength = source.LegacyLineLength, LegacyDefaultNearGap = source.LegacyDefaultNearGap,
                    LegacyLikeProfile = source.LegacyLikeProfile }).ToArray())
            { ExactPaths = saved.Expansion.ExactPaths, OuterOptions = saved.Expansion.OuterOptions };
    }

    public static RuleSet Revise(FileListRevisionRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReferenceFileListSourceContract.Read(new() { BodyFileListSnapshot = request.Snapshot })
            ?? throw new ArgumentException("缺少FILELIST来源。");
        if (request.ExpectedSha256 != Convert.ToHexString(SHA256.HashData(bytes)))
            throw new ArgumentException("FILELIST保存来源已变化，请重新打开编辑。");
        var saved = ReferenceFileListSnapshot.Decode(bytes, cancellationToken);
        var exact = saved.Expansion.ExactPaths;
        if (!request.ChangeOuterOptions && request.OuterOptions is not null)
            throw new ArgumentException("组合条件设置不完整，请重新核对。");
        var outerOptions = request.ChangeOuterOptions ? request.OuterOptions : saved.Expansion.OuterOptions;
        outerOptions?.Validate(request.Wildcards);
        string Key(string path) => exact ? WordListContract.SourcePathKey(path) : path;
        var paths = ReferenceFileListPreparation.Discover(request.Expression, request.Wildcards, exact, outerOptions);
        var byPath = saved.Expansion.Sources.ToDictionary(source => Key(source.Reference.Path),
            exact ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var addedKeys = new List<string>();
        if (request.AdditionalSnapshot is { } additional)
        {
            var additionalBytes = ReferenceFileListSourceContract.Read(new() { BodyFileListSnapshot = additional })
                ?? throw new ArgumentException("新增词表内容不可用，请重新预览。");
            var added = ReferenceFileListSnapshot.Decode(additionalBytes, cancellationToken);
            if (added.Expansion.ExactPaths != exact) throw new ArgumentException("词表路径解释不一致，请重新预览。");
            foreach (var source in added.Expansion.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = Key(source.Reference.Path);
                if (!byPath.TryAdd(key, source))
                    throw new ArgumentException("新增词表与已保存来源重复，请重新选择。");
                addedKeys.Add(key);
            }
        }
        var used = paths.Select(Key).ToHashSet(exact ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        if (addedKeys.Any(key => !used.Contains(key))) throw new ArgumentException("新增词表未被使用，请重新核对。");
        if (paths.Any(path => !byPath.ContainsKey(Key(path))))
            throw new ArgumentException("编辑引用了尚未保存的来源；不会自动读取，请通过新建导入明确准备来源。");
        var selected = paths.Select(path => byPath[Key(path)]).ToArray();
        if (request.Sources is not null)
        {
            var validated = ReferenceFileListProtocol.ReadPreparation(System.Text.Json.JsonSerializer.SerializeToElement(
                new FileListPrepareRequest(request.Expression, request.Wildcards, request.Sources), Protocol.Json));
            var options = new Dictionary<string, FileListSourceSelection>(exact ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            foreach (var option in validated.Sources)
                if (!options.TryAdd(Key(option.Reference.Path), option)) throw new ArgumentException("词表来源重复，请重新核对。");
            if (options.Count != selected.Length || selected.Any(source => !options.ContainsKey(Key(source.Reference.Path))))
                throw new ArgumentException("词表来源与保存内容不一致，请重新核对。");
            selected = selected.Select(source => Reinterpret(source, options[Key(source.Reference.Path)], cancellationToken)).ToArray();
        }
        var expanded = ReferenceFileListExpansion.Expand(request.Expression, request.Wildcards, selected, exact, outerOptions, cancellationToken);
        return ReferenceFileListRules.Bind(new RuleSet { Name = "FILELIST 条件" }, request.Expression, request.Wildcards, expanded, cancellationToken);
    }

    private static ReferenceFileListInput Reinterpret(ReferenceFileListInput source, FileListSourceSelection option, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (option.Reference.Encoding != source.Reference.Encoding ||
            !string.Equals(option.Reference.PreviewSha256, source.Conversion.Source.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("保存的词表内容或编码不一致，请重新打开编辑。");
        // Decode already validated this source and its interpretation; reuse it when only the combination changed.
        if (source.Wildcards == option.Wildcards && source.RequireAll == option.RequireAll &&
            source.NormalizeQuotes == option.NormalizeQuotes && source.LegacyLineLength == option.LegacyLineLength &&
            source.LegacyDefaultNearGap == option.LegacyDefaultNearGap && source.LegacyLikeProfile == option.LegacyLikeProfile)
            return source;
        var original = source.Conversion.OriginalBytes ?? throw new ArgumentException("缺少保存的词表内容。");
        var decoded = WordListText.Read(original, source.Reference.Encoding, WordListKind.Content, cancellationToken);
        var converted = ReferenceWordListConverter.ConvertEntries(decoded.Entries, option.Wildcards, option.RequireAll,
            option.NormalizeQuotes, cancellationToken, legacyLineLength: option.LegacyLineLength,
            legacyDefaultNearGap: option.LegacyDefaultNearGap, legacyLikeProfile: option.LegacyLikeProfile);
        if (converted.Condition is null || converted.Issues.Length != 0)
            throw new ArgumentException("词表不能按新设置完整转换：" + source.Reference.Path + "；" +
                string.Join("；", converted.Issues.Take(8).Select(issue => $"第{issue.Line}行：{issue.Reason}")));
        return source with { Wildcards = option.Wildcards, RequireAll = option.RequireAll, NormalizeQuotes = option.NormalizeQuotes,
            LegacyLineLength = option.LegacyLineLength, LegacyDefaultNearGap = option.LegacyDefaultNearGap,
            LegacyLikeProfile = option.LegacyLikeProfile,
            Conversion = source.Conversion with { Condition = converted.Condition, Issues = converted.Issues } };
    }
}
