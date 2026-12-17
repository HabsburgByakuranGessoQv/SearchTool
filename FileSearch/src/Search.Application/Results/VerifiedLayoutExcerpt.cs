using System.Text;
using Search.Contracts;

namespace Search.Application;

internal sealed class PreviewLayoutChangedException : IOException { }

// Collect only one bounded excerpt while hashing the entire exact extraction.
internal static class VerifiedLayoutExcerpt
{
    internal sealed record Excerpt(string Text, long Offset, bool HasMore, string LayoutHash);

    internal static async Task<Excerpt> ReadAsync(ContentReadSession session, PreviewRequest request,
        HitNavigationRequest identity, ScanRequest frozen, CancellationToken token, string? expectedIntrinsic = null,
        bool requireUngrouped = false)
    {
        PreviewLayoutContract.Validate(request);
        if (request.ExpectedLayoutHash is null) throw new ArgumentException("缺少读取布局。");
        if (session.MatchRanges.Count > 10000) throw new InvalidDataException("读取布局范围过多。");
        var ranges = session.MatchRanges.ToArray();
        using var reader = new NavigationLayoutReader(session.Reader);
        var buffer = new char[8192];
        var selected = new StringBuilder(request.Characters + 2);
        var captureStart = request.FindLayout && request.Offset > 0 ? request.Offset - 1 : request.Offset;
        var limit = request.Offset + request.Characters + 1;
        long total = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            token.ThrowIfCancellationRequested();
            var from = (int)Math.Clamp(captureStart - total, 0, read);
            var to = (int)Math.Clamp(limit - total, 0, read);
            if (to > from) selected.Append(buffer, from, to - from);
            total = checked(total + read);
        }
        token.ThrowIfCancellationRequested();
        var digestIdentity = new LayoutDigestIdentity(identity.JobId, identity.ItemId, identity.Sequence, frozen, identity.RuleId)
            { CurrentSource = request.CurrentSource, CurrentRules = request.CurrentRules };
        var hash = reader.Finish(session, ranges, digestIdentity, token);
        if (!string.Equals(hash, request.ExpectedLayoutHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new PreviewLayoutChangedException();
        }
        if (expectedIntrinsic is not null && (requireUngrouped && session.AlternativeGroups.Count != 0 ||
            !string.Equals(reader.IntrinsicHash, expectedIntrinsic, StringComparison.OrdinalIgnoreCase)))
            throw new PreviewLayoutChangedException();
        if (request.Offset > total) throw new ArgumentException("预览位置已失效，请重新查看。");
        var begin = (int)(request.Offset - captureStart);
        var actualOffset = request.Offset;
        if (selected.Length > begin && char.IsLowSurrogate(selected[begin]))
        {
            if (!request.FindLayout || begin == 0 || !char.IsHighSurrogate(selected[begin - 1]))
                throw new ArgumentException("预览位置位于字符内部，请重新查看。");
            begin--; actualOffset--;
        }
        var length = Math.Min(selected.Length - begin, request.Characters);
        if (length > 0 && char.IsHighSurrogate(selected[begin + length - 1]))
        {
            if (begin + length == selected.Length || !char.IsLowSurrogate(selected[begin + length]))
                throw new InvalidDataException("预览内容包含无法显示的字符。");
            length--;
        }
        var text = selected.ToString(begin, length);
        if (!PreviewLayoutContract.WellFormed(text)) throw new InvalidDataException("预览内容包含无法显示的字符。");
        token.ThrowIfCancellationRequested();
        return new(text, actualOffset, total > actualOffset + length, hash);
    }
}
