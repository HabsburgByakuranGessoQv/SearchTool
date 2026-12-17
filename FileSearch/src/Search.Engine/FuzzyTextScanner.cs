using System.Buffers;
using System.Text;

namespace Search.Engine;

public sealed record FuzzyTextPattern(string Text, int MaxEdits)
{
    internal int? LegacyLikeProfile { get; init; }
}

internal sealed class CompiledFuzzyText
{
    internal readonly int WordId, Length, MaxEdits;
    internal readonly bool WholeWords;
    internal readonly string? LegacyLikeText;
    internal readonly int? LegacyLikeProfile;
    internal readonly bool MatchCase;
    private readonly Dictionary<string, UInt128> masks;

    internal static (string[] Scalars, int Count) Validate(FuzzyTextPattern value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrWhiteSpace(value.Text) || value.Text.Contains('\0'))
            throw new ArgumentException("请填写有效的近似文字。");
        if (value.LegacyLikeProfile is { } profile)
        {
            _ = LegacyLikeDistance.MaximumEdits(value.Text.Length, profile);
            if (value.Text.Any(character => character is '\r' or '\n' or '\0')) throw new ArgumentException("旧版相似文字不能跨行。");
        }
        var scalars = value.LegacyLikeProfile is null ? new List<string>() : null;
        var count = 0;
        for (var offset = 0; offset < value.Text.Length;)
        {
            if (Rune.DecodeFromUtf16(value.Text.AsSpan(offset), out _, out var width) != OperationStatus.Done)
                throw new ArgumentException("近似文字包含无效字符，请重新填写。");
            scalars?.Add(value.Text.Substring(offset, width)); offset += width; count++;
            if (value.LegacyLikeProfile is null && count > 128) throw new ArgumentException("近似文字最多128个字符。");
        }
        if (value.LegacyLikeProfile is null && (value.MaxEdits < 0 || value.MaxEdits > 3 || value.MaxEdits >= count))
            throw new ArgumentException("近似文字的相近程度无效。");
        return (scalars?.ToArray() ?? [], count);
    }

    internal CompiledFuzzyText(int wordId, string[] scalars, FuzzyTextPattern pattern, bool matchCase, bool wholeWords)
    {
        var legacyLikeProfile = pattern.LegacyLikeProfile;
        WordId = wordId; WholeWords = wholeWords; MatchCase = matchCase; LegacyLikeProfile = legacyLikeProfile;
        LegacyLikeText = legacyLikeProfile is null ? null : pattern.Text;
        Length = LegacyLikeText?.Length ?? scalars.Length;
        MaxEdits = legacyLikeProfile is { } profile ? LegacyLikeDistance.MaximumEdits(Length, profile) : pattern.MaxEdits;
        masks = new(matchCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        if (legacyLikeProfile is not null) return;
        for (var i = 0; i < scalars.Length; i++)
            masks[scalars[i]] = masks.GetValueOrDefault(scalars[i]) | ((UInt128)1 << i);
    }

    internal UInt128 EqualMask(int scalar)
    {
        Span<char> text = stackalloc char[2];
        var length = new Rune(scalar).EncodeToUtf16(text);
        return masks.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(text[..length], out var value) ? value : 0;
    }
}

internal readonly record struct FuzzyTextHit(int WordId, long Offset, int Length);

/// <summary>One source's bounded scalar history; each leaf independently consumes its chosen spans.</summary>
internal sealed class FuzzyTextScanner
{
    private readonly record struct Scalar(long Offset, int Width, int Value)
    {
        internal bool IsWord => Value < 0 || UnicodeWordCharacters.IsWord(new Rune(Value));
    }
    private readonly record struct Candidate(long Start, long End, int Distance, int EqualPairs);
    private readonly Scalar[] history;
    private readonly State[] states;
    private readonly ILegacyLikeScanner[] legacyStates;
    private readonly LegacyLikeWordScanner[] legacyWords;
    private readonly ILegacyLikeScanner[] legacyPhrases;
    private readonly Func<long, int, bool>? allowed;
    private readonly Func<int, long, int, bool>? scoped;
    private readonly Action<FuzzyTextHit> emit;
    private long scalarEnd, readOffset;
    private char high;
    private long highOffset;
    private bool completed;
    private bool invalidUtf16;
    internal bool InvalidUtf16 => invalidUtf16 || legacyStates.Any(state => state.InvalidUtf16);
    internal long ReadOffset => readOffset;
    internal bool Active => states.Length != 0 || legacyStates.Length != 0;

    internal FuzzyTextScanner(CompiledFuzzyText[] patterns, Func<long, int, bool>? allowed, Action<FuzzyTextHit> emit,
        Func<int, long, int, bool>? scoped = null)
    {
        this.allowed = allowed; this.emit = emit; this.scoped = scoped;
        var ordinary = patterns.Where(pattern => pattern.LegacyLikeProfile is null).ToArray();
        var capacity = ordinary.Length == 0 ? 1 : ordinary.Max(p => p.Length + 3 * p.MaxEdits + 5);
        history = new Scalar[capacity];
        states = ordinary.Select(pattern => new State(this, pattern)).ToArray();
        var legacyPatterns = patterns.Where(pattern => pattern.LegacyLikeProfile is not null).ToArray();
        // Phrase scanners keep their own state, while two or more individual
        // words can still share tokenization even when phrases are present.
        var shareWords = legacyPatterns.Count(pattern =>
            pattern.LegacyLikeText is { } text && !text.Any(char.IsWhiteSpace)) > 1;
        legacyStates = legacyPatterns.Select(pattern =>
        {
            bool Report(long offset, int length)
            {
                if (allowed?.Invoke(offset, length) == false || scoped?.Invoke(pattern.WordId, offset, length) == false) return false;
                emit(new(pattern.WordId, offset, length));
                return true;
            }
            var text = pattern.LegacyLikeText ?? throw new InvalidOperationException("旧版相似规则缺少文字。");
            return text.Any(char.IsWhiteSpace)
                ? (ILegacyLikeScanner)new LegacyLikePhraseScanner(text, pattern.LegacyLikeProfile!.Value, pattern.MatchCase, Report)
                : new LegacyLikeWordScanner(text, pattern.LegacyLikeProfile!.Value, pattern.MatchCase,
                    (offset, length) => { _ = Report(offset, length); }, sharedOnly: shareWords);
        }).ToArray();
        legacyWords = legacyStates.OfType<LegacyLikeWordScanner>().ToArray();
        legacyPhrases = legacyStates.Where(state => state is not LegacyLikeWordScanner).ToArray();
        if (shareWords)
        {
            var group = new LegacyLikeWordGroupScanner(legacyWords);
            legacyStates = [.. legacyPhrases, group];
            legacyWords = [];
            legacyPhrases = legacyStates;
        }
    }

    internal long Watermark
    {
        get
        {
            if (completed || !Active) return long.MaxValue;
            var offset = readOffset;
            if (states.Length > 0)
            {
                var start = states.Min(state => state.EarliestFutureStart);
                offset = start < scalarEnd ? At(start).Offset : readOffset;
                if (high != '\0') offset = Math.Min(offset, highOffset);
            }
            foreach (var state in legacyStates) offset = Math.Min(offset, state.Watermark);
            return offset;
        }
    }

    internal void Append(ReadOnlySpan<char> text, long offset, CancellationToken token)
    {
        if (completed || offset != readOffset) throw new InvalidOperationException("近似文字读取顺序无效。");
        if (!Active) { readOffset = checked(offset + text.Length); return; }
        foreach (var state in legacyPhrases) state.Append(text, offset, token);
        if (legacyWords.Length == 1) legacyWords[0].Append(text, offset, token);
        else if (legacyWords.Length > 1) LegacyLikeWordScanner.AppendMany(legacyWords, text, offset, token);
        if (states.Length == 0) { readOffset = checked(offset + text.Length); return; }
        for (var i = 0; i < text.Length; i++)
        {
            if ((i & 127) == 0) token.ThrowIfCancellationRequested();
            var ch = text[i]; var position = checked(offset + i);
            if (high != '\0')
            {
                var lead = high; high = '\0';
                if (char.IsLowSurrogate(ch)) { Add(new(highOffset, 2, new Rune(lead, ch).Value), token); continue; }
                Add(new(highOffset, 1, -1), token);
            }
            if (char.IsHighSurrogate(ch)) { high = ch; highOffset = position; }
            else Add(new(position, 1, char.IsLowSurrogate(ch) ? -1 : ch), token);
        }
        readOffset = checked(offset + text.Length);
    }

    internal void Complete(bool complete, CancellationToken token)
    {
        if (completed) return;
        foreach (var state in legacyStates) state.Complete(complete, token);
        if (high != '\0') { high = '\0'; Add(new(highOffset, 1, -1), token); }
        foreach (var state in states) state.Advance(scalarEnd, final: true, complete && !InvalidUtf16, token);
        completed = true;
    }

    private Scalar At(long index)
    {
        if (index < 0 || index >= scalarEnd || index < scalarEnd - history.Length)
            throw new InvalidOperationException("近似文字窗口已超出范围。");
        return history[(int)(index % history.Length)];
    }

    private void Add(Scalar scalar, CancellationToken token)
    {
        history[(int)(scalarEnd % history.Length)] = scalar;
        var index = scalarEnd++;
        if (scalar.Value < 0)
        {
            invalidUtf16 = true;
            foreach (var state in states)
            {
                state.Advance(index, final: true, complete: false, token);
                state.Reset(index + 1);
            }
        }
        else foreach (var state in states) { token.ThrowIfCancellationRequested(); state.Advance(scalarEnd, final: false, complete: false, token); }
    }

    private bool Qualified(CompiledFuzzyText pattern, long start, long end, long knownEnd, bool complete, CancellationToken token)
    {
        if (pattern.WholeWords && ((start != 0 && At(start - 1).IsWord) ||
            (end == knownEnd ? !complete : At(end).IsWord))) return false;
        var first = At(start); var last = At(end - 1);
        var length = checked((int)(last.Offset + last.Width - first.Offset));
        var result = allowed?.Invoke(first.Offset, length) != false && scoped?.Invoke(pattern.WordId, first.Offset, length) != false;
        token.ThrowIfCancellationRequested();
        return result;
    }

    private void Publish(CompiledFuzzyText pattern, Candidate candidate)
    {
        var first = At(candidate.Start); var last = At(candidate.End - 1);
        emit(new(pattern.WordId, first.Offset, checked((int)(last.Offset + last.Width - first.Offset))));
    }

    private sealed class State(FuzzyTextScanner owner, CompiledFuzzyText pattern)
    {
        private UInt128 positive = UInt128.MaxValue, negative;
        private int score = pattern.Length;
        private long origin, cursor, firstEnd = -1;
        private bool endpointPending;
        private readonly int[] previous = new int[pattern.Length + 1], current = new int[pattern.Length + 1];
        private readonly int[] previousPairs = new int[pattern.Length + 1], currentPairs = new int[pattern.Length + 1];
        internal long EarliestFutureStart => Math.Max(origin, (firstEnd < 0 ? cursor : firstEnd) - pattern.Length - pattern.MaxEdits);

        internal void Reset(long start)
        {
            origin = cursor = start; firstEnd = -1; endpointPending = false;
            positive = UInt128.MaxValue; negative = 0; score = pattern.Length;
        }

        internal void Advance(long knownEnd, bool final, bool complete, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (endpointPending && (cursor < knownEnd || final))
                {
                    endpointPending = false;
                    if (firstEnd < 0 && score <= pattern.MaxEdits &&
                        (!pattern.WholeWords && owner.allowed is null && owner.scoped is null || Best(cursor, cursor, knownEnd, complete, token) is not null)) firstEnd = cursor;
                }
                if (firstEnd >= 0 && (cursor < knownEnd || final || !pattern.WholeWords) &&
                    (cursor >= firstEnd + 2 * pattern.MaxEdits || final && cursor == knownEnd))
                {
                    var end = Math.Min(cursor, firstEnd + 2 * pattern.MaxEdits);
                    var best = Best(firstEnd, end, knownEnd, complete, token) ??
                        throw new InvalidOperationException("近似文字候选状态不一致。");
                    owner.Publish(pattern, best);
                    // A winner can precede the lookahead end; replay this leaf's short unread tail.
                    Reset(best.End);
                    continue;
                }
                if (cursor == knownEnd) return;
                var equal = pattern.EqualMask(owner.At(cursor).Value);
                var vertical = equal | negative;
                var diagonal = unchecked(((equal & positive) + positive) ^ positive) | equal;
                var plus = negative | ~(diagonal | positive);
                var minus = positive & diagonal;
                var top = (UInt128)1 << (pattern.Length - 1);
                if ((plus & top) != 0) score++;
                else if ((minus & top) != 0) score--;
                // Row zero is always zero: this is free-prefix substring search, not whole-string distance.
                plus <<= 1; minus <<= 1;
                positive = minus | ~(vertical | plus); negative = vertical & plus;
                cursor++; endpointPending = true;
            }
        }

        private Candidate? Best(long first, long last, long knownEnd, bool complete, CancellationToken token)
        {
            var minimum = Math.Max(origin, first - pattern.Length - pattern.MaxEdits);
            var maximum = last - (pattern.Length - pattern.MaxEdits);
            Candidate? best = null;
            // Distance zero is unbeatable; first qualified exact span is also the earliest equal-pair winner.
            for (var start = minimum; start <= maximum; start++)
            {
                var end = start + pattern.Length;
                if (end < first || end > last || !owner.Qualified(pattern, start, end, knownEnd, complete, token)) continue;
                var exact = true;
                for (var i = 0; i < pattern.Length; i++)
                    if ((pattern.EqualMask(owner.At(start + i).Value) & ((UInt128)1 << i)) == 0) { exact = false; break; }
                if (exact) return new(start, end, 0, pattern.Length);
            }
            var infinite = pattern.MaxEdits + 1;
            for (var start = minimum; start <= maximum; start++)
            {
                token.ThrowIfCancellationRequested();
                Array.Fill(previous, infinite); Array.Clear(previousPairs);
                for (var i = 0; i <= Math.Min(pattern.Length, pattern.MaxEdits); i++) previous[i] = i;
                var previousRow = previous; var row = current; var previousEqual = previousPairs; var equalRow = currentPairs;
                var endLimit = Math.Min(last, start + pattern.Length + pattern.MaxEdits);
                for (var end = start + 1; end <= endLimit; end++)
                {
                    var length = checked((int)(end - start));
                    var lower = Math.Max(1, length - pattern.MaxEdits); var upper = Math.Min(pattern.Length, length + pattern.MaxEdits);
                    row[0] = Math.Min(length, infinite); equalRow[0] = 0;
                    if (lower > 1) row[lower - 1] = infinite;
                    var mask = pattern.EqualMask(owner.At(end - 1).Value);
                    for (var i = lower; i <= upper; i++)
                    {
                        if ((i & 31) == 0) token.ThrowIfCancellationRequested();
                        var matches = (mask & ((UInt128)1 << (i - 1))) != 0;
                        var distance = previousRow[i - 1] + (matches ? 0 : 1);
                        var pairs = previousEqual[i - 1] + (matches ? 1 : 0);
                        Choose(previousRow[i] + 1, previousEqual[i]);
                        Choose(row[i - 1] + 1, equalRow[i - 1]);
                        row[i] = Math.Min(distance, infinite); equalRow[i] = pairs;
                        void Choose(int candidate, int matched)
                        { if (candidate < distance || candidate == distance && matched > pairs) { distance = candidate; pairs = matched; } }
                    }
                    if (upper < pattern.Length) row[upper + 1] = infinite;
                    (previousRow, row) = (row, previousRow); (previousEqual, equalRow) = (equalRow, previousEqual);
                    if (end < first || length < pattern.Length - pattern.MaxEdits || previousRow[pattern.Length] > pattern.MaxEdits ||
                        !owner.Qualified(pattern, start, end, knownEnd, complete, token)) continue;
                    var candidate = new Candidate(start, end, previousRow[pattern.Length], previousEqual[pattern.Length]);
                    if (best is null || Better(candidate, best.Value)) best = candidate;
                }
            }
            return best;
        }

        private bool Better(Candidate a, Candidate b) => a.Distance != b.Distance ? a.Distance < b.Distance :
            a.EqualPairs != b.EqualPairs ? a.EqualPairs > b.EqualPairs : a.Start != b.Start ? a.Start < b.Start :
            Math.Abs(a.End - a.Start - pattern.Length) != Math.Abs(b.End - b.Start - pattern.Length)
                ? Math.Abs(a.End - a.Start - pattern.Length) < Math.Abs(b.End - b.Start - pattern.Length) : a.End < b.End;
    }
}
