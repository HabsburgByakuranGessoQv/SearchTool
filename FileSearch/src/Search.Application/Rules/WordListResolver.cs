using Search.Contracts;

namespace Search.Application;

/// <summary>Resolves references once per submission; stored requests contain the actual terms.</summary>
public static class WordListResolver
{
    public static async Task<WordListPreview> PreviewAsync(IWordListReader reader, WordListPreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(request.Kind)) throw new ArgumentException("词表用途无效。");
        var reference = WordListContract.CopyReference(request.Reference);
        var loaded = Validate(await reader.ReadAsync(reference, request.Kind, cancellationToken).ConfigureAwait(false), reference, request.Kind);
        if (request.Kind == WordListKind.Name) _ = NameListExpressions.Resolve(loaded, reference);
        cancellationToken.ThrowIfCancellationRequested();
        return new(loaded.Source, loaded.Entries.Take(10).ToArray())
        {
            HasNameBooleanWords = request.Kind == WordListKind.Name && loaded.Entries.Any(entry => WordListContract.ContainsBooleanWords(entry.Text))
        };
    }

    internal static bool HasReferences(ScanRequest request) =>
        request.Content is not null && Has(request.Content) || request.SelectedRules.Any(rule => Has(rule.Condition) ||
            rule.NameCondition is not null && HasName(rule.NameCondition)) ||
        request.NameCondition is not null && HasName(request.NameCondition);

    private static bool Has(RuleCondition condition) => condition.WordList is not null || condition.Children.Any(Has);
    private static bool HasName(NameCondition condition) => condition.WordList is not null || condition.Children.Any(HasName);

    internal static async Task<ScanRequest> ResolveAsync(ScanRequest request, IWordListReader reader,
        Dictionary<string, string> sourceHashes, Dictionary<WordListFileIdentity, string> identities, CancellationToken token)
    {
        var cache = new Dictionary<(string Path, WordListEncoding Encoding, WordListKind Kind), LoadedWordList>();
        var slots = 0;
        var characters = 0;
        var content = request.Content is null ? null : await ResolveContent(request.Content).ConfigureAwait(false);
        var rules = new RuleSet[request.SelectedRules.Length];
        for (var index = 0; index < rules.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var rule = request.SelectedRules[index];
            rules[index] = rule with
            {
                Condition = await ResolveContent(rule.Condition).ConfigureAwait(false),
                NameCondition = rule.NameCondition is null ? null : await ResolveName(rule.NameCondition).ConfigureAwait(false)
            };
        }
        var name = request.NameCondition is null ? null : await ResolveName(request.NameCondition).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return request with { Content = content, SelectedRules = rules, NameCondition = name };

        async Task<LoadedWordList> Read(WordListReference reference, WordListKind kind)
        {
            token.ThrowIfCancellationRequested();
            reference = WordListContract.CopyReference(reference);
            var key = (reference.Path, reference.Encoding, kind);
            if (!cache.TryGetValue(key, out var loaded))
            {
                loaded = Validate(await reader.ReadAsync(reference, kind, token).ConfigureAwait(false), reference, kind);
                SourceSnapshotConsistency.Observe(sourceHashes, reference.Path, loaded.Source.Sha256);
                SourceSnapshotConsistency.ObserveIdentity(identities, loaded.FileIdentity, loaded.Source.Sha256);
                cache.Add(key, loaded);
            }
            var source = loaded.Source with
            {
                ChangedSincePreview = reference.PreviewSha256 is not null &&
                    !string.Equals(reference.PreviewSha256, loaded.Source.Sha256, StringComparison.OrdinalIgnoreCase)
            };
            return loaded with { Source = source };
        }

        async Task<RuleCondition> ResolveContent(RuleCondition condition)
        {
            token.ThrowIfCancellationRequested();
            if (condition.WordList is { } reference)
            {
                var loaded = await Read(reference, WordListKind.Content).ConfigureAwait(false);
                Count(loaded.Entries.Select(entry => entry.Text));
                return condition with
                {
                    Type = ConditionType.Words, Words = loaded.Entries.Select(entry => entry.Text).ToArray(),
                    Children = [], WordListSource = loaded.Source
                };
            }
            if (condition.Type is ConditionType.Words or ConditionType.LegacyWordPattern or ConditionType.Near) Count(condition.Words);
            if (condition.Type == ConditionType.FuzzyText)
            {
                var fuzzy = FuzzyTextContract.Copy(condition.FuzzyText ?? throw new ArgumentException("请填写近似文字。"));
                Count([fuzzy.Text]);
                return condition with { FuzzyText = fuzzy, Words = [], Children = [] };
            }
            var children = new RuleCondition[condition.Children.Length];
            for (var index = 0; index < children.Length; index++)
                children[index] = await ResolveContent(condition.Children[index]).ConfigureAwait(false);
            return condition with { Words = condition.Words.ToArray(), Children = children };
        }

        async Task<NameCondition> ResolveName(NameCondition condition)
        {
            token.ThrowIfCancellationRequested();
            if (condition.WordList is { } reference)
                return NameListExpressions.Resolve(await Read(reference, WordListKind.Name).ConfigureAwait(false), reference);
            var children = new NameCondition[condition.Children.Length];
            for (var index = 0; index < children.Length; index++)
                children[index] = await ResolveName(condition.Children[index]).ConfigureAwait(false);
            return condition with { Parts = condition.Parts.ToArray(), Children = children };
        }

        void Count(IEnumerable<string> words)
        {
            foreach (var word in words)
                if (++slots > 4096 || (characters += word.Length) > 1048576)
                    throw new ArgumentException("查找条件过多，请拆成较小的规则集。");
        }
    }

    internal static async Task<LoadedWordList> ReadReferenceAsync(IWordListReader reader, WordListReference reference,
        bool includeOriginalBytes, CancellationToken token)
    {
        // Boolean expressions use the content limits even when they describe file names.
        var read = await (includeOriginalBytes ? reader.ReadOriginalAsync(reference, token)
            : reader.ReadAsync(reference, WordListKind.Content, token)).ConfigureAwait(false);
        var validated = Validate(read, reference, WordListKind.Content);
        if (!includeOriginalBytes) return validated;
        if (read.OriginalBytes is not { } bytes || bytes.Length != validated.Source.Bytes)
            throw new InvalidOperationException("原词表内容无法确认，请重新检查。");
        var snapshot = bytes.ToArray();
        token.ThrowIfCancellationRequested();
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(snapshot))
                .Equals(validated.Source.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("原词表内容无法确认，请重新检查。");
        var decoded = WordListText.Read(snapshot, reference.Encoding, WordListKind.Content, token);
        if (!string.Equals(decoded.Encoding, validated.Source.Encoding, StringComparison.Ordinal) ||
            !decoded.Entries.SequenceEqual(validated.Entries))
            throw new InvalidDataException("原词表内容与读取结果不一致，请重新检查。");
        token.ThrowIfCancellationRequested();
        return validated with { OriginalBytes = snapshot };
    }

    internal static LoadedWordList Validate(LoadedWordList loaded, WordListReference reference, WordListKind kind)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var source = WordListContract.CopySnapshot(loaded.Source, reference);
        var maximum = kind == WordListKind.Name ? 64 : 4096;
        var maximumLength = kind == WordListKind.Name ? 1024 : 4096;
        var maximumCharacters = kind == WordListKind.Name ? 8192 : 1048576;
        if (loaded.Entries is null || loaded.Entries.Length is < 1 || loaded.Entries.Length > maximum ||
            source.Entries != loaded.Entries.Length) throw new ArgumentException("词表内容数量无效。");
        var line = 0;
        var characters = 0;
        var entries = new WordListEntry[loaded.Entries.Length];
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = loaded.Entries[index];
            if (entry is null || entry.Line <= line || string.IsNullOrEmpty(entry.Text) || entry.Text.Length > maximumLength ||
                entry.Text.IndexOfAny(['\r', '\n']) >= 0 || !PreviewLayoutContract.WellFormed(entry.Text) ||
                (characters += entry.Text.Length) > maximumCharacters) throw new ArgumentException("词表内容无效，请检查每行的内容和长度。");
            line = entry.Line;
            entries[index] = entry with { };
        }
        return new(entries, source) { FileIdentity = loaded.FileIdentity };
    }
}
