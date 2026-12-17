using System.Security.Cryptography;
using System.Text;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Reading.Converters;

// The output is one continuous converter-defined text range, not original pages,
// bytes or proof that every source component was extracted.
internal sealed class ConverterTextSnapshot
{
    private readonly string text;
    internal ConverterContentIdentity Identity { get; }
    private ConverterTextSnapshot(string text, ConverterContentIdentity identity) { this.text = text; Identity = identity; }
    internal static ConverterTextSnapshot Create(ExternalConverterOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ConverterContentIdentityContract.Validate(output.Identity);
        if (output.Text is null || output.Text.Length > ExternalConverterContract.MaximumOutputBytes)
            throw new InvalidDataException("转换器文字快照大小无效。");
        var bytes = new UTF8Encoding(false, true).GetBytes(output.Text);
        if (bytes.Length > ExternalConverterContract.MaximumOutputBytes || output.Text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new InvalidDataException("转换器文字快照超限或包含二进制控制字符。");
        var plain = Convert.ToHexString(SHA256.HashData(bytes));
        if (plain != output.OutputSha256)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(new byte[] { 0xef, 0xbb, 0xbf }); hash.AppendData(bytes);
            if (bytes.Length > ExternalConverterContract.MaximumOutputBytes - 3 ||
                Convert.ToHexString(hash.GetHashAndReset()) != output.OutputSha256)
                throw new InvalidDataException("转换器文字与原始输出摘要不一致。");
        }
        return new(output.Text, output.Identity);
    }
    internal ContentReadSession OpenSession(ConverterContentIdentity expected)
    {
        ConverterContentIdentityContract.Validate(expected);
        if (Identity != expected) throw new IOException("转换器来源、计划或输出变化，未重用旧布局。");
        return new Session(this);
    }
    private sealed class Session(ConverterTextSnapshot snapshot) : ContentReadSession, IConverterContentReadSession
    {
        private readonly Reader source = new(snapshot.text);
        private readonly IReadOnlyList<ContentRange> ranges = Array.AsReadOnly(
            snapshot.text.Length == 0 ? Array.Empty<ContentRange>() : new[] { new ContentRange(0, snapshot.text.Length) });
        public ConverterContentIdentity ConverterIdentity => snapshot.Identity;
        public override TextReader Reader => source;
        public override string Provider => "document:segments-v1";
        public override ReadCoverage Coverage => ReadCoverage.Partial;
        public override string Reason => "外部转换器UTF-8文字；不证明原文件全部内容已提取，否定与完整次数不能据此确认。";
        public override string SourceHash => snapshot.Identity.SourceSha256;
        public override IReadOnlyList<ContentRange> MatchRanges => ranges;
        public override bool AlternativeGroupsConfirmed => true;
        public override string? DescribeOffset(long offset) => offset >= 0 && offset < snapshot.text.Length
            ? "外部转换器输出文字（不是原文件页码或字节位置）" : null;
        public override ValueTask DisposeAsync() { source.Dispose(); return ValueTask.CompletedTask; }
    }
    private sealed class Reader(string text) : StringReader(text), IImmutableContentReader
    { public string ImmutableContent { get; } = text; }
}
