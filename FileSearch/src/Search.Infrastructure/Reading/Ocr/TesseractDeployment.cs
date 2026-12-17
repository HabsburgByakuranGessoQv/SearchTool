using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Search.Contracts;

namespace Search.Infrastructure.Reading.Ocr;

internal enum OcrAssetKind { Engine, NativeLibrary, LanguageModel, License }
internal sealed record OcrAsset(string Name, OcrAssetKind Kind, long Bytes, string Sha256, string? Language = null);

// A validated expected manifest is NOT a verified installation or authorization
// to execute it. The future asset publisher must compare this identity with a
// product-pinned release, verify every byte and publish only its private copy.
internal sealed class TesseractDeployment
{
    internal const long MaximumTotalBytes = 512L * 1024 * 1024;
    private TesseractDeployment(string version, OcrAsset[] assets, string fingerprint)
    { Version = version; Assets = Array.AsReadOnly(assets); Fingerprint = fingerprint; }
    internal string Version { get; }
    internal ReadOnlyCollection<OcrAsset> Assets { get; }
    internal string Fingerprint { get; }

    internal static TesseractDeployment Create(string version, IReadOnlyCollection<OcrAsset> source)
    {
        if (version is null || version.Length is < 1 or > 64 ||
            version.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_') ||
            source is null || source.Count is < 3 or > 128) throw Invalid();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var languages = new HashSet<string>(StringComparer.Ordinal);
        var assets = new List<OcrAsset>();
        var engines = 0; var licenses = 0; long total = 0;
        foreach (var asset in source)
        {
            if (asset is null || !Enum.IsDefined(asset.Kind) || asset.Name is null || asset.Name.Length is < 1 or > 96 ||
                !names.Add(asset.Name) || asset.Bytes < 1 || asset.Bytes > MaximumTotalBytes - total || !Hash(asset.Sha256)) throw Invalid();
            total += asset.Bytes;
            switch (asset.Kind)
            {
                case OcrAssetKind.Engine:
                    if (asset.Name != "tesseract.exe" || asset.Language is not null) throw Invalid();
                    engines++; break;
                case OcrAssetKind.NativeLibrary:
                    if (!Leaf(asset.Name) || !asset.Name.EndsWith(".dll", StringComparison.Ordinal) || asset.Language is not null) throw Invalid();
                    break;
                case OcrAssetKind.LanguageModel:
                    if (asset.Language is null || !languages.Add(asset.Language)) throw Invalid();
                    _ = OcrOptions.Copy(new() { Enabled = true, Provider = OcrProviderKind.Tesseract, Languages = [asset.Language] });
                    if (asset.Name != "tessdata/" + asset.Language + ".traineddata" || !Leaf(asset.Language + ".traineddata")) throw Invalid();
                    break;
                case OcrAssetKind.License:
                    if (!Leaf(asset.Name) || !asset.Name.EndsWith(".txt", StringComparison.Ordinal) || asset.Language is not null) throw Invalid();
                    licenses++; break;
            }
            assets.Add(asset with { Sha256 = asset.Sha256.ToUpperInvariant() });
        }
        if (engines != 1 || languages.Count == 0 || licenses == 0) throw Invalid();
        var ordered = assets.OrderBy(asset => asset.Name, StringComparer.Ordinal).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, "FileSearch.TesseractManifest.1"); Append(hash, version);
        foreach (var asset in ordered)
        {
            Append(hash, asset.Name); Append(hash, ((int)asset.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Append(hash, asset.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture)); Append(hash, asset.Sha256);
            Append(hash, asset.Language ?? "");
        }
        return new(version, ordered, Convert.ToHexString(hash.GetHashAndReset()));
    }

    internal static void Append(IncrementalHash hash, string value)
    {
        // NUL cannot occur in validated identifiers; source hashes are hexadecimal.
        hash.AppendData(Encoding.UTF8.GetBytes(value)); hash.AppendData(new byte[] { 0 });
    }
    internal static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static bool Leaf(string value) => !Reserved(value.Split('.')[0]) && !value.StartsWith('.') && !value.Contains("..", StringComparison.Ordinal) &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');
    private static bool Reserved(string value)
    {
        var name = value.ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" || name.Length == 4 &&
            (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) && name[3] is >= '1' and <= '9';
    }
    private static ArgumentException Invalid() => new("OCR预期部署清单无效，不能据此加载引擎或模型。");
}

internal sealed record TesseractInvocation(string RelativeExecutable, ReadOnlyCollection<string> Arguments,
    string RelativeOutput, string Identity);

internal static class TesseractInvocationPlan
{
    // Fixed private-workspace names only; no shell, external config, source path,
    // arbitrary switches, language expression, PATH lookup or PDF input.
    internal static TesseractInvocation Create(TesseractDeployment deployment, OcrOptions options, string sourceHash,
        OcrPageGeometry page)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        var selected = OcrOptions.Copy(options);
        if (!selected.Enabled || selected.Provider != OcrProviderKind.Tesseract || !TesseractDeployment.Hash(sourceHash) ||
            page is null || page.Width is < 1 or > 8192 || page.Height is < 1 or > 8192 || (long)page.Width * page.Height > 40000000)
            throw new ArgumentException("OCR调用条件或输入身份无法确认。");
        OcrOptions.RequireAvailable(selected, deployment.Assets.Where(asset => asset.Kind == OcrAssetKind.LanguageModel)
            .Select(asset => asset.Language!).ToArray());
        string[] arguments = ["input.png", "recognition", "--tessdata-dir", "assets/tessdata", "-l",
            string.Join('+', selected.Languages), "--oem", "1", "--psm", "3", "-c", "tessedit_create_tsv=1"];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        TesseractDeployment.Append(hash, "FileSearch.TesseractInvocation.1");
        TesseractDeployment.Append(hash, deployment.Fingerprint); TesseractDeployment.Append(hash, sourceHash.ToUpperInvariant());
        TesseractDeployment.Append(hash, page.Width.ToString(System.Globalization.CultureInfo.InvariantCulture));
        TesseractDeployment.Append(hash, page.Height.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var argument in arguments) TesseractDeployment.Append(hash, argument);
        return new("assets/tesseract.exe", Array.AsReadOnly(arguments), "recognition.tsv", Convert.ToHexString(hash.GetHashAndReset()));
    }
}
