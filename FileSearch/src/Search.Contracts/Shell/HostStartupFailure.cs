namespace Search.Contracts;

public static class HostStartupFailure
{
    public const int IncompatibleStoreExitCode = 73;
    public const string IncompatibleStoreMessage = "数据目录属于其他程序或更新版本，已保留原文件。";
    public const string DesktopStartupMessage = "数据可能不兼容，或该位置正在使用，请检查后重试。";
    public const int StorePathExitCode = 75;
    public const string DesktopStorePathMessage = "无法确认数据位置，请检查本机路径和访问权限后重试。";
    public const int UnknownStoreExitCode = 74;
    public const string UnknownStoreMessage = "不能把已有未知数据库作为任务库。";
    public const string DesktopUnknownStoreMessage = "数据可能无法识别，或该位置正在使用，请检查后重试。";
}
