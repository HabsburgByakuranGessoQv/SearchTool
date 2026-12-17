using System.Text.Json.Serialization;

namespace Search.Client.ConditionFiles;

internal sealed record DynamicSegmentedLocation([property: JsonRequired] bool Enabled,
    [property: JsonRequired] string Anchor, [property: JsonRequired] LocationPathSegment[] Segments)
{
    internal static DynamicSegmentedLocation? Copy(DynamicSegmentedLocation? value) => value is null ? null :
        new(value.Enabled, ScanPathInput.ConcretePath(value.Anchor), SegmentedLocationResolver.CopySegments(value.Segments));
}
