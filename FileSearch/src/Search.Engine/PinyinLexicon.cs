using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Search.Engine;

public interface IPinyinReadings
{
    IReadOnlyList<string> GetReadings(Rune character);
}

// Immutable, offline and loaded only when the optional filename feature is used.
public sealed class UnihanPinyinReadings : IPinyinReadings
{
    public const string UnicodeVersion = "17.0.0";
    public const string DataSha256 = "2E6C05D4B88F772027DA2AA284C231B8F371BA85E4063A00C6FC710F9A5123A2";
    public const int EntryCount = 44359;
    private static readonly Lazy<UnihanPinyinReadings> Saved = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    public static IPinyinReadings Instance => Saved.Value;
    private readonly FrozenDictionary<int, IReadOnlyList<string>> readings;
    private UnihanPinyinReadings(Dictionary<int, IReadOnlyList<string>> readings) => this.readings = readings.ToFrozenDictionary();
    public IReadOnlyList<string> GetReadings(Rune character) => readings.GetValueOrDefault(character.Value) ?? Array.Empty<string>();

    private static UnihanPinyinReadings Load()
    {
        using var stream = typeof(UnihanPinyinReadings).Assembly.GetManifestResourceStream("Search.Engine.Pinyin.17.tsv")
            ?? throw new InvalidOperationException("离线拼音字表缺失；普通名称查找不受影响。");
        if (stream.Length is <= 0 or > 2_000_000) throw Invalid();
        var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != DataSha256) throw Invalid();
        var text = new UTF8Encoding(false, true).GetString(bytes);
        var map = new Dictionary<int, IReadOnlyList<string>>(EntryCount); var previous = -1;
        foreach (var line in text.Split('\n'))
        {
            if (line.Length == 0) continue;
            var separator = line.IndexOf('\t');
            if (separator is < 1 or > 6 || !int.TryParse(line.AsSpan(0, separator), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var scalar) || !Rune.IsValid(scalar) || scalar <= previous) throw Invalid();
            var values = line[(separator + 1)..].Split(',');
            if (values.Length is < 1 or > 32 || values.Any(value => value.Length is < 1 or > 8 ||
                value.Any(character => character is < 'a' or > 'z')) ||
                !values.SequenceEqual(values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))) throw Invalid();
            map.Add(scalar, Array.AsReadOnly(values)); previous = scalar;
        }
        if (map.Count != EntryCount) throw Invalid();
        return new(map);
    }
    private static InvalidOperationException Invalid() => new("离线拼音字表身份或格式无效；普通名称查找不受影响。");
}
