using System.Text.Json;

namespace Search.Infrastructure.Reading;

// This optional worker claim covers only emitted text units. It is not proof of
// workbook coverage, source identity, original-line boundaries, or cache provenance.
internal static class SpreadsheetExtractedUnitProtocol
{
    internal static bool ValidIfPresent(JsonElement root, string extension, out bool completeGroups, out bool lineSafe)
    {
        completeGroups = false;
        lineSafe = false;
        if (root.ValueKind != JsonValueKind.Object) return false;
        var markerCount = Find(root, "completeExtractedUnits", out var marker);
        var groupCount = Find(root, "completeAlternativeGroups", out var groupMarker);
        // Older workers could advertise these fields for BIFF5 even when a
        // display format was unknown. Preserve readable text, but never trust
        // those fields as per-line provenance for that scope.
        if (LegacySpreadsheet(extension) && StringProperty(root, "scope", "legacyCellsAndSavedResults")) return true;
        if (markerCount == 0) return groupCount == 0; // Older workers send neither field.
        if (markerCount != 1 || marker.ValueKind != JsonValueKind.Number ||
            !marker.TryGetInt32(out var version) || version is not (1 or 2) ||
            groupCount > 1 || groupCount == 1 && (groupMarker.ValueKind != JsonValueKind.Number ||
                !groupMarker.TryGetInt32(out var groupVersion) || groupVersion != version) ||
            !SpreadsheetExtension(extension) ||
            Find(root, "protocol", out var protocol) != 1 || protocol.ValueKind != JsonValueKind.Number ||
            !protocol.TryGetInt32(out var protocolVersion) || protocolVersion != 1 ||
            !NonemptyStringValue(root, "requestId") ||
            !ValidStatus(root) ||
            !ValidScope(root, extension) ||
            !BooleanProperty(root, "protectedSource", false) ||
            !BooleanProperty(root, "terminal", true)) return false;
        var commentCount = Find(root, "uncertainSpreadsheetComments", out var comments);
        if (commentCount > 1 || commentCount == 1 && comments.ValueKind != JsonValueKind.False)
            return false;
        var odsCommentCount = Find(root, "uncertainOdsComments", out var odsComments);
        if (odsCommentCount > 1 || odsCommentCount == 1 && odsComments.ValueKind != JsonValueKind.False)
            return false;
        if (Find(root, "blocks", out var blocks) != 1 || blocks.ValueKind != JsonValueKind.Array || blocks.GetArrayLength() > 10_000)
            return false;
        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || !NonemptyString(block, "kind", out var kind) ||
                !ValidKind(kind, extension) ||
                !NonemptyStringValue(block, "text") || !NonemptyStringValue(block, "location") ||
                Find(block, "alternativePartial", out _) != 0) return false;
        }
        completeGroups = groupCount == 1;
        lineSafe = completeGroups && version == 2;
        return true;
    }

    private static int Find(JsonElement value, string name, out JsonElement result)
    {
        result = default; var count = 0;
        foreach (var property in value.EnumerateObject())
            if (property.NameEquals(name)) { result = property.Value; if (++count > 1) return count; }
        return count;
    }

    private static bool NonemptyString(JsonElement value, string name, out string? result)
    {
        result = Find(value, name, out var property) == 1 && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
        return !string.IsNullOrEmpty(result);
    }

    // Avoid allocating another copy of potentially large extracted text merely
    // to check that the worker did not emit an empty unit.
    private static bool NonemptyStringValue(JsonElement value, string name) =>
        Find(value, name, out var property) == 1 && property.ValueKind == JsonValueKind.String && !property.ValueEquals("");

    private static bool StringProperty(JsonElement value, string name, string expected) =>
        NonemptyString(value, name, out var actual) && actual == expected;

    private static bool LegacySpreadsheet(string extension) =>
        extension.Equals(".xls", StringComparison.OrdinalIgnoreCase) || extension.Equals(".xlt", StringComparison.OrdinalIgnoreCase);

    internal static bool SpreadsheetExtension(string extension) => LegacySpreadsheet(extension) ||
        extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) || extension.Equals(".xlsm", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".xltx", StringComparison.OrdinalIgnoreCase) || extension.Equals(".xltm", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".ods", StringComparison.OrdinalIgnoreCase);

    internal static bool ValidKind(string? kind, string extension) =>
        kind is "cell" or "formula" or "cachedValue" ||
        kind == "cellComment" && !extension.Equals(".ods", StringComparison.OrdinalIgnoreCase) ||
        kind == "commentText" && extension.Equals(".ods", StringComparison.OrdinalIgnoreCase);

    private static bool ValidScope(JsonElement value, string extension) =>
        !extension.Equals(".ods", StringComparison.OrdinalIgnoreCase) &&
            StringProperty(value, "scope", "cells+formulas+cachedValues+hiddenSheets+comments") ||
        extension.Equals(".ods", StringComparison.OrdinalIgnoreCase) && StringProperty(value, "scope", "odsCells+comments");

    private static bool ValidStatus(JsonElement value) => StringProperty(value, "status", "complete") ||
        StringProperty(value, "status", "partial") && StringProperty(value, "reason", "ContentLimitReached");

    private static bool BooleanProperty(JsonElement value, string name, bool expected)
    {
        return Find(value, name, out var property) == 1 && property.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False);
    }
}
