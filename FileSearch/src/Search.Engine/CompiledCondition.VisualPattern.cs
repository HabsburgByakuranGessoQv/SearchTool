using System.Text.RegularExpressions;

namespace Search.Engine;

internal sealed record PatternDefinition(string Expression, int MaximumWidth, string? ReferenceCaseExpression = null)
{
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
    // Only the validated structured compiler supplies this proof.
    // Definitions reconstructed from expression text have no proof.
    internal string? RequiredLiteral { get; init; }
#endif
}

public sealed partial class CompiledCondition
{
    private sealed class VisualMatcher
    {
        private readonly Regex regex;
        private readonly bool useReferenceCase;
        internal PatternDefinition Definition { get; }
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
        internal string? RequiredLiteral { get; }
#endif

        internal VisualMatcher(PatternDefinition definition, bool matchCase)
        {
            useReferenceCase = !matchCase && definition.ReferenceCaseExpression is not null;
            var expression = useReferenceCase ? definition.ReferenceCaseExpression! : definition.Expression;
            if (definition.MaximumWidth is < 1 or > 4096 || expression is not { Length: > 0 and <= 8192 })
                throw new ArgumentException("样式长度超出限制。");
            Definition = definition;
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
            // Regex IgnoreCase and the legacy reference folding have their
            // own equivalence rules. Never substitute an ordinal filter.
            if (matchCase && definition.RequiredLiteral is { Length: >= 3 and <= 256 } literal &&
                literal.AsSpan().IndexOfAny('\r', '\n', '\0') < 0)
                RequiredLiteral = literal;
#endif
            try
            {
                regex = new(expression, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant |
                    (matchCase || useReferenceCase ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromSeconds(1));
                if (regex.IsMatch("")) throw new ArgumentException("样式必须包含至少一个必填片段。");
            }
            catch (NotSupportedException error) { throw new ArgumentException("样式组合太复杂，请减少片段或缩小数量范围。", error); }
        }

        internal (int Offset, int Length) Find(PatternTextWindow window, int start, int end)
        {
            var normalizedStart = window.StartAtOrAfter(start);
            var normalizedEnd = window.EndAtOrBefore(end);
            if (normalizedStart >= normalizedEnd) return (-1, 0);
            try
            {
                var matches = regex.EnumerateMatches(window.GetText(useReferenceCase)[..normalizedEnd], normalizedStart);
                if (!matches.MoveNext() || matches.Current.Length == 0) return (-1, 0);
                var span = matches.Current;
                var sourceStart = window.SourceOffset(span.Index);
                return (sourceStart, window.SourceOffset(span.Index + span.Length) - sourceStart);
            }
            catch (RegexMatchTimeoutException error)
            {
                throw new IOException("样式匹配超过处理时间，当前文件尚未确认。", error);
            }
        }
    }

    // Normalize line separators only for the pattern engine. Every boundary maps back to the
    // original reader coordinates so locations and snippets preserve the source text.
    private sealed class PatternTextWindow(TextLineBreaks breaks)
    {
        private char[] text = [];
        private char[] referenceText = [];
        private bool referenceTextReady;
        private int[] source = [];
        private int count;
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
        private string? pendingBlock;
        private bool pendingPreviousCr;

        internal void Begin(string block, bool previousCr)
        {
            pendingBlock = block;
            pendingPreviousCr = previousCr;
        }

        internal void EnsurePrepared(CancellationToken token)
        {
            if (pendingBlock is not { } block) return;
            Prepare(block, pendingPreviousCr, token);
            pendingBlock = null;
        }
#endif
        internal ReadOnlySpan<char> GetText(bool useReferenceCase)
        {
            if (!useReferenceCase) return text.AsSpan(0, count);
            if (!referenceTextReady)
            {
                if (referenceText.Length < count) Array.Resize(ref referenceText, count);
                for (var index = 0; index < count; index++)
                    referenceText[index] = ReferenceCase.FoldCodeUnit(text[index]);
                referenceTextReady = true;
            }
            return referenceText.AsSpan(0, count);
        }

        internal void Prepare(string block, bool previousCr, CancellationToken token)
        {
            if (text.Length < block.Length) Array.Resize(ref text, block.Length);
            if (source.Length <= block.Length) Array.Resize(ref source, block.Length + 1);
            count = 0;
            referenceTextReady = false;
            var index = previousCr && block.Length != 0 && block[0] == '\n' ? 1 : 0;
            while (index < block.Length)
            {
                if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                source[count] = index;
                var value = block[index];
                text[count++] = value is '\r' or '\n'
                    ? breaks.IsSeparatorAt(block.AsSpan(), index, previousCr) ? '\n' : '\r'
                    : value;
                index++;
                if (value == '\r' && index < block.Length && block[index] == '\n') index++;
            }
            source[count] = block.Length;
        }

        internal int SourceOffset(int index) => source[index];
        internal int StartAtOrAfter(int offset)
        {
            var index = Array.BinarySearch(source, 0, count + 1, offset);
            return index < 0 ? ~index : index;
        }
        internal int EndAtOrBefore(int offset)
        {
            var index = Array.BinarySearch(source, 0, count + 1, offset);
            return index < 0 ? ~index - 1 : index;
        }
    }
}
