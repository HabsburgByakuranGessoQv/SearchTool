#Requires -Version 7.0
param([ValidateSet('literal','desktop','files','all')][string]$Component='all')
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$tools=Join-Path (Split-Path -Parent $repo) '_local/SearchTool/tools/rust-ui-lab'
$cargo=Join-Path $tools 'toolchain/bin/cargo.exe'
$env:RUSTC=Join-Path $tools 'toolchain/bin/rustc.exe'
$env:CARGO_HOME=Join-Path $tools 'cargo-home'
$env:CARGO_NET_OFFLINE='true'
# Component builds must not inherit release bindings.
Remove-Item Env:SEARCHTOOL_RELEASE_ANCHOR -ErrorAction SilentlyContinue
Remove-Item Env:SEARCHTOOL_PREVIEW_RUNTIME,Env:SEARCHTOOL_PREVIEW_EXE_SHA256 -ErrorAction SilentlyContinue
$env:CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER=Join-Path $tools 'msvc/VC/Tools/MSVC/14.52.37025/bin/Hostx64/x64/link.exe'
. (Join-Path $PSScriptRoot 'RustBuildFlags.ps1')
# Share the release cache outside the source tree.
$env:CARGO_TARGET_DIR=Join-Path (Split-Path -Parent $repo) '_local/SearchTool/build/rust-release-binding-target'
Set-SearchToolRustFlags $repo
foreach($p in $cargo,$env:RUSTC,$env:CARGO_HOME,$env:CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER){if(!(Test-Path -LiteralPath $p)){throw ('Locked tool input missing: '+$p)}}
if(!((& $env:RUSTC --version) -match '^rustc 1\.100\.0 ')){throw 'Unexpected locked Rust toolchain'}
$projects=@(if($Component -in 'literal','all'){'literal-core'};if($Component -in 'desktop','all'){'desktop'};if($Component -in 'files','all'){'file-pipeline'})
foreach($project in $projects){
    $manifest=Join-Path $PSScriptRoot ($project+'/Cargo.toml')
    if(!(Test-Path (Join-Path $PSScriptRoot ($project+'/Cargo.lock')))){throw 'Lock file missing'}
    & $cargo build --release --locked --offline --manifest-path $manifest
    if($LASTEXITCODE){throw ('Build failed: '+$project)}
}
Write-Output 'Native components compiled. This is not a production package or real-window acceptance.'
