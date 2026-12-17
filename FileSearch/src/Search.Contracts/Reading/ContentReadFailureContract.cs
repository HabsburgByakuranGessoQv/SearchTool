namespace Search.Contracts;

public static class ContentReadFailureContract
{
    public static bool IsValid(ResultItem item) => item.FailureKind is not { } failure ||
        Enum.IsDefined(failure) && item.Coverage == ReadCoverage.Unreadable;
}
