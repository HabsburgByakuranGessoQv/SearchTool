using Search.Contracts;
using Search.Engine;

namespace Search.Application;

// A compiled matcher owns its local slots; equivalent configured terms share one report identity.
internal sealed class LegacyReportTermSlots
{
    private readonly Dictionary<(int Source, int Batch, int Slot), (ConfiguredMatchTerm Local, bool PerLine, ConfiguredMatchTerm Global)> terms = [];
    private readonly Dictionary<TermKey, ConfiguredMatchTerm> canonical = new(new TermKeyComparer());
    private readonly List<ConfiguredMatchTerm> definitions = [];

    private readonly record struct TermKey(int Scope, ConfiguredMatchTerm Term);

    private sealed class TermKeyComparer : IEqualityComparer<TermKey>
    {
        public bool Equals(TermKey left, TermKey right)
        {
            if (left.Scope != right.Scope || (left.Term with { Slot = 0, Text = "" }) != (right.Term with { Slot = 0, Text = "" }))
                return false;
            return TextComparer(left.Term).Equals(left.Term.Text, right.Term.Text);
        }

        public int GetHashCode(TermKey key)
        {
            var hash = new HashCode();
            hash.Add(key.Scope); hash.Add(key.Term with { Slot = 0, Text = "" });
            hash.Add(key.Term.Text, TextComparer(key.Term));
            return hash.ToHashCode();
        }

        private static StringComparer TextComparer(ConfiguredMatchTerm term) =>
            term.MatchCase || term.Kind == ConfiguredMatchTermKind.FuzzyText && term.LegacyLikeProfile is not null
                ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    }

    internal ConfiguredMatchTerm Get(int slot) => (uint)slot < (uint)definitions.Count
        ? definitions[slot] : throw new InvalidDataException("关键词定义无法确认。");

    internal ConfiguredMatchTerm Map(int source, int batch, ConfiguredMatchTerm term, bool perLine = false)
    {
        ArgumentNullException.ThrowIfNull(term);
        if (source < 0 || batch < 0 || term.Slot < 0) throw new ArgumentOutOfRangeException();
        var key = (source, batch, term.Slot);
        if (terms.TryGetValue(key, out var previous))
        {
            if (previous.Local != term || previous.PerLine != perLine) throw new InvalidDataException("关键词条件在读取中发生变化。");
            return previous.Global;
        }
        var scopedTerm = perLine && term.ScopeKnown && !term.PerLineScope ? term with { PerLineScope = true } : term;
        // Older or synthetic descriptors without root scope cannot prove advanced-term equivalence.
        var canMerge = scopedTerm.Kind is ConfiguredMatchTermKind.Literal or ConfiguredMatchTermKind.LegacyPattern || scopedTerm.ScopeKnown;
        var canonicalKey = new TermKey(-1, scopedTerm);
        ConfiguredMatchTerm? mapped = null;
        if (!canMerge || !canonical.TryGetValue(canonicalKey, out mapped))
        {
            if (definitions.Count >= ReportTermEvidenceContract.MaximumTerms) throw new IOException("关键词数量超过报告容量。");
            mapped = scopedTerm with { Slot = definitions.Count };
            if (canMerge) canonical.Add(canonicalKey, mapped);
            definitions.Add(mapped);
        }
        terms.Add(key, (term, perLine, mapped));
        return mapped;
    }
}
