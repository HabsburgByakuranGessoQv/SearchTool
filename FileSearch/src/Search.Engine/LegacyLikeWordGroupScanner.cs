namespace Search.Engine;

// All members consume the same text; each still uses its own comparison and callback.
internal sealed class LegacyLikeWordGroupScanner : ILegacyLikeScanner
{
    private readonly LegacyLikeWordScanner[] scanners;
    private readonly char[] candidate;
    private readonly char[]? foldedCandidate;
    private readonly int minimumFoldedLength, maximumFoldedLength;
    private int count;
    private long tokenStart, readOffset;
    private bool oversized, completed, pendingHighSurrogate, invalidToken;

    internal LegacyLikeWordGroupScanner(LegacyLikeWordScanner[] scanners)
    {
        ArgumentNullException.ThrowIfNull(scanners);
        if (scanners.Length < 2 || scanners.Any(scanner => scanner is null || scanner.ReadOffset != 0 || scanner.Watermark == long.MaxValue) ||
            scanners.Distinct(ReferenceEqualityComparer.Instance).Count() != scanners.Length)
            throw new ArgumentException("相似文字组无效。", nameof(scanners));
        this.scanners = scanners.ToArray();
        candidate = new char[scanners.Max(scanner => scanner.MaximumCandidateLength)];
        minimumFoldedLength = int.MaxValue;
        foreach (var scanner in scanners)
        {
            if (!scanner.NeedsFoldedCandidate) continue;
            minimumFoldedLength = Math.Min(minimumFoldedLength, scanner.MinimumCandidateLength);
            maximumFoldedLength = Math.Max(maximumFoldedLength, scanner.MaximumCandidateLength);
        }
        foldedCandidate = maximumFoldedLength == 0 ? null : new char[maximumFoldedLength];
    }

    public bool InvalidUtf16 { get; private set; }
    public long Watermark => completed ? long.MaxValue : oversized || count == 0 ? readOffset : tokenStart;

    public void Append(ReadOnlySpan<char> text, long offset, CancellationToken cancellationToken)
    {
        if (completed || offset != readOffset) throw new InvalidOperationException("旧版相似文字读取顺序无效。");
        for (var index = 0; index < text.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var value = text[index];
            if (LegacyLikeWordScanner.IsSeparator(value)) { FinishToken(cancellationToken); continue; }
            if (count == 0 && !oversized) tokenStart = checked(offset + index);
            if (pendingHighSurrogate && !char.IsLowSurrogate(value)) invalidToken = true;
            if (char.IsLowSurrogate(value) && !pendingHighSurrogate) invalidToken = true;
            pendingHighSurrogate = char.IsHighSurrogate(value);
            if (count < candidate.Length) candidate[count++] = value;
            else oversized = true;
        }
        readOffset = checked(offset + text.Length);
    }

    public void Complete(bool complete, CancellationToken cancellationToken)
    {
        if (completed) return;
        if (complete) FinishToken(cancellationToken);
        else if (pendingHighSurrogate || invalidToken) InvalidUtf16 = true;
        completed = true;
    }

    private void FinishToken(CancellationToken cancellationToken)
    {
        if (pendingHighSurrogate || invalidToken) InvalidUtf16 = true;
        else if (!oversized && count > 0)
        {
            var needsFold = foldedCandidate is not null && count >= minimumFoldedLength && count <= maximumFoldedLength;
            if (needsFold)
                for (var index = 0; index < count; index++)
                {
                    if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    foldedCandidate![index] = ReferenceCase.FoldCodeUnit(candidate[index]);
                }
            var folded = needsFold ? foldedCandidate.AsSpan(0, count) : ReadOnlySpan<char>.Empty;
            foreach (var scanner in scanners)
                scanner.MatchSharedToken(candidate.AsSpan(0, count), folded, tokenStart, cancellationToken);
        }
        count = 0;
        oversized = pendingHighSurrogate = invalidToken = false;
    }
}
