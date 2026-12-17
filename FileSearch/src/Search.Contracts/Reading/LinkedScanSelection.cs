using System.Text.Json.Serialization;

namespace Search.Contracts;

/// <summary>Separate versioned intent. Saved intent is not current permission to follow links.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinkedScanSelection(
    [property: JsonRequired] int Format,
    [property: JsonRequired] string[] ScopeRoots,
    [property: JsonRequired] long MaximumReadBytes,
    [property: JsonRequired] int MaximumReadCalls,
    [property: JsonRequired] int MaximumSessions,
    [property: JsonRequired] int MaximumBufferedBytes,
    [property: JsonRequired] int WorkerTimeoutSeconds);

public static class LinkedScanSelectionContract
{
    public static bool Available => false;
    public static bool HasDriveRoot(LinkedScanSelection? selection) =>
        selection?.ScopeRoots is { } roots && roots.Any(LinkedFileSourceContract.IsDriveRoot);

    public static bool Same(LinkedScanSelection? left, LinkedScanSelection? right)
    {
        if (left is null || right is null) return left is null && right is null;
        var first = Copy(left); var second = Copy(right);
        return first.Format == second.Format && first.ScopeRoots.SequenceEqual(second.ScopeRoots, StringComparer.Ordinal) &&
            first.MaximumReadBytes == second.MaximumReadBytes && first.MaximumReadCalls == second.MaximumReadCalls &&
            first.MaximumSessions == second.MaximumSessions && first.MaximumBufferedBytes == second.MaximumBufferedBytes &&
            first.WorkerTimeoutSeconds == second.WorkerTimeoutSeconds;
    }

    public static void ValidateScope(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.LinkedScan is { } selection) ValidateRequest(request, selection);
    }

    public static void RequireAvailable(ScanRequest request)
    {
        ValidateScope(request);
        if (request.LinkedScan is not null && !Available)
            throw new NotSupportedException("链接扫描尚未闭合及统一验收，不能启动或恢复执行。");
    }

    public static LinkedScanSelection Copy(LinkedScanSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.Format != 1 || selection.ScopeRoots is not { Length: > 0 and <= 64 } ||
            selection.MaximumReadBytes is < 1 or > 16L * 1024 * 1024 * 1024 ||
            selection.MaximumReadCalls is < 1 or > 1048576 || selection.MaximumSessions is < 1 or > 32768 ||
            selection.MaximumBufferedBytes is < 1 or > 16 * 1024 * 1024 || selection.WorkerTimeoutSeconds is < 1 or > 120)
            throw new ArgumentException("链接扫描范围、版本或资源预算无效。");
        var roots = selection.ScopeRoots.ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            LinkedFileSourceContract.ValidateScopePath(root);
            if (!seen.Add(root)) throw new ArgumentException("链接扫描范围不能重复。");
        }
        return selection with { ScopeRoots = roots };
    }

    public static void ValidateRequest(ScanRequest request, LinkedScanSelection selection)
    {
        ArgumentNullException.ThrowIfNull(request);
        var copy = Copy(selection);
        if (request.Roots is null || !request.Roots.SequenceEqual(copy.ScopeRoots, StringComparer.Ordinal) ||
            request.ResultScope is not null || request.SearchArchives || request.SearchMailAttachments ||
            request.Target != SearchTarget.Files || request.ProcessingStrategy == SearchProcessingStrategy.Deferred ||
            request.DeferMatchCounts || request.FilterReaders is not null || request.ConverterReaders is not null ||
            request.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText ||
            request.TextEncoding is not (TextFileEncoding.Utf8 or TextFileEncoding.Utf16LittleEndian or
                TextFileEncoding.Utf16BigEndian or TextFileEncoding.Utf32LittleEndian or TextFileEncoding.Utf32BigEndian) ||
            request.Content?.Type == ConditionType.FileHash || request.SelectedRules is null ||
            request.SelectedRules.Any(rule => rule is null || rule.Condition is null || rule.Condition.Type == ConditionType.FileHash))
            throw new ArgumentException("链接扫描仅支持固定显式范围与明确Unicode编码的普通文件完整检查，不能混入其他来源或按需检查。");
    }
}
