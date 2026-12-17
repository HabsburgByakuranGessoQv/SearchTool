using Search.Contracts;

namespace Search.Application;

// Opt-in, module-specific capability. Ordinary readers do not acquire a new
// property or fallback route. Identity is evidence, never execution approval.
public interface IFilterContentReadSession
{
    FilterContentIdentity FilterIdentity { get; }
}

public static class FilterContentResult
{
    public static ResultItem Bind(ResultItem item, ContentReadSession session)
    {
        if (session is not IFilterContentReadSession selected) return item;
        var identity = selected.FilterIdentity;
        FilterContentIdentityContract.Validate(identity);
        if (session.Protected || session.SupportsDeferredText || session.SourceChangedDuringRead ||
            item.ChangedDuringRead || session.SourceHash != identity.SourceSha256 ||
            session.Provider != "document:segments-v1" || session.Coverage != ReadCoverage.Partial ||
            item.SelectedContentSource is not null || item.JointContentRejection is not null)
            throw new InvalidDataException("IFilter读取身份不能绑定到此结果。");
        var result = item with
        {
            SelectedContentSource = new SelectedContentSource(2, SelectedContentSourceContract.FilterBody,
                identity.SourceSha256, item.ScanLayoutIdentity!) { Filter = identity }
        };
        SelectedContentSourceContract.Validate(result);
        return result;
    }
}
