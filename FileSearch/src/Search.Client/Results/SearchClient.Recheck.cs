using System.IO;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<CompleteResultResponse> CompleteResultAsync(CompleteResultRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidIdentity(request.JobId) || !ValidIdentity(request.ItemId) || request.Sequence <= 0)
            throw new ArgumentException("请选择有效的检查记录。");
        var response = await CallAsync<CompleteResultResponse>("complete-result", request, token).ConfigureAwait(false);
        try
        {
            if (response.BaseSequence != request.Sequence || !Enum.IsDefined(response.Outcome))
                throw new InvalidDataException("统计回复与所选记录不一致。");
            if (response.Outcome == RecheckOutcome.Superseded)
            {
                if (response.Item is not null) throw new InvalidDataException("统计回复包含了其他检查记录。");
                return response;
            }
            if (response.Item is not { } item || item.JobId != request.JobId || item.Id != request.ItemId ||
                item.Sequence <= request.Sequence || item.DeferredSearch is not null ||
                item.Recheck is not { } origin || origin.FromSequence != request.Sequence ||
                !Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage) || !ContentReadFailureContract.IsValid(item) || item.MatchCount < 0 ||
                item.Locations is null || item.RuleResults is null || item.RuleResults.Any(rule => rule is null || !Enum.IsDefined(rule.Match) || rule.MatchCount < 0) ||
                item.SourceHash is { } hash && (hash.Length != 64 || !hash.All(Uri.IsHexDigit)))
                throw new InvalidDataException("统计回复与所选记录不一致。");
            DeferredTextContract.ValidateResult(item);
            return response;
        }
        catch (ArgumentException error) { throw new InvalidDataException("统计回复无法确认，请重试。", error); }
    }

    private static bool ValidIdentity(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);
}
