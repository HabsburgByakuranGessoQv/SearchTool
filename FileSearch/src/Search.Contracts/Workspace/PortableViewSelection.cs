using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableViewSelection(
    [property: JsonRequired] string ViewId,
    [property: JsonRequired] string JobId,
    [property: JsonRequired] ResultMemberReference[] Members);

public static class PortableViewSelectionContract
{
    public const int MaximumMembers = 4098; // Saved selection plus independent active and page-first rows.
    public const int MaximumBytes = 512 * 1024;

    public static PortableViewSelection Copy(PortableViewSelection request, long boundary = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(request);
        PortableViewContract.Validate(new PortableViewSession(request.ViewId, request.JobId));
        if (boundary < 0 || request.Members is not { Length: <= MaximumMembers })
            throw new ArgumentException("保存视图的所选记录超过容量或缺失。");
        request = request with { Members = request.Members.ToArray() };
        var seen = new HashSet<ResultMemberReference>();
        foreach (var member in request.Members)
        {
            ResultScopeContract.ValidateMember(member, boundary);
            if (!seen.Add(member)) throw new ArgumentException("保存视图的所选版本重复。");
        }
        var bytes = PortableWorkspaceArchive.EncodeMetadata(request, MaximumBytes);
        using var document = JsonDocument.Parse(bytes);
        return PortableWorkspaceProtocol.Read<PortableViewSelection>(document.RootElement);
    }

    public static PortableViewSelection Validate(PortableViewSelection response, PortableViewSelection request, long boundary)
    {
        var copy = Copy(response, boundary);
        if (copy.ViewId != request.ViewId || copy.JobId != request.JobId)
            throw new InvalidDataException("保存视图所选记录的响应身份不一致。");
        var order = request.Members.Select((member, index) => (member, index)).ToDictionary(value => value.member, value => value.index);
        var previous = -1;
        foreach (var member in copy.Members)
        {
            if (!order.TryGetValue(member, out var index) || index <= previous)
                throw new InvalidDataException("保存视图返回了未请求或顺序不符的版本。");
            previous = index;
        }
        return copy;
    }
}
