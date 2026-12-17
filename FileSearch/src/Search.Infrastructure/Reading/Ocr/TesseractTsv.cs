using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Search.Contracts;

namespace Search.Infrastructure.Reading.Ocr;

internal sealed record OcrPageGeometry(int Width, int Height);
internal sealed record OcrWord(int Page, int Block, int Paragraph, int Line, int Number,
    int Left, int Top, int Width, int Height, double Confidence, string Text);
internal sealed record OcrRecognizedWords(ReadOnlyCollection<OcrWord> Words)
{
    // Recognition is approximate, including when the engine reports no words.
    internal ReadCoverage Coverage => ReadCoverage.Partial;
}

// Parses the documented TSV interchange only. No process launch, image decoding,
// model discovery, file access or inference that an OCR engine is installed.
internal static class TesseractTsv
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    internal const int MaximumRows = 100000;
    internal const int MaximumWords = 50000;
    internal const int MaximumCharacters = 1000000;
    private const string Header = "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext";

    internal static OcrRecognizedWords Read(ReadOnlyMemory<byte> source, IReadOnlyList<OcrPageGeometry> expectedPages,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length == 0 || source.Length > MaximumBytes || expectedPages is null || expectedPages.Count is < 1 or > 100)
            throw Invalid();
        var pages = expectedPages.ToArray();
        if (pages.Any(page => page is null || page.Width is < 1 or > 8192 || page.Height is < 1 or > 8192 ||
            (long)page.Width * page.Height > 40000000)) throw Invalid();
        string text;
        try { text = new UTF8Encoding(false, true).GetString(source.Span); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("OCR结果不是有效UTF-8。", error); }
        using var input = new StringReader(text);
        if (input.ReadLine() != Header) throw Invalid();
        var words = new List<OcrWord>();
        var rowCount = 0; var characters = 0; var currentPage = 0;
        var current = new int[5];
        var parents = new (int Left, int Top, int Width, int Height)[4];
        string? row;
        while ((row = input.ReadLine()) is not null)
        {
            token.ThrowIfCancellationRequested();
            if (++rowCount > MaximumRows || row.Length > 65536 || row.Length == 0) throw Invalid();
            var columns = row.Split('\t');
            if (columns.Length != 12) throw Invalid();
            var level = Number(columns[0]);
            if (level is < 1 or > 5) throw Invalid();
            var ids = new int[5];
            for (var index = 0; index < ids.Length; index++) ids[index] = Number(columns[index + 1]);
            var left = Number(columns[6]); var top = Number(columns[7]);
            var width = Number(columns[8]); var height = Number(columns[9]);
            if (width < 1 || height < 1 || !double.TryParse(columns[10], NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var confidence) || !double.IsFinite(confidence)) throw Invalid();
            if (level == 1)
            {
                if (ids[0] != currentPage + 1 || ids[0] > pages.Length || left != 0 || top != 0 ||
                    width != pages[ids[0] - 1].Width || height != pages[ids[0] - 1].Height) throw Invalid();
                currentPage = ids[0];
            }
            else
            {
                if (currentPage == 0 || ids[level - 1] != current[level - 1] + 1) throw Invalid();
                for (var index = 0; index < level - 1; index++)
                    if (ids[index] != current[index] || ids[index] <= 0) throw Invalid();
                var parent = parents[level - 2];
                if (left < parent.Left || top < parent.Top || (long)left + width > (long)parent.Left + parent.Width ||
                    (long)top + height > (long)parent.Top + parent.Height) throw Invalid();
            }
            for (var index = level; index < ids.Length; index++) if (ids[index] != 0) throw Invalid();
            for (var index = 0; index < current.Length; index++) current[index] = ids[index];
            if (level < 5)
            {
                if (confidence != -1 || columns[11].Length != 0) throw Invalid();
                parents[level - 1] = (left, top, width, height);
            }
            else
            {
                var word = columns[11];
                if (confidence is < 0 or > 100 || word.Length == 0 || word.Any(char.IsControl) ||
                    !PreviewLayoutContract.WellFormed(word) || words.Count >= MaximumWords || word.Length > MaximumCharacters - characters)
                    throw Invalid();
                characters += word.Length;
                words.Add(new(ids[0], ids[1], ids[2], ids[3], ids[4], left, top, width, height, confidence, word));
            }
        }
        if (currentPage != pages.Length) throw Invalid();
        token.ThrowIfCancellationRequested();
        return new(words.AsReadOnly());
    }

    private static int Number(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
        && number >= 0 ? number : throw Invalid();
    private static InvalidDataException Invalid() => new("OCR结果结构、页身份、位置或容量无法确认，未采用识别文字。");
}
