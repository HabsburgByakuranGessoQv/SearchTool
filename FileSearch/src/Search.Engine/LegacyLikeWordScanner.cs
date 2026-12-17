using System.Globalization;

namespace Search.Engine;

/// <summary>Maintains one legacy LIKE word across reader blocks and reports UTF-16 source spans.</summary>
internal sealed class LegacyLikeWordScanner : ILegacyLikeScanner
{
    private readonly string pattern;
    private string? foldedPattern;
    private readonly int edits;
    private readonly bool matchCase;
    private readonly Action<long, int> emit;
    private readonly char[] candidate;
    private readonly int maximumCandidateLength;
    private readonly bool sharedOnly;
    private readonly int[] previousPrevious, previous, current;
    private int count;
    private long tokenStart, readOffset;
    private bool oversized, completed, pendingHighSurrogate, invalidToken;

    internal LegacyLikeWordScanner(string pattern, int profile, bool matchCase, Action<long, int> emit, bool sharedOnly = false)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(emit);
        var edits = LegacyLikeDistance.MaximumEdits(pattern.Length, profile);
        this.pattern = pattern;
        this.edits = edits;
        this.matchCase = matchCase;
        this.emit = emit;
        this.sharedOnly = sharedOnly;
        maximumCandidateLength = pattern.Length + edits;
        candidate = sharedOnly ? [] : new char[maximumCandidateLength];
        previousPrevious = new int[pattern.Length + 1];
        previous = new int[pattern.Length + 1];
        current = new int[pattern.Length + 1];
    }

    public bool InvalidUtf16 { get; private set; }
    internal long ReadOffset => readOffset;
    internal int MaximumCandidateLength => maximumCandidateLength;
    internal int MinimumCandidateLength => Math.Max(1, pattern.Length - edits);
    internal bool NeedsFoldedCandidate => !matchCase;
    public long Watermark => completed ? long.MaxValue : oversized || count == 0 ? readOffset : tokenStart;

    public void Append(ReadOnlySpan<char> text, long offset, CancellationToken cancellationToken)
    {
        if (sharedOnly || completed || offset != readOffset) throw new InvalidOperationException("旧版相似文字读取顺序无效。");
        for (var index = 0; index < text.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var value = text[index];
            AppendCharacter(value, checked(offset + index), IsSeparator(value), cancellationToken);
        }
        readOffset = checked(offset + text.Length);
    }

    internal static void AppendMany(LegacyLikeWordScanner[] scanners, ReadOnlySpan<char> text, long offset, CancellationToken cancellationToken)
    {
        foreach (var scanner in scanners)
            if (scanner.sharedOnly || scanner.completed || scanner.readOffset != offset) throw new InvalidOperationException("旧版相似文字读取顺序无效。");
        for (var index = 0; index < text.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var value = text[index];
            var position = checked(offset + index);
            var separator = IsSeparator(value);
            foreach (var scanner in scanners) scanner.AppendCharacter(value, position, separator, cancellationToken);
        }
        var end = checked(offset + text.Length);
        foreach (var scanner in scanners) scanner.readOffset = end;
    }

    private void AppendCharacter(char value, long position, bool separator, CancellationToken cancellationToken)
    {
        if (separator) { FinishToken(cancellationToken); return; }
        if (count == 0 && !oversized) tokenStart = position;
        if (pendingHighSurrogate && !char.IsLowSurrogate(value)) invalidToken = true;
        if (char.IsLowSurrogate(value) && !pendingHighSurrogate) invalidToken = true;
        pendingHighSurrogate = char.IsHighSurrogate(value);
        if (count < candidate.Length) candidate[count++] = value;
        else oversized = true;
    }

    public void Complete(bool complete, CancellationToken cancellationToken)
    {
        if (sharedOnly) throw new InvalidOperationException("旧版相似文字读取顺序无效。");
        if (completed) return;
        if (complete) FinishToken(cancellationToken);
        else if (pendingHighSurrogate || invalidToken) InvalidUtf16 = true;
        completed = true;
    }

    private void FinishToken(CancellationToken cancellationToken)
    {
        if (pendingHighSurrogate || invalidToken) InvalidUtf16 = true;
        else if (!oversized && count > 0 && LegacyLikeDistance.WithinLimit(pattern, candidate.AsSpan(0, count), edits,
            matchCase, cancellationToken, previousPrevious, previous, current))
            emit(tokenStart, count);
        count = 0;
        oversized = pendingHighSurrogate = invalidToken = false;
    }

    internal void MatchSharedToken(ReadOnlySpan<char> token, ReadOnlySpan<char> foldedToken, long start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (token.Length < MinimumCandidateLength || token.Length > maximumCandidateLength) return;
        if (!matchCase && foldedToken.Length != token.Length)
            throw new InvalidOperationException("旧版相似文字比较状态无效。");
        if (!matchCase)
            foldedPattern ??= string.Create(pattern.Length, pattern, static (buffer, text) =>
            {
                for (var index = 0; index < buffer.Length; index++) buffer[index] = ReferenceCase.FoldCodeUnit(text[index]);
            });
        if (LegacyLikeDistance.WithinLimit(matchCase ? pattern.AsSpan() : foldedPattern.AsSpan(), matchCase ? token : foldedToken,
            edits, true, cancellationToken, previousPrevious, previous, current)) emit(start, token.Length);
    }

    internal static bool IsSeparator(char value)
    {
        if (char.IsSurrogate(value)) return false;
        return char.IsWhiteSpace(value) || char.IsControl(value) || char.GetUnicodeCategory(value) is
            UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation or
            UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or
            UnicodeCategory.OtherPunctuation;
    }
}
