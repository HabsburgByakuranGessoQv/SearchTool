using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Reading.Filters;

internal sealed record FilterChunkPosition(int Offset, int Length, FilterTextChunk Chunk);
internal sealed record FilterParagraph(ContentRange Range, uint FirstChunk, uint LastChunk);

// Stable body-only projection. First scan and reopen must both use this exact
// format; there is no implicit conversion from the older private worker format.
internal sealed class FilterTextSnapshot
{
    private FilterTextSnapshot(string text, FilterChunkPosition[] positions, FilterParagraph[] paragraphs, FilterContentIdentity identity)
    {
        Text = text; Positions = Array.AsReadOnly(positions); Paragraphs = Array.AsReadOnly(paragraphs);
        Ranges = Array.AsReadOnly(paragraphs.Select(value => value.Range).ToArray()); Identity = identity;
    }
    internal string Text { get; }
    internal ReadOnlyCollection<FilterChunkPosition> Positions { get; }
    internal ReadOnlyCollection<FilterParagraph> Paragraphs { get; }
    internal ReadOnlyCollection<ContentRange> Ranges { get; }
    internal FilterContentIdentity Identity { get; }
    internal const string Reason = "IFilter仅提取明确的正文文字块，未覆盖属性值、链接或嵌入内容；词/句间空格与段间换行为程序依据块边界生成，不能当作原文件字节或页坐标。";

    internal static FilterTextSnapshot Create(FilterWorkerRequest request, FilterWorkerResponse response, CancellationToken token = default)
    {
        FilterWorkerContract.ValidateResponse(request, response);
        // Freeze the caller-owned array before producing either layout or digest.
        var chunks = response.Chunks.ToArray();
        response = response with { Chunks = chunks };
        FilterWorkerContract.ValidateResponse(request, response);
        if (response.SkippedValues) throw new InvalidDataException("正文块之间存在未纳入内容，不能直接拼接。");
        var text = new StringBuilder(); var positions = new List<FilterChunkPosition>(); var paragraphs = new List<FilterParagraph>();
        var start = 0; uint first = 0, last = 0;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        String(digest, "FileSearch.IFilter.BodyLayout.v2");
        Number(digest, request.Format); String(digest, request.Extension.ToLowerInvariant());
        String(digest, request.FilterClass.ToString("N")); String(digest, request.ModuleSha256);
        String(digest, request.Architecture); String(digest, request.SourceSha256); Number(digest, request.SourceBytes);
        Number(digest, chunks.Length);
        foreach (var chunk in chunks)
        {
            token.ThrowIfCancellationRequested();
            Number(digest, chunk.Id); Number(digest, chunk.BreakType); Number(digest, chunk.Locale);
            Number(digest, chunk.SourceId); Number(digest, chunk.SourceStart); Number(digest, chunk.SourceLength);
            String(digest, chunk.Text);
            if (first != 0)
            {
                if (chunk.BreakType >= 3) { FinishParagraph(); first = 0; }
                text.Append(chunk.BreakType switch { 0 => "", 1 or 2 => " ", 3 => "\n", 4 => "\n\n", _ => throw new InvalidDataException() });
            }
            if (first == 0) { first = chunk.Id; start = text.Length; }
            positions.Add(new(text.Length, chunk.Text.Length, chunk)); text.Append(chunk.Text); last = chunk.Id;
        }
        FinishParagraph();
        token.ThrowIfCancellationRequested();
        var identity = new FilterContentIdentity(1, request.Format, request.FilterClass, request.ModuleSha256,
            request.Architecture, request.Extension.ToLowerInvariant(), request.SourceSha256, request.SourceBytes,
            Convert.ToHexString(digest.GetHashAndReset()));
        FilterContentIdentityContract.Validate(identity);
        return new(text.ToString(), positions.ToArray(), paragraphs.ToArray(), identity);

        void FinishParagraph()
        {
            if (first != 0 && text.Length > start) paragraphs.Add(new(new(start, text.Length - start), first, last));
        }
    }

    internal ContentReadSession OpenSession(FilterContentIdentity expected)
    {
        FilterContentIdentityContract.Validate(expected);
        if (Identity != expected) throw new IOException("IFilter模块、来源或文字布局已变化，不能沿用原定位。");
        return new Session(this);
    }
    private string? Describe(long offset)
    {
        foreach (var paragraph in Paragraphs)
            if (offset >= paragraph.Range.Offset && offset < paragraph.Range.Offset + paragraph.Range.Length)
                return string.Create(CultureInfo.InvariantCulture, $"IFilter正文块 {paragraph.FirstChunk}–{paragraph.LastChunk}（段内文字位置，非页码）");
        return offset >= 0 && offset < Text.Length ? "IFilter程序生成段落分隔符" : null;
    }
    private sealed class Session(FilterTextSnapshot snapshot) : ContentReadSession, IFilterContentReadSession
    {
        public FilterContentIdentity FilterIdentity => snapshot.Identity;
        private readonly Reader source = new(snapshot.Text);
        public override TextReader Reader => source;
        public override string Provider => "document:segments-v1";
        public override ReadCoverage Coverage => ReadCoverage.Partial;
        public override string Reason => FilterTextSnapshot.Reason;
        public override string SourceHash => snapshot.Identity.SourceSha256;
        public override IReadOnlyList<ContentRange> MatchRanges => snapshot.Ranges;
        public override bool AlternativeGroupsConfirmed => true;
        public override string? DescribeOffset(long offset) => snapshot.Describe(offset);
        public override ValueTask DisposeAsync() { source.Dispose(); return ValueTask.CompletedTask; }
    }
    private sealed class Reader(string text) : StringReader(text), IImmutableContentReader
    { public string ImmutableContent { get; } = text; }
    private static void Number(IncrementalHash hash, long value)
    { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(bytes, value); hash.AppendData(bytes); }
    private static void String(IncrementalHash hash, string value)
    {
        // Explicit UTF-8 length framing, independent of JSON options and per-read request GUID.
        var bytes = Encoding.UTF8.GetBytes(value); Number(hash, bytes.Length); hash.AppendData(bytes);
    }
}
