#Requires -Version 7.0
# Build a preparation or explicitly preview-bound executable with an independently specified release
# identity. Do not source the expected digests from the adjacent manifest.
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-F]{64}$')][string]$LayoutSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-F]{64}$')][string]$ImageSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-F]{64}$')][string]$DecoderSha256,
    [ValidatePattern('^[0-9A-F]{64}$')][string]$PreviewExeSha256,
    [switch]$ProductionData,
    [switch]$GuiLauncher,
    [ValidatePattern('^[0-9A-F]{64}$')][string]$CommandLauncherSha256,
    [string]$IconResource,
    [ValidateSet(1,2)][int]$PortableLayout=1,
    [ValidatePattern('^[0-9A-F]{64}$')][string]$DesktopXzSha256,
    [ValidateRange(1,67108864)][long]$DesktopXzBytes,
    [ValidateRange(1,67108864)][long]$DesktopPeBytes
)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$work=(Resolve-Path (Join-Path (Split-Path -Parent $repo) '_local/SearchTool/build')).Path
$Package=(Resolve-Path -LiteralPath $Package).Path
$Output=[IO.Path]::GetFullPath($Output)
if(!$Package.StartsWith($work+'\',[StringComparison]::OrdinalIgnoreCase) -or
    !$Output.StartsWith($work+'\',[StringComparison]::OrdinalIgnoreCase) -or
    (Test-Path -LiteralPath $Output)){throw 'Use an existing package and a new output path under the build directory'}
function Hash($p){(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash}
$expected=[ordered]@{'layout.json'=$LayoutSha256;'program.tar.xz'=$ImageSha256;'bootstrap/xzdec.exe'=$DecoderSha256}
if($ProductionData -and !$PreviewExeSha256){throw 'Production data requires a bound desktop executable'}
if(($GuiLauncher -and !$ProductionData) -or ($CommandLauncherSha256 -and !$GuiLauncher)){
    throw 'The split launcher requires a production desktop and binds any command digest only into the GUI entry.'
}
if ($IconResource) { $IconResource = (Resolve-Path -LiteralPath $IconResource).Path }
$resources=$Package
if ($PortableLayout -eq 2) {
    if (!$ProductionData -or !$DesktopPeBytes -or !$DesktopXzBytes -or !$DesktopXzSha256) {
        throw 'Layout 2 requires a complete production desktop binding.'
    }
    $resources=Join-Path $Package 'Resources'
    if ((Test-Path -LiteralPath (Join-Path $Package 'preview.exe')) -or
        (Get-Item -LiteralPath (Join-Path $resources 'desktop.xz') -Force).Length -ne $DesktopXzBytes) {
        throw 'Unexpected desktop source or compressed length.'
    }
    $expected['desktop.xz']=$DesktopXzSha256
} elseif ($DesktopXzSha256 -or $DesktopXzBytes -or $DesktopPeBytes) {
    throw 'Layout 1 cannot bind a compressed desktop.'
} elseif ($PreviewExeSha256) {$expected['preview.exe']=$PreviewExeSha256}
foreach($key in $expected.Keys){
    $path=Join-Path $resources $key
    if((Hash $path) -cne $expected[$key]){throw ('Frozen input differs: '+$key)}
}
[IO.Directory]::CreateDirectory($Output)|Out-Null
$tools=Join-Path (Split-Path -Parent $repo) '_local/SearchTool/tools/rust-ui-lab'
$cargo=Join-Path $tools 'toolchain/bin/cargo.exe'
$saved=@{}
foreach($name in @('RUSTC','CARGO_HOME','CARGO_NET_OFFLINE','CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER',
    'RUSTFLAGS','CARGO_TARGET_DIR','SEARCHTOOL_RELEASE_ANCHOR','SEARCHTOOL_RELEASE_TEST_PACKAGE',
    'SEARCHTOOL_PREVIEW_EXE_SHA256','SEARCHTOOL_PRODUCTION_DATA','SEARCHTOOL_GUI_LAUNCHER',
    'SEARCHTOOL_COMMAND_LAUNCHER_SHA256','SEARCHTOOL_RELEASE_ICON_RESOURCE','SEARCHTOOL_PORTABLE_LAYOUT',
    'SEARCHTOOL_DESKTOP_XZ_SHA256','SEARCHTOOL_DESKTOP_XZ_BYTES','SEARCHTOOL_DESKTOP_PE_BYTES')) {
    $saved[$name]=[Environment]::GetEnvironmentVariable($name)
}
try {
foreach($name in $saved.Keys) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
$env:RUSTC=Join-Path $tools 'toolchain/bin/rustc.exe'
$env:CARGO_HOME=Join-Path $tools 'cargo-home'
$env:CARGO_NET_OFFLINE='true'
$env:CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER=Join-Path $tools 'msvc/VC/Tools/MSVC/14.52.37025/bin/Hostx64/x64/link.exe'
$env:RUSTFLAGS='-C target-feature=+crt-static'
# Keep the explicit bound build separate from the normal QA build outputs.
$env:CARGO_TARGET_DIR=Join-Path $work 'rust-release-binding-target'
if (Test-Path -LiteralPath $env:CARGO_TARGET_DIR) {
    $targetDirectory = Get-Item -LiteralPath $env:CARGO_TARGET_DIR -Force
    if ($targetDirectory.LinkType -ceq 'Junction') { $env:CARGO_TARGET_DIR = $targetDirectory.Target }
}
$manifest=Join-Path $PSScriptRoot 'Cargo.toml'
if(!((& $env:RUSTC --version) -match '^rustc 1\.100\.0 ')){throw 'Unexpected locked Rust toolchain'}
    $env:SEARCHTOOL_RELEASE_ANCHOR="v1:${LayoutSha256}:${ImageSha256}:${DecoderSha256}"
    if ($PortableLayout -eq 2) {
        $env:SEARCHTOOL_PORTABLE_LAYOUT='2'
        $env:SEARCHTOOL_DESKTOP_XZ_SHA256=$DesktopXzSha256
        $env:SEARCHTOOL_DESKTOP_XZ_BYTES=[string]$DesktopXzBytes
        $env:SEARCHTOOL_DESKTOP_PE_BYTES=[string]$DesktopPeBytes
    }
    if($PreviewExeSha256){$env:SEARCHTOOL_PREVIEW_EXE_SHA256=$PreviewExeSha256}
    if($ProductionData){$env:SEARCHTOOL_PRODUCTION_DATA='1'}
    if($GuiLauncher){$env:SEARCHTOOL_GUI_LAUNCHER='1'}
    if($CommandLauncherSha256){$env:SEARCHTOOL_COMMAND_LAUNCHER_SHA256=$CommandLauncherSha256}
    if($IconResource){$env:SEARCHTOOL_RELEASE_ICON_RESOURCE=$IconResource}
    $env:SEARCHTOOL_RELEASE_TEST_PACKAGE=$Package
    & $cargo test --release --locked --offline --manifest-path $manifest --bin searchtool-compact-launcher -- --nocapture 2>&1|Tee-Object -FilePath (Join-Path $Output 'bound-tests.log')
    if($LASTEXITCODE){throw 'Bound release verifier tests failed'}
    & $cargo build --release --locked --offline --manifest-path $manifest --bin searchtool-compact-launcher 2>&1|Tee-Object -FilePath (Join-Path $Output 'bound-build.log')
    if($LASTEXITCODE){throw 'Bound release verifier build failed'}
    $exe=Join-Path $env:CARGO_TARGET_DIR 'release/searchtool-compact-launcher.exe'
}finally{
    foreach($name in $saved.Keys) {
        if ($null -eq $saved[$name]) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($name,$saved[$name]) }
    }
}
$destination=Join-Path $Output $(if($PreviewExeSha256){'SearchTool-bound-preview.exe'}else{'SearchTool-bound-prepare.exe'})
Copy-Item -LiteralPath $exe -Destination $destination
if((Hash $exe) -cne (Hash $destination)){throw 'Bound executable copy differs'}
$dump=Join-Path $tools 'msvc/VC/Tools/MSVC/14.52.37025/bin/Hostx64/x64/dumpbin.exe'
$imports=& $dump /DEPENDENTS $destination|Out-String
if($LASTEXITCODE -ne 0 -or $imports -match '(?i)\b(?:vcruntime\d+|msvcp\d+)(?:_\d+)?\.dll\b'){throw 'Unexpected runtime import'}
Set-Content -LiteralPath (Join-Path $Output 'imports.log') -Value $imports
foreach($key in $expected.Keys){if((Hash (Join-Path $resources $key)) -cne $expected[$key]){throw 'Frozen source changed'}}
[ordered]@{kind=$(if($PreviewExeSha256){'NativeBoundPreviewCandidate'}else{'NativeBoundPreparationCandidate'});source=$Package;expected=$expected;exe=$destination;
    exeBytes=(Get-Item -LiteralPath $destination).Length;exeSha256=Hash $destination;testsPassed=$true;productionData=[bool]$ProductionData;
    guiLauncher=[bool]$GuiLauncher;commandLauncherSha256=$CommandLauncherSha256;
    portableLayout=$PortableLayout;desktopXzSha256=$DesktopXzSha256;desktopXzBytes=$DesktopXzBytes;
    desktopPeBytes=$DesktopPeBytes;previewSha256=$PreviewExeSha256;
    hostStarted=$false;guestExecuted=$false;distributionReady=$false}|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $Output 'receipt.json') -Encoding utf8NoBOM
Get-Content -LiteralPath (Join-Path $Output 'receipt.json') -Raw
