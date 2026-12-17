using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private sealed record CursorState(long Boundary, string Hash, string Id, string? Text, long? Number,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? AnnotationBoundary = null);

    private static class ResultPageWire
    {
        internal static string QueryFingerprint(PageRequest request)
        {
            var original = Fingerprint(request);
            return request.Sort == "count" || request.Range is { HasHits: true }
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("count-semantics-v4:" + original)))
                : original;
        }

        internal static string CountFingerprint(PageRequest request) =>
            Fingerprint(request with { Sort = "path", Descending = false, PageSize = 100 });

        internal static string EmptyFilterFingerprint(PageRequest request) =>
            Fingerprint(request with { Filter = null, Sort = "path", Descending = false, PageSize = 100 });

        private static string Fingerprint(PageRequest request) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json)));

        internal static CursorState? DecodeCursor(string? text)
        {
            if (text is null) return null;
            // A 32768-character path can expand to six JSON bytes per character, then Base64.
            if (text.Length > MaximumCursorLength) throw new ArgumentException("翻页标识过长。");
            try
            {
                return JsonSerializer.Deserialize<CursorState>(Convert.FromBase64String(text), Protocol.Json)
                    ?? throw new ArgumentException("翻页标识无效。");
            }
            catch (Exception error) when (error is FormatException or JsonException)
            {
                throw new ArgumentException("翻页标识无效。", error);
            }
        }

        internal static long ResolveBoundary(long? requested, CursorState? cursor, long lastSequence)
        {
            var boundary = requested ?? cursor?.Boundary ?? lastSequence;
            if (boundary < 0 || boundary > lastSequence || cursor is not null && cursor.Boundary != boundary)
                throw new ArgumentException("结果范围已变化，请重新读取。");
            return boundary;
        }

        internal static void ValidateContinuation(CursorState? cursor, string sort, string hash)
        {
            if (cursor is null) return;
            var textOrder = sort is "path" or "name" or "type";
            if (cursor.Hash != hash || string.IsNullOrWhiteSpace(cursor.Id) || cursor.Id.Length > 256 ||
                (textOrder ? cursor.Text is null || cursor.Text.Length > 32768 : cursor.Number is null))
                throw new ArgumentException("翻页条件已变化，请重新读取。");
        }

        internal static string EncodeCursor(ResultItem last, PageRequest request, string hash, string? nameKey = null)
        {
            long? number = request.Sort switch
            {
                "size" => last.Size,
                "count" => CountSortKey(last),
                "modified" => last.Modified.UtcTicks,
                "created" => last.CreatedUtc?.UtcTicks ?? -1,
                "accessed" => last.AccessedUtc?.UtcTicks ?? -1,
                "sequence" => last.Sequence,
                _ => null
            };
            var text = request.Sort switch
            {
                "path" => last.Path,
                "name" or "type" => nameKey ?? throw new InvalidDataException("排序位置无效。"),
                _ => null
            };
            var cursor = new CursorState(request.Boundary!.Value, hash, last.Id, text, number, request.AnnotationFilter?.Boundary);
            return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(cursor, Protocol.Json));
        }

        internal static ResultPage BuildPage(List<ResultItem> rows, PageRequest request, string hash, long total,
            SnapshotCounts counts, List<string>? nameKeys = null, bool reserveExactTotal = false)
        {
            var empty = new ResultPage([], request.Boundary!.Value, null, total)
            {
                FoundTotal = counts.Found, UndeterminedTotal = counts.Unknown, AnnotationBoundary = request.AnnotationFilter?.Boundary
            };
            if (rows.Count == 0) return empty;
            int maximum = Math.Min(request.PageSize, rows.Count);
            var sizes = new List<int>(maximum);
            long rowBytes = 0;
            long baseBytes = JsonSerializer.SerializeToUtf8Bytes(reserveExactTotal ? empty with { Total = long.MaxValue } : empty, Protocol.Json).Length;
            for (int i = 0; i < maximum; i++)
            {
                int size = JsonSerializer.SerializeToUtf8Bytes(rows[i], Protocol.Json).Length;
                if (i > 0 && baseBytes + rowBytes + size + i > PagePayloadBudget) break;
                sizes.Add(size);
                rowBytes += size;
            }

            int take = sizes.Count;
            while (take > 0)
            {
                string? cursor = rows.Count > take ? EncodeCursor(rows[take - 1], request, hash, nameKeys?[take - 1]) : null;
                long bytes = baseBytes + rowBytes + take - 1 + (cursor is null ? 0 : JsonSerializer.SerializeToUtf8Bytes(cursor, Protocol.Json).Length - 4);
                if (bytes <= PagePayloadBudget) return empty with { Items = rows.Take(take).ToArray(), NextCursor = cursor };
                rowBytes -= sizes[--take];
            }
            throw new InvalidOperationException("单项结果过大，无法显示。原记录已保留。");
        }
    }
}
