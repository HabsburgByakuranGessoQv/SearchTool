namespace Search.Infrastructure.Persistence;

public sealed class StorePathValidationException(Exception inner)
    : IOException("无法确认数据位置，请检查本机路径和访问权限。", inner);