namespace Search.Contracts;

public static class PreviewFindLayoutContract
{
    public static void Validate(PreviewFindRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Text is null || request.Text.Length is < 1 or > 4096 || !PreviewLayoutContract.WellFormed(request.Text))
            throw new ArgumentException("请输入有效的查找文字，最多4096个字符。");
        if (request.CurrentSource && !request.RequireLayout) throw new ArgumentException("当前内容查找需要有效的读取布局。");
        if (!request.RequireLayout)
        {
            if (request.ExpectedLayoutHash is not null) throw new ArgumentException("查找信息不完整。");
            return;
        }
        if (string.IsNullOrWhiteSpace(request.JobId) || request.JobId.Length > 256 ||
            string.IsNullOrWhiteSpace(request.ItemId) || request.ItemId.Length > 256 || request.Sequence <= 0 ||
            request.StartOffset < 0 ||
            (request.ExpectedSourceHash is null) != (request.ExpectedProvider is null) ||
            request.ExpectedSourceHash is { } source && (!Hex(source) || string.IsNullOrWhiteSpace(request.ExpectedProvider) || request.ExpectedProvider.Length > 128) ||
            request.ExpectedLayoutHash is { } layout && (!Hex(layout) || !Hex(request.ExpectedSourceHash) ||
                string.IsNullOrWhiteSpace(request.ExpectedProvider) || request.ExpectedProvider.Length > 128))
            throw new ArgumentException("查找信息无效，请重新查看。");
    }

    public static void Validate(PreviewFindResponse value, PreviewFindRequest request)
    {
        Validate(request);
        ArgumentNullException.ThrowIfNull(value);
        if (!request.RequireLayout) return;
        if (value.LayoutChanged)
        {
            if (request.ExpectedLayoutHash is null || value.SourceChanged || value.Hit is not null || value.LayoutHash is not null ||
                value.SourceHash is not null || value.Provider is not null)
                throw new ArgumentException("返回的查找结果无法确认。");
            return;
        }
        if (value.SourceChanged || value.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
        {
            if (value.Hit is not null || value.LayoutHash is not null) throw new ArgumentException("返回的查找结果无法确认。");
            return;
        }
        if (!Hex(value.SourceHash) || !Hex(value.LayoutHash) || value.Provider is not ("text" or "document:segments-v1") ||
            value.Coverage is not (ReadCoverage.Complete or ReadCoverage.Partial) ||
            request.ExpectedSourceHash is { } source && !string.Equals(source, value.SourceHash, StringComparison.OrdinalIgnoreCase) ||
            request.ExpectedProvider is { } provider && provider != value.Provider ||
            request.ExpectedLayoutHash is { } layout && !string.Equals(layout, value.LayoutHash, StringComparison.OrdinalIgnoreCase) ||
            value.Hit is { } hit && (hit.Offset < 0 || hit.Length != request.Text.Length || hit.Offset > long.MaxValue - hit.Length ||
                hit.Location is { Length: > 1024 } || hit.Location is not null && !PreviewLayoutContract.WellFormed(hit.Location)))
            throw new ArgumentException("返回的查找结果无法确认。");
    }

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
