#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$UnihanArchive,
    [Parameter(Mandatory)][string]$UnicodeLicense,
    [Parameter(Mandatory)][string]$OutputDirectory
)
# Offline data preparation only. No runtime download, dependency upgrade, or product test.
$ErrorActionPreference = 'Stop'
$archiveHash = 'F7A48B2B545ACFAA77B2D607AE28747404CE02BAEFEE16396C5D2D7A8EF34B5E'
$licenseHash = 'E7A93B009565CFCE55919A381437AC4DB883E9DA2126FA28B91D12732BC53D96'
if ((Get-FileHash -LiteralPath $UnihanArchive -Algorithm SHA256).Hash -ne $archiveHash) { throw 'Unicode 17 archive identity mismatch.' }
if ((Get-FileHash -LiteralPath $UnicodeLicense -Algorithm SHA256).Hash -ne $licenseHash) { throw 'Unicode license identity mismatch.' }
$destination = [IO.Path]::GetFullPath($OutputDirectory)
$names = @('pinyin-unihan-17.tsv', 'pinyin-unihan-17.json', 'UNICODE-PINYIN-LICENSE.txt')
foreach ($name in $names) {
    if (Test-Path -LiteralPath (Join-Path $destination $name)) { throw "Output exists; inspect before another preparation: $name" }
}
$archive = [IO.Compression.ZipFile]::OpenRead([IO.Path]::GetFullPath($UnihanArchive))
try {
    $entry = $archive.GetEntry('Unihan_Readings.txt')
    if ($null -eq $entry -or $entry.Length -gt 12MB) { throw 'Unexpected Unihan readings input.' }
    $input = [IO.StreamReader]::new($entry.Open(), [Text.UTF8Encoding]::new($false, $true))
    try { $readings = $input.ReadToEnd() } finally { $input.Dispose() }
} finally { $archive.Dispose() }
if (-not $readings.Contains('# Unicode Version 17.0.0')) { throw 'Wrong Unihan version.' }
$map = [Collections.Generic.SortedDictionary[int,Collections.Generic.SortedSet[string]]]::new()
$skipped = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
function Normalize-Syllable([string]$value) {
    $value = $value.Normalize([Text.NormalizationForm]::FormD).ToLowerInvariant()
    $builder = [Text.StringBuilder]::new()
    foreach ($ch in $value.ToCharArray()) {
        if ([int]$ch -eq 0x308 -and $builder.Length -gt 0 -and $builder[$builder.Length - 1] -eq 'u') {
            $builder[$builder.Length - 1] = 'v'; continue
        }
        if ([char]::GetUnicodeCategory($ch) -in @([Globalization.UnicodeCategory]::NonSpacingMark,
            [Globalization.UnicodeCategory]::SpacingCombiningMark, [Globalization.UnicodeCategory]::EnclosingMark)) { continue }
        [void]$builder.Append($ch)
    }
    return $builder.ToString()
}
$fields = @('kMandarin', 'kHanyuPinyin', 'kXHC1983', 'kHanyuPinlu')
foreach ($line in $readings.Split([char]10)) {
    if (-not $line.StartsWith('U+', [StringComparison]::Ordinal)) { continue }
    $parts = $line.TrimEnd([char]13).Split([char]9, 3)
    if ($parts.Length -ne 3 -or $parts[1] -notin $fields) { continue }
    $scalar = [Convert]::ToInt32($parts[0].Substring(2), 16)
    $raw = if ($parts[1] -eq 'kMandarin') { $parts[2] -split '\s+' }
        elseif ($parts[1] -eq 'kHanyuPinlu') { [regex]::Matches($parts[2], '([^\s()]+)\([0-9]+\)') | ForEach-Object {$_.Groups[1].Value} }
        else { ($parts[2] -split '\s+' | ForEach-Object { ($_ -split ':', 2)[1] }) -split ',' }
    foreach ($value in $raw) {
        $normalized = Normalize-Syllable $value
        if ($normalized -cnotmatch '^[a-z]{1,8}$') { [void]$skipped.Add($value); continue }
        if (-not $map.ContainsKey($scalar)) { $map.Add($scalar, [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)) }
        [void]$map[$scalar].Add($normalized)
    }
}
if ($map.Count -lt 40000 -or $map.Count -gt 100000) { throw 'Unexpected reading coverage.' }
$body = [Text.StringBuilder]::new()
$maximum = 0; $polyphonic = 0; $supplementary = 0
foreach ($pair in $map.GetEnumerator()) {
    $maximum = [Math]::Max($maximum, $pair.Value.Count)
    if ($pair.Value.Count -gt 1) { $polyphonic++ }
    if ($pair.Key -gt 0xFFFF) { $supplementary++ }
    [void]$body.Append($pair.Key.ToString('X')).Append([char]9).Append([string]::Join(',', $pair.Value)).Append([char]10)
}
if ($maximum -gt 32) { throw 'Reading alternatives exceed the planned bound.' }
$encoding = [Text.UTF8Encoding]::new($false, $true)
$bytes = $encoding.GetBytes($body.ToString())
$dataHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
$metadata = [ordered]@{
    format = 1; unicodeVersion = '17.0.0'; source = 'https://www.unicode.org/Public/17.0.0/ucd/Unihan.zip'
    archiveSha256 = $archiveHash; readingsSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($encoding.GetBytes($readings)))
    fields = $fields; normalization = 'Remove tone marks; preserve u-diaeresis as v; ordinal unique readings per Unicode scalar.'
    dataSha256 = $dataHash; entries = $map.Count; polyphonicEntries = $polyphonic
    supplementaryEntries = $supplementary; maximumAlternatives = $maximum; skippedReadings = @($skipped)
    license = 'Unicode-3.0'; licenseSource = 'https://www.unicode.org/license.txt'; licenseSha256 = $licenseHash
    behavior = 'Character-level reading alternatives, not contextual pronunciation prediction. Unknown scalars remain unmatched.'
}
[IO.Directory]::CreateDirectory($destination) | Out-Null
function Write-New([string]$name, [byte[]]$content) {
    $stream = [IO.File]::Open((Join-Path $destination $name), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($content); $stream.Flush($true) } finally { $stream.Dispose() }
}
Write-New $names[0] $bytes
Write-New $names[1] ($encoding.GetBytes(($metadata | ConvertTo-Json -Depth 5) + "`n"))
Write-New $names[2] ([IO.File]::ReadAllBytes([IO.Path]::GetFullPath($UnicodeLicense)))
$metadata | ConvertTo-Json -Depth 5
