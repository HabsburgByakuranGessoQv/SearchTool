namespace Search.Contracts;

// Every preview identifies whether its returned body is usable for this read.
public static class PreviewContentContract
{
    public static void Validate(PreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.BindContentIdentity)
        {
            if (request.ExpectedContentLayoutHash is not null) throw new ArgumentException("预览信息不完整，请重新读取。");
            return;
        }
        if (request.Sequence is not > 0 || request.Characters is < 2 or > 65536 || request.Offset < 0 ||
            request.CurrentSource || request.CurrentRules || request.FindLayout || request.ExpectedLayoutHash is not null || request.LayoutRuleId is not null ||
            (request.ExpectedSourceHash is null) != (request.ExpectedProvider is null) ||
            (request.ExpectedSourceHash is null) != (request.ExpectedContentLayoutHash is null) ||
            request.ExpectedSourceHash is null && request.Offset != 0 ||
            request.ExpectedSourceHash is { } source && (!Hex(source) || !Hex(request.ExpectedContentLayoutHash) ||
                request.ExpectedProvider is not ("text" or "document:segments-v1")))
            throw new ArgumentException("预览信息不完整，请重新读取。");
    }

    public static void Validate(PreviewResponse value, PreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(request);
        Validate(request);
        if (value.ContentStatus is not { } status || status == PreviewContentStatus.Unknown || !Enum.IsDefined(status) ||
            value.Text is null || value.Locations is null || value.Text.Length > request.Characters ||
            status == PreviewContentStatus.Available && value.LayoutChanged ||
            status == PreviewContentStatus.NotApplicable && request.ExpectedLayoutHash is not null)
            throw new ArgumentException("预览状态无法确认，请重新读取。");
        if (!request.BindContentIdentity)
        {
            if (value.ContentSourceHash is not null || value.ContentProvider is not null || value.ContentLayoutHash is not null ||
                value.ContentIdentityChanged || value.ContentLayoutChanged)
                throw new ArgumentException("预览状态无法确认，请重新读取。");
            return;
        }
        if (value.LayoutChanged || value.LayoutHash is not null || value.LayoutCoverage is not null ||
            value.Reason is { Length: > 1024 } || value.Reason is not null && !PreviewLayoutContract.WellFormed(value.Reason) ||
            value.ContentStatus is (PreviewContentStatus.Available or PreviewContentStatus.NotApplicable) &&
                (value.Offset != request.Offset || value.HasMore && value.Text.Length == 0 || !PreviewLayoutContract.WellFormed(value.Text)))
            throw new ArgumentException("预览状态无法确认，请重新读取。");
        if (value.ContentIdentityChanged || value.ContentLayoutChanged)
        {
            if (request.ExpectedSourceHash is null || value.ContentIdentityChanged && value.ContentLayoutChanged ||
                value.SourceChanged || value.ContentStatus != PreviewContentStatus.Unavailable || value.Text != "" || value.HasMore ||
                value.Offset != request.Offset || value.Locations.Length != 0 || value.ContentSourceHash is not null ||
                value.ContentProvider is not null || value.ContentLayoutHash is not null)
                throw new ArgumentException("预览状态无法确认，请重新读取。");
            return;
        }
        var noIdentity = value.ContentSourceHash is null && value.ContentProvider is null && value.ContentLayoutHash is null;
        if (value.ContentStatus == PreviewContentStatus.Unavailable &&
            (value.Text != "" || value.HasMore || value.Offset != request.Offset || value.Locations.Length != 0))
            throw new ArgumentException("预览状态无法确认，请重新读取。");
        if (value.ContentStatus == PreviewContentStatus.Available && !noIdentity &&
            (!Hex(value.ContentSourceHash) || value.ContentProvider is not ("text" or "document:segments-v1") || !Hex(value.ContentLayoutHash) ||
                request.ExpectedSourceHash is { } expected && (!string.Equals(expected, value.ContentSourceHash, StringComparison.OrdinalIgnoreCase) ||
                    request.ExpectedProvider != value.ContentProvider || !string.Equals(request.ExpectedContentLayoutHash, value.ContentLayoutHash, StringComparison.OrdinalIgnoreCase))) ||
            request.ExpectedSourceHash is not null && value.ContentStatus == PreviewContentStatus.Available && noIdentity ||
            value.ContentStatus != PreviewContentStatus.Available && !noIdentity)
            throw new ArgumentException("预览状态无法确认，请重新读取。");
    }

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
