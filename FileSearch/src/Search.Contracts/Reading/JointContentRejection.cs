using System.Text.Json.Serialization;

namespace Search.Contracts;

// Versioned proof carried separately from single-source result evidence.
// SQLite and portable capability guards reject readers that would erase it.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record JointContentRejection(
    [property: JsonRequired] int Format,
    [property: JsonRequired] string RequestIdentity,
    [property: JsonRequired] string JobId,
    [property: JsonRequired] string ItemId,
    [property: JsonRequired] string Path,
    [property: JsonRequired] long Size,
    [property: JsonRequired] DateTimeOffset Modified,
    [property: JsonRequired] string SourceHash,
    [property: JsonRequired] ContentRejectionObservation Converted,
    [property: JsonRequired] ContentRejectionObservation Raw);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ContentRejectionObservation(
    [property: JsonRequired] string LayoutIdentity,
    [property: JsonRequired] ReadCoverage Coverage,
    [property: JsonRequired] ContentRejectionRule[] Rules);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ContentRejectionRule(
    [property: JsonRequired] string RuleId,
    [property: JsonRequired] MatchStatus Match);
