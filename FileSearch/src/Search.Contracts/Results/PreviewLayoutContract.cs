namespace Search.Contracts;

// Optional continuation of the exact layout previously returned by hit navigation.
public static class PreviewLayoutContract
{
    public static void Validate(PreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        PreviewContentContract.Validate(request);
        if (request.CurrentRules && (request.CurrentSource || request.FindLayout || request.BindContentIdentity || request.ExpectedLayoutHash is null))
            throw new ArgumentException("当前匹配需要有效的读取布局。");
        if (request.CurrentSource && (!request.FindLayout || request.ExpectedLayoutHash is null))
            throw new ArgumentException("当前内容预览需要有效的查找位置。");
        if (request.ExpectedLayoutHash is null)
        {
            if (request.LayoutRuleId is not null || request.FindLayout) throw new ArgumentException("预览信息不完整，请重新选择文件。");
            return;
        }
        if (request.FindLayout && request.LayoutRuleId is not null ||
            request.Sequence is not > 0 || request.Characters is < 2 or > 65536 || request.Offset < 0 ||
            request.Offset > long.MaxValue - request.Characters - 1 || request.ExpectedSourceHash is null || request.ExpectedProvider is null)
            throw new ArgumentException("预览信息不完整，请重新选择文件。");
        HitNavigationContract.Validate(new(request.JobId, request.ItemId, request.Sequence.Value,
            request.ExpectedSourceHash, request.ExpectedProvider, request.LayoutRuleId, null, false,
            ExpectedLayoutHash: request.ExpectedLayoutHash) { CurrentRules = request.CurrentRules });
    }

    public static void Validate(PreviewResponse value, PreviewRequest request)
    {
        Validate(request);
        ArgumentNullException.ThrowIfNull(value);
        PreviewContentContract.Validate(value, request);
        if (value.PartialReadBoundary)
        {
            if (request.ExpectedLayoutHash is null || request.ExpectedProvider != "text" || request.Offset <= 0 || value.ContentStatus != PreviewContentStatus.Unavailable ||
                value.SourceChanged || value.LayoutChanged || value.Text != "" || value.HasMore || value.Offset != request.Offset ||
                value.Locations is null || value.Locations.Length != 0 || value.LayoutCoverage != ReadCoverage.Partial ||
                !string.Equals(value.LayoutHash, request.ExpectedLayoutHash, StringComparison.OrdinalIgnoreCase) ||
                value.Reason is { Length: > 1024 } || value.Reason is not null && !WellFormed(value.Reason))
                throw new ArgumentException("预览内容无法确认，请重新查看。");
            return;
        }
        if (request.ExpectedLayoutHash is null) return;

        if (value.SourceChanged)
        {
            if (value.ContentStatus != PreviewContentStatus.Unavailable || value.LayoutChanged || value.Text != "" || value.HasMore || value.Offset != request.Offset ||
                value.Locations is null || value.Locations.Length != 0 || value.LayoutHash is not null || value.LayoutCoverage is not null ||
                value.Reason is { Length: > 1024 } || value.Reason is not null && !WellFormed(value.Reason))
                throw new ArgumentException("预览内容无法确认，请重新查看。");
            return;
        }
        if (value.LayoutChanged)
        {
            if (value.SourceChanged || value.Text != "" || value.HasMore ||
                value.Offset != request.Offset || value.Locations is null || value.Locations.Length != 0 ||
                value.LayoutHash is not null || value.LayoutCoverage is not null ||
                value.Reason is { Length: > 1024 } || value.Reason is not null && !WellFormed(value.Reason))
                throw new ArgumentException("预览内容无法确认，请重新查看。");
            return;
        }
        if (value.SourceChanged || value.Text is null || value.Locations is null || value.Locations.Length != 0 ||
            (request.FindLayout ? value.Offset > request.Offset || value.Offset < Math.Max(0, request.Offset - 1) : value.Offset != request.Offset) ||
            value.Text.Length > request.Characters ||
            value.HasMore && value.Text.Length == 0 ||
            value.LayoutHash is null || !string.Equals(value.LayoutHash, request.ExpectedLayoutHash, StringComparison.OrdinalIgnoreCase) ||
            value.LayoutCoverage is not (ReadCoverage.Complete or ReadCoverage.Partial) ||
            request.ExpectedProvider is not ("text" or "document:segments-v1") ||
            value.Reason is { Length: > 1024 } || !WellFormed(value.Text) || value.Reason is not null && !WellFormed(value.Reason))
            throw new ArgumentException("预览内容无法确认，请重新查看。");
    }

    public static bool WellFormed(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (++i >= value.Length || !char.IsLowSurrogate(value[i])) return false;
            }
            else if (char.IsLowSurrogate(value[i])) return false;
        }
        return true;
    }
}
