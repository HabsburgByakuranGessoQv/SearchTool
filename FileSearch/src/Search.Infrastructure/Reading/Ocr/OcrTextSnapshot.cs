using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Reading.Ocr;

internal sealed record OcrWordPosition(int Offset, int Length, OcrWord Word);

// Deterministic recognition-text projection, not evidence that the source was
// actually recognized by a trusted process. Only the TSV parser constructs words.
internal sealed class OcrTextSnapshot
{
    internal const int MaximumTextCharacters = TesseractTsv.MaximumCharacters + 3 * TesseractTsv.MaximumWords;
    private OcrTextSnapshot(string text, ContentRange[] ranges, OcrWordPosition[] words, string outputHash)
    { Text = text; Ranges = Array.AsReadOnly(ranges); Words = Array.AsReadOnly(words); OutputSha256 = outputHash; }
    internal string Text { get; }
    internal ReadOnlyCollection<ContentRange> Ranges { get; }
    internal ReadOnlyCollection<OcrWordPosition> Words { get; }
    internal string OutputSha256 { get; }
    internal ReadCoverage Coverage => ReadCoverage.Partial;
    internal const string PartialReason = "OCR识别可能遗漏或误认；词间空格和行间换行由程序生成，置信度不是准确率。空结果也不能证明图像没有文字。";

    internal static OcrTextSnapshot Read(ReadOnlyMemory<byte> tsv, IReadOnlyList<OcrPageGeometry> pages, CancellationToken token = default)
    {
        // Freeze caller-owned output before validation and hashing; the same bytes
        // determine text, geometry and identity even if a caller reuses its buffer.
        if (tsv.Length is < 1 or > TesseractTsv.MaximumBytes) throw new InvalidDataException("OCR输出大小无效。");
        token.ThrowIfCancellationRequested();
        var bytes = tsv.ToArray();
        var parsed = TesseractTsv.Read(bytes, pages, token);
        var text = new StringBuilder(); var ranges = new List<ContentRange>(); var words = new List<OcrWordPosition>();
        OcrWord? previous = null; var rangeStart = 0;
        foreach (var word in parsed.Words)
        {
            token.ThrowIfCancellationRequested();
            if (previous is not null)
            {
                if (previous.Page != word.Page || previous.Block != word.Block || previous.Paragraph != word.Paragraph)
                {
                    ranges.Add(new(rangeStart, text.Length - rangeStart));
                    text.Append("\n\n"); rangeStart = text.Length;
                }
                else text.Append(previous.Line == word.Line ? ' ' : '\n');
            }
            if (word.Text.Length > MaximumTextCharacters - text.Length) throw new InvalidDataException("OCR文字快照超出容量。");
            words.Add(new(text.Length, word.Text.Length, word)); text.Append(word.Text); previous = word;
        }
        if (previous is not null) ranges.Add(new(rangeStart, text.Length - rangeStart));
        token.ThrowIfCancellationRequested();
        return new(text.ToString(), ranges.ToArray(), words.ToArray(), Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal string? DescribeOffset(long offset)
    {
        if (offset < 0 || offset >= Text.Length) return null;
        var low = 0; var high = Words.Count - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2; var position = Words[middle];
            if (offset < position.Offset) high = middle - 1;
            else if (offset >= (long)position.Offset + position.Length) low = middle + 1;
            else
            {
                var word = position.Word;
                return string.Create(CultureInfo.InvariantCulture,
                    $"第 {word.Page} 页，OCR块 {word.Block}，段 {word.Paragraph}，行 {word.Line}，词 {word.Number}，词内字符 {offset - position.Offset + 1}；图像区域 ({word.Left},{word.Top},{word.Width},{word.Height})，置信度 {word.Confidence:0.##}（非准确率）");
            }
        }
        return "OCR文字排版分隔符（程序生成，无独立图像坐标）";
    }

    // Useful for the common matcher/preview pipeline without manufacturing source
    // proof. The future supervised reader must bind original-source and invocation
    // identities separately; this unbound session cannot certify either one.
    internal ContentReadSession OpenUnboundSession() => new Session(this);
    private sealed class Session(OcrTextSnapshot snapshot) : ContentReadSession
    {
        private readonly SnapshotReader reader = new(snapshot.Text);
        public override TextReader Reader => reader;
        public override string Provider => "ocr:tsv-text-v1:unbound";
        public override ReadCoverage Coverage => ReadCoverage.Partial;
        public override string Reason => PartialReason + " 此快照尚未绑定原文件和受监督引擎执行。";
        public override string? SourceHash => null;
        public override PreviewContentStatus? ContentStatus => PreviewContentStatus.Unavailable;
        public override IReadOnlyList<ContentRange> MatchRanges => snapshot.Ranges;
        public override string? DescribeOffset(long offset) => snapshot.DescribeOffset(offset);
        public override ValueTask DisposeAsync() { reader.Dispose(); return ValueTask.CompletedTask; }
    }
    private sealed class SnapshotReader(string text) : StringReader(text), IImmutableContentReader
    { public string ImmutableContent { get; } = text; }
}
