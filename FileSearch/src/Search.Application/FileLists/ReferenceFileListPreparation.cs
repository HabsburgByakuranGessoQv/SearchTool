using Search.Contracts;

namespace Search.Application;

public sealed record ReferenceFileListSelection(WordListReference Reference,
    bool Wildcards = false, bool RequireAll = false, bool NormalizeQuotes = false)
{
    public int? LegacyLineLength { get; init; }
    public int? LegacyDefaultNearGap { get; init; }
    public int? LegacyLikeProfile { get; init; }
}

/// <summary>Separates read-free discovery from an explicit, complete selection of sources to read.</summary>
public static class ReferenceFileListPreparation
{
    public static string[] Discover(string expression, bool wildcards, bool exactPaths = true, FileListOuterOptions? outerOptions = null)
    {
        outerOptions?.Validate(wildcards);
        var paths = new Dictionary<string, string>(exactPaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        // The temporary atoms are never returned or matched. Using the same parser also
        // rejects unsupported outer syntax before any source is opened.
        _ = ReferenceBooleanExpression.Convert(expression, wildcards, regexOperands: false,
            legacyLineLength: outerOptions?.LegacyLineLength, legacyDefaultNearGap: outerOptions?.LegacyDefaultNearGap,
            legacyLikeProfile: outerOptions?.LegacyLikeProfile, fileListResolver: path =>
            {
                var key = exactPaths ? WordListContract.SourcePathKey(path) : path;
                if (!paths.ContainsKey(key))
                {
                    paths.Add(key, path);
                    if (paths.Count > ReferenceFileListExpansion.MaximumSources)
                        throw new ArgumentException("FILELIST 来源过多，请分批核对。");
                }
                return new RuleCondition { Words = ["FILELIST准备占位"] };
            });
        if (paths.Count == 0) throw new ArgumentException("表达式没有显式 FILELIST 来源。");
        return paths.Values.ToArray();
    }

    public static async Task<ReferenceFileListExpansionResult> PrepareAsync(IWordListReader reader,
        string expression, bool wildcards, IReadOnlyList<ReferenceFileListSelection> selections,
        CancellationToken cancellationToken = default, FileListOuterOptions? outerOptions = null, bool legacyPaths = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(selections);
        cancellationToken.ThrowIfCancellationRequested();
        if (selections.Count is < 1 or > ReferenceFileListExpansion.MaximumSources)
            throw new ArgumentException("请选择完整的 FILELIST 来源。");
        var paths = Discover(expression, wildcards, !legacyPaths, outerOptions);
        string Key(string path) => legacyPaths ? path : WordListContract.SourcePathKey(path);
        var frozen = new Dictionary<string, ReferenceFileListSelection>(legacyPaths ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var selection in selections)
        {
            if (selection is null) throw new ArgumentException("FILELIST 来源选项无效。");
            if (!LegacyWordPatternContract.IsValidLineLength(selection.LegacyLineLength) ||
                selection.LegacyLineLength is not null && !selection.Wildcards ||
                !NearConditionContract.IsValidLegacyDefault(selection.LegacyDefaultNearGap, false) || selection.LegacyLikeProfile is < 0 or > 2)
                throw new ArgumentException("词表旧版匹配设置无效。");
            var copy = selection with { Reference = WordListContract.CopyReference(selection.Reference) };
            if (!frozen.TryAdd(Key(copy.Reference.Path), copy)) throw new ArgumentException("FILELIST 来源重复。");
        }
        if (frozen.Count != paths.Length || paths.Any(path => !frozen.ContainsKey(Key(path))))
            throw new ArgumentException("FILELIST 来源选择与表达式不一致，尚未读取任何文件。");

        var inputs = new List<ReferenceFileListInput>(paths.Length);
        var identities = new Dictionary<WordListFileIdentity, string>();
        long bytes = 0;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selection = frozen[Key(path)];
            var capture = new IdentityReader(reader);
            var converted = await ReferenceWordListConverter.PreviewAsync(capture, selection.Reference,
                selection.Wildcards, selection.RequireAll, cancellationToken, selection.NormalizeQuotes,
                includeOriginalBytes: true, legacyLineLength: selection.LegacyLineLength,
                legacyDefaultNearGap: selection.LegacyDefaultNearGap, legacyLikeProfile: selection.LegacyLikeProfile).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (converted.Condition is null || converted.Issues.Length != 0)
                throw new ArgumentException("FILELIST 词表不能完整转换：" + path + "；" +
                    string.Join("；", converted.Issues.Take(8).Select(issue => $"第{issue.Line}行：{issue.Reason}")));
            if (selection.Reference.PreviewSha256 is { } expected &&
                !expected.Equals(converted.Source.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("FILELIST 来源与已核对的摘要不一致，请重新预览：" + path);
            if (capture.Identity is { } identity)
            {
                if (identities.TryGetValue(identity, out var hash) && !hash.Equals(converted.Source.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("同一词表在读取期间发生变化，请重新核对来源。");
                identities[identity] = converted.Source.Sha256;
            }
            if ((bytes += converted.Source.Bytes) > WordListContract.MaximumBytes)
                throw new ArgumentException("FILELIST 原文总量超过限制，请分批核对。");
            inputs.Add(new(selection.Reference, converted, selection.Wildcards,
                selection.RequireAll, selection.NormalizeQuotes) { LegacyLineLength = selection.LegacyLineLength,
                    LegacyDefaultNearGap = selection.LegacyDefaultNearGap, LegacyLikeProfile = selection.LegacyLikeProfile });
        }
        cancellationToken.ThrowIfCancellationRequested();
        var result = ReferenceFileListExpansion.Expand(expression, wildcards, inputs, exactPaths: !legacyPaths, outerOptions: outerOptions,
            cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private sealed class IdentityReader(IWordListReader inner) : IWordListReader
    {
        internal WordListFileIdentity? Identity { get; private set; }
        public Task<LoadedWordList> ReadAsync(WordListReference reference, WordListKind kind, CancellationToken token) =>
            inner.ReadAsync(reference, kind, token);
        public async Task<LoadedWordList> ReadOriginalAsync(WordListReference reference, CancellationToken token)
        {
            var loaded = await inner.ReadOriginalAsync(reference, token).ConfigureAwait(false);
            Identity = loaded?.FileIdentity;
            return loaded!;
        }
    }
}
