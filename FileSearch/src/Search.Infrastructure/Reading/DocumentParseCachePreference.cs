using System.Text.Json;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.Runtime;
using System.Runtime.ExceptionServices;

namespace Search.Infrastructure.Reading;

internal sealed record DocumentParseCachePreference(bool? Enabled, string? Notice, bool? PersistenceEnabled = null)
{
    internal static DocumentParseCachePreference Read(string? dataDirectory)
    {
        if (dataDirectory is null) return new(null, "未配置本机缓存设置位置。");
        try
        {
            var directory = LocalSourcePathPolicy.Validate(dataDirectory);
            var path = LocalSourcePathPolicy.Validate(Path.Combine(directory, "desktop-preferences.json"));
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length is < 1 or > DocumentParseCacheContract.MaximumPreferenceBytes) throw new InvalidDataException();
                using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 4 });
                return new(DocumentParseCacheContract.ReadPreference(json.RootElement), null,
                    DocumentParseCacheContract.ReadPersistencePreference(json.RootElement));
            }
            catch (FileNotFoundException)
            {
                const string prefix = "desktop-preferences.json.backup-";
                var inspected = 0;
                foreach (var candidate in Directory.EnumerateFiles(directory, prefix + "*"))
                {
                    if (++inspected > 256) return Unknown();
                    var name = Path.GetFileName(candidate);
                    if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length == prefix.Length + 32 &&
                        Guid.TryParseExact(name[prefix.Length..], "N", out _))
                        return new(null, "本机设置缺失且存在备份，请先在设置中恢复；缓存未自动启用。");
                }
                return new(true, null, false);
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or IOException or InvalidDataException or
            UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Preserve fatal and uninspectable fault chains; optional cache failures
            // alone must never stop normal document reading.
            var inspection = ReaderFaultPolicy.ScanSessionFault(error);
            if (inspection.Fatal is { } fatal) ExceptionDispatchInfo.Capture(fatal).Throw();
            if (inspection.Incomplete) ExceptionDispatchInfo.Capture(error).Throw();
            // No exception detail or document path enters cache diagnostics.
            return Unknown();
        }
    }

    private static DocumentParseCachePreference Unknown() => new(null, "本机缓存设置无法读取，请检查或恢复本机设置；原文件保持不变。");
}

public sealed partial class LocalContentReader
{
    private void InitializeDocumentParseCachePreference()
    {
        var preference = DocumentParseCachePreference.Read(readerDataDirectory);
        try { SetDocumentParseCacheEnabled(preference.Enabled == true); }
        catch (Exception error)
        {
            CheckReadFailure(error);
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
        }
        InitializePersistentParseCache(preference);
    }

    public DocumentParseCacheState ReadDocumentParseCacheState() => ReadDocumentParseCacheState(DocumentParseCachePreference.Read(readerDataDirectory));

    private DocumentParseCacheState ReadDocumentParseCacheState(DocumentParseCachePreference preference)
    {
        DocumentParseCacheStatus? status = null;
        try { status = ParseCache.Status; }
        catch (Exception error)
        {
            CheckReadFailure(error);
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
        }
        var available = status is not null && Volatile.Read(ref parseCacheUnavailable) == 0;
        var notice = preference.Notice;
        if (!available) notice = (notice is null ? "" : notice + " ") + "解析缓存本次不可用，继续使用原读取方式。";
        var result = new DocumentParseCacheState(available && status!.Enabled, status?.Enabled ?? false,
            preference.Enabled, available, available ? status!.Entries : null, available ? status!.RetainedBytes : null,
            status?.CapacityBytes ?? DocumentParseCacheContract.MaximumBytes,
            available ? status!.Hits : null, available ? status!.Misses : null, notice);
        DocumentParseCacheContract.Validate(result);
        return result;
    }

    public DocumentParseCacheState ApplyDocumentParseCachePreference(bool expected)
    {
        var preference = DocumentParseCachePreference.Read(readerDataDirectory);
        if (preference.Enabled is not { } enabled)
            throw new IOException(preference.Notice ?? "本机缓存设置无法读取。");
        if (enabled != expected) throw new InvalidOperationException("缓存设置已变化，请刷新后再操作。");
        SetDocumentParseCacheEnabled(enabled);
        return ReadDocumentParseCacheState();
    }

    public DocumentParseCacheState ClearDocumentParseCacheWithState()
    {
        ClearDocumentParseCache();
        return ReadDocumentParseCacheState();
    }
}
