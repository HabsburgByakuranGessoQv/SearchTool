using Search.Contracts;

namespace Search.Application;

/// <summary>Resolves local comparison sources once per new submission; recovery uses the stored values.</summary>
public static class FileHashResolver
{
    public static async Task<FileHashCondition> PreviewAsync(IFileHasher hasher, IWordListReader lists,
        FileHashCondition condition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(lists);
        var copied = FileHashContract.Copy(condition, template: true);
        cancellationToken.ThrowIfCancellationRequested();
        return await ResolveCondition(copied, hasher, lists, copied.Algorithms, new(StringComparer.Ordinal),
            new(), new(StringComparer.Ordinal), new(), cancellationToken).ConfigureAwait(false);
    }

    internal static FileHashCondition[] Conditions(ScanRequest request) =>
        (request.Content is null ? Array.Empty<RuleCondition>() : [request.Content])
        .Concat(request.SelectedRules.Where(rule => !rule.NameOnly).Select(rule => rule.Condition))
        .Where(condition => condition.Type == ConditionType.FileHash).Select(condition => condition.FileHash!).ToArray();

    internal static bool HasReferences(ScanRequest request) => Conditions(request).Any(condition => condition.Source != FileHashSourceKind.Values);

    internal static bool ValidateMode(ScanRequest request, bool template)
    {
        var roots = (request.Content is null ? Array.Empty<RuleCondition>() : [request.Content])
            .Concat(request.SelectedRules.Where(rule => !rule.NameOnly).Select(rule => rule.Condition)).ToArray();
        if (!roots.Any(condition => condition.Type == ConditionType.FileHash)) return false;
        if (roots.Any(condition => condition.Type != ConditionType.FileHash))
            throw new ArgumentException("文件校验和正文查找不能同时使用，请为本次查找选择同一种方式。");
        if (!template && roots.Any(condition => condition.FileHash!.Values.Length == 0 ||
            condition.FileHash.Source != FileHashSourceKind.Values && condition.FileHash.Snapshot is null))
            throw new ArgumentException("请先读取样例文件或校验清单，再开始文件校验。");
        return true;
    }

    internal static async Task<ScanRequest> ResolveAsync(ScanRequest request, IFileHasher hasher, IWordListReader? lists,
        Dictionary<string, string> sourceHashes, Dictionary<WordListFileIdentity, string> identities, CancellationToken token)
    {
        var algorithms = Conditions(request).SelectMany(condition => condition.Algorithms).Distinct().ToArray();
        var samples = new Dictionary<string, FileHashRead>(StringComparer.Ordinal);
        var loadedLists = new Dictionary<(string Path, WordListEncoding Encoding), LoadedWordList>();
        var slots = 0; var characters = 0;
        var content = request.Content is null ? null : await ResolveRoot(request.Content).ConfigureAwait(false);
        var rules = new RuleSet[request.SelectedRules.Length];
        for (var i = 0; i < rules.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            rules[i] = request.SelectedRules[i] with { Condition = await ResolveRoot(request.SelectedRules[i].Condition).ConfigureAwait(false) };
        }
        token.ThrowIfCancellationRequested();
        return request with { Content = content, SelectedRules = rules };

        async Task<RuleCondition> ResolveRoot(RuleCondition condition)
        {
            token.ThrowIfCancellationRequested();
            if (condition.Type != ConditionType.FileHash) return condition;
            var resolved = await ResolveCondition(condition.FileHash!, hasher, lists, algorithms, samples, loadedLists, sourceHashes, identities, token).ConfigureAwait(false);
            slots += resolved.Values.Length; characters += resolved.Values.Sum(value => value.Length);
            if (slots > 4096 || characters > 1048576) throw new ArgumentException("文件校验条件超过数量或长度限制。");
            return condition with { FileHash = resolved };
        }
    }

    private static async Task<FileHashCondition> ResolveCondition(FileHashCondition condition, IFileHasher hasher,
        IWordListReader? lists, FileHashAlgorithm[] algorithms, Dictionary<string, FileHashRead> samples,
        Dictionary<(string Path, WordListEncoding Encoding), LoadedWordList> loadedLists, Dictionary<string, string> sourceHashes,
        Dictionary<WordListFileIdentity, string> identities,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (condition.Source == FileHashSourceKind.Values) return FileHashContract.Copy(condition);
        var reference = condition.Reference!;
        string[] values; FileHashSnapshot snapshot;
        if (condition.Source == FileHashSourceKind.SampleFile)
        {
            if (!samples.TryGetValue(reference.Path, out var read))
            {
                read = ValidateRead(await hasher.ReadAsync(reference.Path, algorithms.ToArray(), token).ConfigureAwait(false), algorithms);
                SourceSnapshotConsistency.ObserveIdentity(identities, read.FileIdentity,
                    read.Values.Single(value => value.Algorithm == FileHashAlgorithm.Sha256).Value);
                samples.Add(reference.Path, read);
            }
            values = condition.Algorithms.Select(algorithm => read.Values.Single(value => value.Algorithm == algorithm).Value).ToArray();
            snapshot = new()
            {
                Path = reference.Path, Bytes = read.Bytes, Modified = read.Modified, LoadedAt = DateTimeOffset.UtcNow,
                Sha256 = read.Values.Single(value => value.Algorithm == FileHashAlgorithm.Sha256).Value, Entries = values.Length
            };
        }
        else
        {
            if (lists is null) throw new InvalidOperationException("校验清单读取暂不可用。");
            var key = (reference.Path, reference.Encoding);
            if (!loadedLists.TryGetValue(key, out var loaded))
            {
                loaded = ValidateList(await lists.ReadAsync(reference, WordListKind.Content, token).ConfigureAwait(false), reference);
                SourceSnapshotConsistency.ObserveIdentity(identities, loaded.FileIdentity, loaded.Source.Sha256);
                loadedLists.Add(key, loaded);
            }
            var parsed = new List<string>();
            foreach (var entry in loaded.Entries)
            {
                token.ThrowIfCancellationRequested();
                string[] line;
                try
                {
                    line = FileHashContract.ParseValues(entry.Text);
                    if (line.Any(value => !condition.Algorithms.Any(algorithm => FileHashContract.IsValue(value, algorithm))))
                        throw new ArgumentException();
                }
                catch (ArgumentException) { throw new ArgumentException($"校验清单第{entry.Line}行不是已选算法的完整校验值。"); }
                if (parsed.Count + line.Length > 4096) throw new ArgumentException($"校验清单第{entry.Line}行使校验值数量超过限制。");
                parsed.AddRange(line);
            }
            values = parsed.ToArray();
            snapshot = new()
            {
                Path = reference.Path, Bytes = loaded.Source.Bytes, Modified = loaded.Source.Modified, LoadedAt = loaded.Source.LoadedAt,
                Sha256 = loaded.Source.Sha256, Encoding = loaded.Source.Encoding, Entries = values.Length
            };
        }
        token.ThrowIfCancellationRequested();
        SourceSnapshotConsistency.Observe(sourceHashes, reference.Path, snapshot.Sha256);
        return FileHashContract.Copy(condition with { Values = values, Snapshot = snapshot });
    }

    internal static FileHashRead ValidateRead(FileHashRead read, FileHashAlgorithm[] selected)
    {
        var expected = selected.Append(FileHashAlgorithm.Sha256).Distinct().ToArray();
        if (read is null || read.Bytes < 0 || read.Modified == default || read.Values is null || read.Values.Length != expected.Length)
            throw new InvalidDataException("文件校验返回的数据不完整，文件尚未确认。");
        var values = new FileHashValue[read.Values.Length];
        var seen = new HashSet<FileHashAlgorithm>();
        for (var i = 0; i < values.Length; i++)
        {
            var value = read.Values[i];
            if (value is null || !expected.Contains(value.Algorithm) || !seen.Add(value.Algorithm) || !FileHashContract.IsValue(value.Value, value.Algorithm))
                throw new InvalidDataException("文件校验返回的数据不完整，文件尚未确认。");
            values[i] = value with { Value = value.Value.ToUpperInvariant() };
        }
        return new(values, read.Bytes, read.Modified.ToUniversalTime()) { FileIdentity = read.FileIdentity };
    }

    private static LoadedWordList ValidateList(LoadedWordList loaded, WordListReference reference)
    {
        if (loaded is null || loaded.Entries is null || loaded.Entries.Length is < 1 or > 4096)
            throw new InvalidDataException("校验清单返回的数据不完整。");
        var source = WordListContract.CopySnapshot(loaded.Source, reference);
        if (source.Entries != loaded.Entries.Length) throw new InvalidDataException("校验清单返回的数据不完整。");
        var entries = new WordListEntry[loaded.Entries.Length];
        var previous = 0; var characters = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = loaded.Entries[i];
            if (entry is null || entry.Line <= previous || string.IsNullOrEmpty(entry.Text) || entry.Text.Length > 4096 ||
                entry.Text.IndexOfAny(['\r', '\n']) >= 0 || !PreviewLayoutContract.WellFormed(entry.Text) ||
                (characters += entry.Text.Length) > 1048576) throw new InvalidDataException("校验清单返回的数据不完整。");
            previous = entry.Line; entries[i] = entry with { };
        }
        return new(entries, source) { FileIdentity = loaded.FileIdentity };
    }
}
