using System.Text;

namespace Search.Application;

/// <summary>
/// Captures one bounded in-memory source for all legacy row batches. It does not own
/// the reader. A null result means the source was incomplete or exceeded the limit.
/// The caller must not treat that outcome as an empty or complete document.
/// </summary>
internal static class LegacyTextSnapshot
{
    internal static async Task<string?> CaptureAsync(TextReader reader, Func<bool> sourceIsComplete,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIsComplete);
        var captured = await CapturePrefixAsync(reader, cancellationToken).ConfigureAwait(false);
        if (!captured.AtEnd) return null;
        var complete = sourceIsComplete();
        cancellationToken.ThrowIfCancellationRequested();
        return complete ? captured.Text : null;
    }

    // Capture one extra character to distinguish an exact-boundary document from an
    // oversized one. The prefix can be replayed without re-opening or re-reading a source.
    internal static async Task<(string Text, bool AtEnd)> CapturePrefixAsync(TextReader reader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        var text = new StringBuilder();
        var buffer = new char[8192];
        try
        {
            while (true)
            {
                var remaining = LegacyRowBatchMatcher.MaximumSnapshotCharacters - text.Length;
                var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)),
                    cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0) return (text.ToString(), true);
                text.Append(buffer, 0, read);
                if (read > remaining) return (text.ToString(), false);
            }
        }
        finally { Array.Clear(buffer); }
    }
}
