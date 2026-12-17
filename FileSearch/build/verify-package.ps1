#Requires -Version 7.0
param([Parameter(Mandatory=$true)][string]$PackageDirectory,[ValidateSet(1,2)][int]$PortableLayout=1)
$ErrorActionPreference = 'Stop'
$rootItem = Get-Item -LiteralPath $PackageDirectory -Force
if (!$rootItem.PSIsContainer) { throw 'Package root must be an ordinary directory.' }
for ($item = $rootItem; $null -ne $item; $item = $item.Parent) {
    if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Package path must not pass through a link.' }
}
$root = $rootItem.FullName
$manifestName = if ($PortableLayout -eq 2) { 'Resources\file-manifest.json' } else { 'file-manifest.json' }
if ($PortableLayout -eq 2) {
    $allowed = @('SearchTool.exe','使用说明.txt','Resources','cli','mcp')
    $roots = @(Get-ChildItem -LiteralPath $root -Force)
    if ($roots.Count -ne $allowed.Count -or @($roots | Where-Object {
        $_.Name -cnotin $allowed -or $_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)
    }).Count) { throw 'Unexpected portable package root.' }
}
$manifestPath = Join-Path $root $manifestName
$manifestItem = Get-Item -LiteralPath $manifestPath -Force
if ($manifestItem.PSIsContainer -or $manifestItem.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Package manifest must be an ordinary file.' }
$manifest = @(Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json)
$entries = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $manifest) {
    $path = [string]$entry.path
    if (!$path -or [IO.Path]::IsPathRooted($path) -or $path.Split([char[]]'\/').Where({ !$_ -or $_ -eq '.' -or $_ -eq '..' }).Count -gt 0) {
        throw "Invalid package manifest path: $path"
    }
    $path = $path.Replace('/', '\')
    if ($path -match '[:\x00-\x1F]|[. ](\\|$)' -or $path -eq $manifestName -or $entries.ContainsKey($path)) { throw "Invalid, duplicate or self-referential package entry: $path" }
    $entries.Add($path, $entry)
}
if ($PortableLayout -eq 2) {
    foreach ($required in 'SearchTool.exe','使用说明.txt','cli\Search.Cli.exe','mcp\Search.Mcp.exe',
        'Resources\layout.json','Resources\program.tar.xz','Resources\bootstrap\xzdec.exe','Resources\desktop.xz') {
        if (!$entries.ContainsKey($required)) { throw "Missing required portable file: $required" }
    }
    if ($entries.ContainsKey('Resources\preview.exe')) { throw 'Mixed desktop payloads.' }
}
$items = @(Get-ChildItem -LiteralPath $root -Recurse -Force)
if (@($items | Where-Object { $_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) }).Count -gt 0) { throw 'Package contains a linked item.' }
$files = @($items | Where-Object { !$_.PSIsContainer -and ![StringComparer]::Ordinal.Equals($_.FullName, $manifestPath) })
if ($files.Count -ne $entries.Count) { throw 'Package file count differs from its manifest.' }
foreach ($file in $files) {
    $path = [IO.Path]::GetRelativePath($root, $file.FullName)
    if (!$entries.ContainsKey($path)) { throw "Package file is not listed: $path" }
    $entry = $entries[$path]
    if (![StringComparer]::Ordinal.Equals(([string]$entry.path).Replace('/', '\'), $path)) { throw "Package path casing differs: $path" }
    if ($file.Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $entry.sha256) {
        throw "Package file differs from its manifest: $path"
    }
}
Write-Output "Package manifest verified: $($files.Count) files."
