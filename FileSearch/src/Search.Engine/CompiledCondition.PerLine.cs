using System.Numerics;

namespace Search.Engine;

public sealed partial class CompiledCondition
{
    private readonly record struct LineHit(long Offset, int Length, int WordId, ulong Roots, string Block, int Start);

    private sealed class PerLineState : IDisposable
    {
        private readonly CompiledCondition owner;
        private readonly ulong[] seen;
        private readonly List<int> touched = [];
        private readonly bool[]? nearSeen;
        private readonly List<int> touchedPairs = [];
        private readonly LineEvidence pending;
        private readonly ConditionEvaluation?[]? explanations;
        private readonly ulong emptyMatches;
        private ulong matches, undecided, matchesAnywhere, explainedMatch;

        internal ulong Roots { get; }
        internal long CurrentLine { get; private set; } = 1;

        internal PerLineState(CompiledCondition owner, ulong roots, bool explain)
        {
            this.owner = owner;
            Roots = roots;
            seen = new ulong[owner.words.Length];
            if (owner.nearPairs.Length != 0) nearSeen = new bool[owner.nearPairs.Length];
            pending = new(owner.openLineScratch);
            if (explain) explanations = new ConditionEvaluation?[owner.roots.Length];
            emptyMatches = Evaluate(roots & ~owner.nestedLineRoots, complete: true, out _);
            undecided = Eligible(1, 1);
        }

        internal void MoveTo(long line, Action<LineHit> emit, CancellationToken token, bool completeClosed)
        {
            if (line <= CurrentLine) return;
            FinishTail(completeClosed, emit, token);
            foreach (var word in touched) seen[word] = 0;
            touched.Clear();
            foreach (var pair in touchedPairs) nearSeen![pair] = false;
            touchedPairs.Clear();
            if (completeClosed && line - CurrentLine > 1)
                MatchEmptyLines(CurrentLine + 1, line - 1, token);
            CurrentLine = line;
            matches = 0;
            undecided = Eligible(line, line);
        }

        internal void Record(int word, ulong roots, Action<LineHit> emit, CancellationToken token)
        {
            var before = seen[word];
            var added = roots & ~before;
            if (added == 0) return;
            if (before == 0) touched.Add(word);
            seen[word] = before | added;
            CheckChanged(added, emit, token);
        }

        internal void RecordPair(int pair, ulong root, Action<LineHit> emit, CancellationToken token)
        {
            if (nearSeen![pair]) return;
            nearSeen[pair] = true;
            touchedPairs.Add(pair);
            CheckChanged(root, emit, token);
        }

        private void CheckChanged(ulong roots, Action<LineHit> emit, CancellationToken token)
        {
            var checking = roots & undecided;
            if (checking == 0) return;
            var proven = Evaluate(checking, complete: false, out var remaining);
            matches |= proven;
            matchesAnywhere |= proven;
            undecided = (undecided & ~checking) | remaining;
            if (undecided == 0) pending.Flush(~Roots | matches, emit, token);
        }

        internal void Route(LineHit hit, Action<LineHit> emit, CancellationToken token)
        {
            if (pending.HasHits || (hit.Roots & undecided) != 0)
                pending.Add(hit, token);
            else Send(hit, ~Roots | matches, emit);
        }

        internal void FinishTail(bool complete, Action<LineHit> emit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var eligible = Eligible(CurrentLine, CurrentLine);
            matches |= touched.Count == 0 && complete
                ? (undecided & emptyMatches) | Evaluate(undecided & owner.nestedLineRoots, complete, out _)
                : Evaluate(undecided, complete, out _);
            matchesAnywhere |= matches;
            ExplainLine(eligible, matches, complete);
            pending.Flush(~Roots | matches, emit, token);
        }

        internal MatchDecision Decision(int index, bool complete) =>
            (matchesAnywhere & (1UL << index)) != 0 ? MatchDecision.Matched : complete ? MatchDecision.NotMatched : MatchDecision.Undetermined;

        internal ConditionEvaluation? Explain(int index) => explanations?[index];

        private ulong Eligible(long first, long last)
        {
            var result = Roots;
            for (var remaining = Roots; remaining != 0; remaining &= remaining - 1)
            {
                var index = BitOperations.TrailingZeroCount(remaining);
                if (owner.bodyLines[index] is { } range && (range.First > last || range.Last is { } end && end < first))
                    result &= ~(1UL << index);
            }
            return result;
        }

        private void MatchEmptyLines(long first, long last, CancellationToken token)
        {
            var nested = Roots & owner.nestedLineRoots;
            var ordinary = Eligible(first, last) & ~nested;
            matchesAnywhere |= ordinary & emptyMatches;
            ExplainLine(ordinary, ordinary & emptyMatches, complete: true, first);
            if (nested == 0) return;

            // All scoped branches have constant applicability between consecutive range boundaries.
            var index = Array.BinarySearch(owner.lineBoundaries, first);
            index = index < 0 ? ~index : index + 1;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var eligible = Eligible(first, first) & nested;
                var matched = Evaluate(eligible, complete: true, out _, first);
                matchesAnywhere |= matched;
                ExplainLine(eligible, matched, complete: true, first);
                if (index >= owner.lineBoundaries.Length || owner.lineBoundaries[index] > last) break;
                first = owner.lineBoundaries[index++];
            }
        }

        private ulong Evaluate(ulong roots, bool complete, out ulong remaining, long? line = null)
        {
            ulong matched = 0;
            remaining = 0;
            for (; roots != 0; roots &= roots - 1)
            {
                var index = BitOperations.TrailingZeroCount(roots);
                var bit = 1UL << index;
                switch (owner.roots[index].Decide(Facts(bit, line ?? CurrentLine), complete))
                {
                    case MatchDecision.Matched: matched |= bit; break;
                    case MatchDecision.Undetermined: remaining |= bit; break;
                }
            }
            return matched;
        }

        private void ExplainLine(ulong eligible, ulong matched, bool complete, long? line = null)
        {
            if (explanations is null) return;
            for (; eligible != 0; eligible &= eligible - 1)
            {
                var index = BitOperations.TrailingZeroCount(eligible);
                var bit = 1UL << index;
                var firstMatch = (matched & bit & ~explainedMatch) != 0;
                if (explanations[index] is not null && !firstMatch) continue;
                explanations[index] = owner.roots[index].Explain(Facts(bit, line ?? CurrentLine), complete);
                if (firstMatch) explainedMatch |= bit;
            }
        }

        private RuleFacts Facts(ulong bit, long line) => new(null, seen, bit, MatchSource.Body, nearSeen, line, line, PerLine: true);

        private static void Send(LineHit hit, ulong keep, Action<LineHit> emit)
        {
            var roots = hit.Roots & keep;
            if (roots != 0) emit(hit with { Roots = roots });
        }

        public void Dispose() => pending.Dispose();
    }
}
