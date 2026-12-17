using System.Globalization;
using System.Text;
using System.Text.Json;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

// Only the desktop history list opts in. Never copy arbitrary request subtrees into a response.
internal static class HistoryDisplaySummary
{
    private static readonly string[] DateBounds =
        ["modifiedAfter", "modifiedBefore", "dateAfter", "dateBefore", "recentDays", "datePeriod", "customDateRange"];

    internal static JsonElement? TryCreate(JsonElement request, string location)
    {
        Dictionary<string, object> fields = new();
        try
        {
            if (!DescribeSelection(request, location, fields) || !DescribeConditions(request, fields)) return null;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Incomplete legacy or unknown display fields. Original history/location errors propagate separately.
            return null;
        }

        int budget = 1024 - ",\"displaySummary\":"u8.Length;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fields, Protocol.Json);
        if (bytes.Length > budget && fields.Remove("firstRoot"))
            bytes = JsonSerializer.SerializeToUtf8Bytes(fields, Protocol.Json);
        return bytes.Length <= budget ? JsonElement.Parse(bytes) : null;
    }

    private static bool DescribeSelection(JsonElement source, string location, Dictionary<string, object> fields)
    {
        var roots = source.GetProperty("roots");
        int count = roots.GetArrayLength();
        bool scope = Present(source, "resultScope", out _);
        if (count > 256 || scope != (count == 0) || string.IsNullOrWhiteSpace(location)) return false;
        fields["rootCount"] = count;
        if (scope) fields["resultScope"] = true;
        if (count > 1)
        {
            string? first = roots[0].GetString();
            if (string.IsNullOrWhiteSpace(first)) return false;
            // Never split on '、' or expose text beyond the original location's truncation.
            fields["firstRoot"] = location.StartsWith(first, StringComparison.Ordinal) ? first : location;
        }
        fields["target"] = Present(source, "target", out var target) ? Known<SearchTarget>(target) : SearchTarget.Files;
        fields["includeSubfolders"] = source.GetProperty("includeSubfolders").GetBoolean();
        fields["searchArchives"] = Present(source, "searchArchives", out var archive) && archive.GetBoolean();
        fields["searchMailAttachments"] = Present(source, "searchMailAttachments", out var mail) && mail.GetBoolean();
        if (source.GetProperty("excludedRoots").GetArrayLength() > 0) fields["excludedRoots"] = new[] { true };

        var rules = source.GetProperty("selectedRules");
        int ruleCount = rules.GetArrayLength();
        bool trial = source.GetProperty("isRuleTrial").GetBoolean();
        bool body = Present(source, "content", out var content);
        if (ruleCount + (body ? 1 : 0) > 64 || (trial && ruleCount == 0 && !body)) return false;
        fields["ruleCount"] = ruleCount;
        fields["isRuleTrial"] = trial;
        if (body) fields["content"] = new { type = Known<ConditionType>(content.GetProperty("type")) };
        if (ruleCount > 0)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in rules.EnumerateArray())
            {
                var id = rule.GetProperty("id").GetString();
                var label = rule.GetProperty("name").GetString();
                if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || !ids.Add(id) ||
                    string.IsNullOrWhiteSpace(label) || label.Length > 200) return false;
            }
            var name = DisplayName(rules[0].GetProperty("name").GetString());
            if (string.IsNullOrWhiteSpace(name)) return false;
            fields["selectedRules"] = new[] { new { name } };
        }
        return true;
    }

    private static bool DescribeConditions(JsonElement source, Dictionary<string, object> fields)
    {
        fields["nameScope"] = Known<FileNameScope>(source.GetProperty("nameScope"));
        bool legacy = source.GetProperty("nameContains").GetString() is { Length: > 0 };
        if (legacy) fields["nameContains"] = "x";
        if (Present(source, "nameCondition", out var name))
        {
            if (legacy) return false;
            fields["nameCondition"] = new { type = Known<NameConditionType>(name.GetProperty("type")) };
        }
        if (Present(source, "folderFilter", out var folder) && (HasTerms(folder) ||
            (Present(folder, "required", out var leaves) && leaves.EnumerateArray().Any(HasTerms))))
            fields["folderFilter"] = new { };
        var extensions = source.GetProperty("extensions");
        if (extensions.GetArrayLength() > 0)
        {
            bool noExtension = extensions.EnumerateArray().All(item => (item.GetString() ?? throw new JsonException()).Trim() is "" or "." or "*.");
            fields["extensions"] = new[] { noExtension ? "" : "x" };
        }
        long? minimum = source.GetProperty("minimumBytes").Deserialize<long?>(Protocol.Json);
        long? maximum = source.GetProperty("maximumBytes").Deserialize<long?>(Protocol.Json);
        if (minimum < 0 || maximum < 0 || minimum > maximum) return false;
        if (minimum.HasValue) fields["minimumBytes"] = true;
        if (maximum.HasValue) fields["maximumBytes"] = true;
        fields["dateKind"] = Known<FileDateKind>(source.GetProperty("dateKind"));
        if (Present(source, "datePeriod", out var period)) _ = Known<CalendarDatePeriod>(period);
        foreach (string bound in DateBounds)
            if (Present(source, bound, out _)) fields[bound] = true;
        var required = source.GetProperty("requiredAttributes").Deserialize<FileAttributes>(Protocol.Json);
        var excluded = source.GetProperty("excludedAttributes").Deserialize<FileAttributes>(Protocol.Json);
        if (!FileAttributeConditions.IsValid(required, excluded)) return false;
        if (required != 0) fields["requiredAttributes"] = true;
        if (excluded != 0) fields["excludedAttributes"] = true;
        return true;
    }

    private static bool HasTerms(JsonElement folder) =>
        folder.GetProperty("included").GetArrayLength() > 0 || folder.GetProperty("excluded").GetArrayLength() > 0;

    private static bool Present(JsonElement source, string field, out JsonElement value) =>
        source.TryGetProperty(field, out value) && value.ValueKind != JsonValueKind.Null;

    private static T Known<T>(JsonElement value) where T : struct, Enum
    {
        var parsed = value.Deserialize<T>(Protocol.Json);
        return Enum.IsDefined(parsed) ? parsed : throw new JsonException();
    }

    private static string? DisplayName(string? value)
    {
        if (value is null or { Length: > 200 }) return null;
        var clean = new StringBuilder(value.Length);
        foreach (char c in value)
            clean.Append(char.IsControl(c) || c is '\u061c' or '\u200e' or '\u200f' or >= '\u2028' and <= '\u202e'
                or >= '\u2066' and <= '\u2069' ? ' ' : c);
        string text = clean.ToString().Trim();
        if (text.Length <= 64) return text;
        int end = StringInfo.ParseCombiningCharacters(text).Last(index => index <= 63);
        return end == 0 ? null : text[..end] + "…";
    }
}
