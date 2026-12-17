using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Client.ConditionFiles;

internal sealed record DynamicMixedLocation([property: JsonRequired] bool Enabled, [property: JsonRequired] string Expression)
{
    internal static DynamicMixedLocation? Copy(DynamicMixedLocation? value, FolderExpressionMode mode)
    {
        if (value is null) return null;
        _ = LocationListReader.PrepareExpression(value.Expression, mode);
        return new(value.Enabled, value.Expression);
    }

    // No source-file reads. Protect directly named roots/references using current macro values.
    // This is only the immediate syntactic layer. Condition publication separately captures and
    // locks recursive sources through LocationListReader.WithProtectedRangesAsync.
    internal string[] ProtectionRoots()
    {
        var paths = new List<string>();
        foreach (var item in LocationExpressionTokenizer.Split(Expression))
        {
            if (item[0] is '+' or '-') continue;
            var value = item[0] is '!' or '=' ? item[1..].Trim() : item;
            paths.AddRange(ScanPathInput.ExpandMany(value).Select(ScanPathInput.ConcretePath));
        }
        return paths.Distinct(StringComparer.Ordinal).ToArray();
    }
}
