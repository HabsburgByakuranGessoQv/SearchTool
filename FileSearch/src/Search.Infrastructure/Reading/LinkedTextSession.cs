using System.Text;
using Search.Application;
using Search.Contracts;
using Search.Engine;
using Search.Infrastructure.Discovery;

namespace Search.Infrastructure.Reading;

/// <summary>Isolated explicit-Unicode decoder; never reopens the alias via ordinary path APIs.</summary>
internal sealed class LinkedTextSession : ContentReadSession, ILinkedContentReadSession
{
    private readonly StringReader reader;
    private readonly TextReadOptions options;
    public LinkedFileSource LinkedSource { get; }
    public LinkedContentMetadata? LinkedMetadata { get; }
    private LinkedTextSession(string text, LinkedFileSource source, TextReadOptions options, LinkedContentMetadata? metadata)
    { reader = new(text); LinkedSource = source; this.options = options; LinkedMetadata = metadata; }

    internal static void ValidateOptions(TextReadOptions options)
    {
        if (options.Encoding is not (TextFileEncoding.Utf8 or TextFileEncoding.Utf16LittleEndian or
            TextFileEncoding.Utf16BigEndian or TextFileEncoding.Utf32LittleEndian or TextFileEncoding.Utf32BigEndian) ||
            !Enum.IsDefined(options.LineEndings) || options.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText ||
            options.FilterReaders is not null || options.ExpectedFilter is not null ||
            options.ConverterReaders is not null || options.ExpectedConverter is not null)
            throw new NotSupportedException("链接文字读取当前仅支持明确Unicode编码，不支持自动猜测、转换器或其他来源混用。");
    }

    // Consumes the completed byte owner on success and failure. Only the decoded text survives.
    internal static LinkedTextSession Take(ReparseCompletedRead completed, TextReadOptions options, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(completed);
        using (completed)
        {
            ValidateOptions(options); token.ThrowIfCancellationRequested();
            var encoding = options.Encoding switch
            {
                TextFileEncoding.Utf8 => (Encoding)new UTF8Encoding(false, true),
                TextFileEncoding.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
                TextFileEncoding.Utf16BigEndian => new UnicodeEncoding(true, false, true),
                TextFileEncoding.Utf32LittleEndian => new UTF32Encoding(false, false, true),
                TextFileEncoding.Utf32BigEndian => new UTF32Encoding(true, false, true),
                _ => throw new NotSupportedException()
            };
            var bytes = completed.Bytes.Span;
            var mark = Mark(bytes);
            if (mark.Page != 0 && mark.Page != encoding.CodePage)
                throw new InvalidDataException("链接文件编码标记与明确选择不符，未替换或猜测编码。");
            string text;
            try { text = encoding.GetString(bytes[mark.Length..]); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("链接文件不能按所选编码完整解码。", error); }
            if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                throw new InvalidDataException("链接内容含二进制控制字符，未作为完整文字来源。");
            token.ThrowIfCancellationRequested();
            return new(text, completed.Source, options, completed.Metadata);
        }
    }

    private static (int Page, int Length) Mark(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 })) return (12000, 4);
        if (bytes.StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) return (12001, 4);
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return (65001, 3);
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe })) return (1200, 2);
        if (bytes.StartsWith(new byte[] { 0xfe, 0xff })) return (1201, 2);
        return default;
    }

    public override TextReader Reader => reader;
    public override string Provider => "text";
    public override ReadCoverage Coverage => ReadCoverage.Complete;
    public override string? Reason => null;
    public override string SourceHash => LinkedSource.SourceSha256;
    public override TextLineBreaks LineBreaks => options.LineBreaks;
    public override ValueTask DisposeAsync() { reader.Dispose(); return ValueTask.CompletedTask; }
}
