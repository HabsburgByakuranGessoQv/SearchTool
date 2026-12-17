using Search.Contracts;

namespace Search.Client.RulePackages;

internal static class RulePackageNames
{
    internal static RuleSet[] NameNewImports(RuleSet[] imports, IEnumerable<RuleSet> existing)
    {
        var used = existing.Select(rule => rule.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Names only become occupied during this operation, so a suffix already
        // checked for the same base name can never become available later.
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        return imports.Select(rule =>
        {
            var originalName = rule.Name;
            var length = Math.Min(originalName.Length, 100);
            if (length < originalName.Length && char.IsHighSurrogate(originalName[length - 1])) length--;
            var name = length == originalName.Length ? originalName : originalName[..length].TrimEnd();
            if (string.IsNullOrWhiteSpace(name)) name = "导入规则";
            if (used.Add(name)) return name == originalName ? rule : rule with { Name = name };
            var firstSuffix = nextSuffix.TryGetValue(name, out var next) ? next : 2;
            for (var number = firstSuffix; ; number++)
            {
                var suffix = "（" + number.ToString(System.Globalization.CultureInfo.InvariantCulture) + "）";
                var prefixLength = Math.Min(name.Length, 100 - suffix.Length);
                if (prefixLength < name.Length && prefixLength > 0 && char.IsHighSurrogate(name[prefixLength - 1])) prefixLength--;
                var candidate = name[..prefixLength].TrimEnd() + suffix;
                if (used.Add(candidate))
                {
                    nextSuffix[name] = checked(number + 1);
                    return rule with { Name = candidate };
                }
            }
        }).ToArray();
    }
}
