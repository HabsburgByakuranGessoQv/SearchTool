using Search.Contracts;

namespace Search.Application;

public interface IConverterContentReadSession
{
    ConverterContentIdentity ConverterIdentity { get; }
}

// Module-specific identity opt-in, not a new default or implicit reader switch.
public static class ConverterContentResult
{
    public static ResultItem Bind(ResultItem item, ContentReadSession session)
    {
        if (session is not IConverterContentReadSession selected) return item;
        var identity = selected.ConverterIdentity;
        ConverterContentIdentityContract.Validate(identity);
        if (session is IFilterContentReadSession || session.Protected || session.SupportsDeferredText ||
            session.SourceChangedDuringRead || item.ChangedDuringRead || session.SourceHash != identity.SourceSha256 ||
            session.Provider != "document:segments-v1" || session.Coverage != ReadCoverage.Partial ||
            item.SelectedContentSource is not null || item.JointContentRejection is not null)
            throw new InvalidDataException("转换器文字来源不能绑定到此结果。");
        var result = item with
        {
            SelectedContentSource = new SelectedContentSource(3, SelectedContentSourceContract.ConverterBody,
                identity.SourceSha256, item.ScanLayoutIdentity!) { Converter = identity }
        };
        SelectedContentSourceContract.Validate(result);
        return result;
    }
}
