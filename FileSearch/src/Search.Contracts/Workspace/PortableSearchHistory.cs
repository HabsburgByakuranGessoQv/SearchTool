using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableSearchTask([property: JsonRequired] string JobId, [property: JsonRequired] DateTimeOffset Started);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableSearchGroup([property: JsonRequired] string Id, [property: JsonRequired] string Label,
    [property: JsonRequired] bool SelectedSearchesOnly, [property: JsonRequired] PortableSearchTask[] Tasks);

public static class PortableSearchHistory
{
    public static PortableSearchGroup[]? Copy(PortableSearchGroup[]? groups, IEnumerable<string> expectedJobs)
    {
        if (groups is null) return null; // Formats 1/2 never imply a group association.
        var expectedArray = expectedJobs.Take(PortableWorkspaceContract.MaximumSessions + 1).ToArray();
        var expected = expectedArray.ToHashSet(StringComparer.Ordinal);
        if (groups.Length is < 1 or > PortableWorkspaceContract.MaximumSessions ||
            expectedArray.Length is < 1 or > PortableWorkspaceContract.MaximumSessions || expected.Count != expectedArray.Length) throw Invalid();
        var ids = new HashSet<string>(StringComparer.Ordinal); var jobs = new HashSet<string>(StringComparer.Ordinal);
        var copied = new List<PortableSearchGroup>();
        foreach (var group in groups)
        {
            if (group is null || !Guid.TryParseExact(group.Id, "N", out var id) || id == Guid.Empty ||
                id.ToString("N") != group.Id || !ids.Add(group.Id) || !group.SelectedSearchesOnly ||
                string.IsNullOrWhiteSpace(group.Label) || group.Label.Length > 512 || group.Label.Any(char.IsControl) ||
                !PreviewLayoutContract.WellFormed(group.Label) || group.Tasks is not { Length: > 0 and <= PortableWorkspaceContract.MaximumSessions })
                throw Invalid();
            foreach (var task in group.Tasks)
                if (task is null || !PortableWorkspaceContract.Identifier(task.JobId) || task.Started == default ||
                    !expected.Contains(task.JobId) || !jobs.Add(task.JobId)) throw Invalid();
            copied.Add(group with { Tasks = group.Tasks.Select(task => task with { }).ToArray() });
        }
        if (!jobs.SetEquals(expected)) throw Invalid();
        return copied.ToArray();
    }
    public static void ValidateTask(PortableSearchGroup[]? groups, string jobId, DateTimeOffset started)
    {
        if (groups is null) return;
        var task = groups.SelectMany(group => group.Tasks).SingleOrDefault(task => task.JobId == jobId);
        if (task is null || task.Started != started) throw Invalid();
    }
    public static bool Equivalent(PortableSearchGroup[]? left, PortableSearchGroup[]? right) =>
        JsonSerializer.Serialize(left, Protocol.Json) == JsonSerializer.Serialize(right, Protocol.Json);
    private static InvalidDataException Invalid() => new("保存包的所选搜索归属、任务身份或范围无法确认。");
}
