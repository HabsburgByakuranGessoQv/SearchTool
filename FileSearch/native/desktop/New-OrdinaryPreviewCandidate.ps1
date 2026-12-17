#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName='SameSource')]
param(
    [Parameter(Mandatory,ParameterSetName='SameSource')][switch]$SameSource,
    [Parameter(Mandatory,ParameterSetName='Portable')][ValidateSet(2)][int]$PortableLayout,
    [Parameter(Mandatory,ParameterSetName='Portable')][string]$SourceReceipt,
    [Parameter(Mandatory,ParameterSetName='Portable')][string]$SourceReceiptSha256,
    [Parameter(Mandatory,ParameterSetName='Portable')][string]$DesktopXz,
    [Parameter(Mandatory,ParameterSetName='Portable')][string]$DesktopReceipt,
    [Parameter(Mandatory,ParameterSetName='Portable')][string]$DesktopReceiptSha256,
    [Parameter(Mandatory)][string]$Output,
    [switch]$IncludeCommandRoles,
    [switch]$ProductionData,
    [string]$SigningCertificateThumbprint,
    [uri]$TimestampUrl,
    [string]$SigningStore = 'CurrentUser',
    [Parameter(ParameterSetName='SameSource')][ValidateNotNullOrEmpty()][string]$DesktopSizeBaseline
)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
. (Join-Path $PSScriptRoot 'NativeReleaseNotices.ps1')
. (Join-Path $PSScriptRoot '../../build/NativeReleaseSigning.ps1')
$signer = New-NativeReleaseSigner $PSBoundParameters
if ($signer -and !$SameSource) { throw 'Release signing requires the same-source production candidate.' }
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$work=Join-Path (Split-Path -Parent $repo) '_local/SearchTool/build'
$output=[IO.Path]::GetFullPath($Output)
if(!$output.StartsWith($work+'\',[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $output)){
    throw 'Choose a new output under _local/SearchTool/build.'
}
function Hash($path){(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash}
function ReadJson($path){Get-Content -LiteralPath $path -Raw|ConvertFrom-Json}
$source=(git -C $repo rev-parse HEAD).Trim()
if($LASTEXITCODE -or $source -cnotmatch '^[0-9a-f]{40}$'){throw 'Cannot identify the candidate source'}
function Confirm-CandidateSource {
    if((git -C $repo rev-parse HEAD).Trim() -cne $source -or
        @(git -C $repo status --porcelain -- FileSearch docs/usage/README.md dev.ps1 NuGet.Config).Count){
        throw 'Candidate build inputs differ from the selected source commit'
    }
}
$runtime=Join-Path $output 'runtime-layout'
$commandRoles=[ordered]@{}
$managedSources=@()
if($DesktopSizeBaseline){
    $receiptPath=(Resolve-Path -LiteralPath $DesktopSizeBaseline).Path
    if($signer -or !$SameSource -or !$receiptPath.StartsWith($work+'\',[StringComparison]::OrdinalIgnoreCase)){
        throw 'Desktop size comparison requires an unsigned same-source build and a baseline receipt under work.'
    }
    $baseline=ReadJson $receiptPath
    if($baseline.kind -cne 'OrdinaryNativePreviewCandidate' -or !$baseline.sameSource -or !$baseline.productionData -or
        !$baseline.archiveVerified -or $baseline.publisherSigning -or $baseline.sourceCommit -cnotmatch '^[0-9a-f]{40}$' -or
        $baseline.runtimeIdentity -cnotmatch '^[A-F0-9]{64}$'){throw 'Invalid desktop size baseline receipt'}
    $baselineZip=Join-Path (Split-Path -Parent $receiptPath) ([IO.Path]::GetFileName($baseline.zip))
    if((Get-Item -LiteralPath $baselineZip).Length -ne $baseline.zipBytes -or (Hash $baselineZip) -cne $baseline.zipSha256){
        throw 'Baseline ZIP differs from its receipt'
    }
    $baselineArchive=[IO.Compression.ZipFile]::OpenRead($baselineZip)
    try{
        $member=$baselineArchive.GetEntry('preview.exe')
        if(!$member -or $member.Length -le 0 -or $member.Length -gt 64MB){throw 'Invalid baseline desktop size'}
        $baselineBytes=$member.Length
        $baselineCompressedBytes=$member.CompressedLength
        $stream=$member.Open()
        try{$digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))}
        finally{$stream.Dispose()}
        if($digest -cne $baseline.previewSha256){throw 'Baseline desktop differs from its receipt'}
    }finally{$baselineArchive.Dispose()}
}
$portable=$PortableLayout -eq 2
if (!$SameSource -and !$portable) { throw 'Select a same-source build or portable layout 2.' }
$verify=Join-Path $repo 'FileSearch/build/verify-package.ps1'
if($portable){
    if(![IO.Compression.ZipArchiveEntry].GetProperty('CompressionMethod')){throw 'This layout requires ZIP method inspection support.'}
    Confirm-CandidateSource
    . (Join-Path $PSScriptRoot 'PortableLayout.ps1')
    $SourceReceipt=(Resolve-Path -LiteralPath $SourceReceipt).Path
    $DesktopReceipt=(Resolve-Path -LiteralPath $DesktopReceipt).Path
    $DesktopXz=(Resolve-Path -LiteralPath $DesktopXz).Path
    $original=Read-PortableSource $repo $SourceReceipt $SourceReceiptSha256
    $proof=Read-PortableDesktop $original $DesktopReceipt $DesktopReceiptSha256 $DesktopXz $SourceReceiptSha256
    & $verify -PackageDirectory $original.package
    $runtime=Join-Path (Split-Path -Parent $SourceReceipt) 'runtime-layout'
    $ProductionData=$true
    $IncludeCommandRoles=$true
    foreach($role in 'cli','mcp'){$commandRoles[$role]=$original.commandRoles.$role}
    $managedSources=$original.managedSources
    $readerManifestSha256=$original.readerManifestSha256
    $hostExeSha256=$original.hostExeSha256
    $hostAssemblySha256=$original.hostAssemblySha256
}elseif($SameSource){
    $IncludeCommandRoles=$true
    $ProductionData=$true
    Confirm-CandidateSource
    $dev=Join-Path $repo 'dev.ps1'
    $packageArguments=@(
        '-NoProfile','-NonInteractive','-File',(Join-Path $repo 'FileSearch/build/package.ps1'),
        '-NativeHeadless','-OutputDirectory',$runtime)
    if($signer){
        $packageArguments+=@('-SigningCertificateThumbprint',$signer.thumbprint,
            '-TimestampUrl',$signer.timestampUrl,'-SigningStore',$signer.store)
    }
    & $dev -FilePath (Join-Path $PSHOME 'pwsh.exe') -Arguments $packageArguments
    if($LASTEXITCODE){throw 'Same-source Host and Reader packaging failed'}
    Confirm-CandidateSource

    $managedRoles=[ordered]@{
        'core/Search.CoreHost'='reader/runtime';'cli/Search.Cli'='../core/reader/runtime'
        'mcp/Search.Mcp'='../core/reader/runtime';'core/reader/ifilter-worker/Search.Worker'='../runtime'
        'core/reader/text-worker/Search.ReadWorker'='../runtime'
    }
    foreach($base in $managedRoles.Keys){
        $exe=Join-Path $runtime ($base+'.exe')
        $assembly=Join-Path $runtime ($base+'.dll')
        $privateRuntime=$managedRoles[$base]
        $config=ReadJson (Join-Path $runtime ($base+'.runtimeconfig.json'))
        if(!(Test-Path -LiteralPath $assembly -PathType Leaf) -or $config.runtimeOptions.framework.name -cne 'Microsoft.NETCore.App' -or
            ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($exe)).Contains($privateRuntime+[char]0)){
            throw "Same-source role or its private runtime differs: $base"
        }
        if($base -cin 'cli/Search.Cli','mcp/Search.Mcp'){
            $role=$base.Split('/')[0]
            $commandRoles[$role]=[ordered]@{name=[IO.Path]::GetFileName($base);sourceCommit=$source;
                version=[Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion;exeSha256=Hash $exe;
                assemblySha256=Hash $assembly;privateRuntime=$privateRuntime}
        }
    }
    $managedSources=@(Get-ChildItem -LiteralPath $runtime -File -Recurse -Filter 'Search.*' | Where-Object Extension -CIn '.dll','.exe' |
        Sort-Object FullName | ForEach-Object {
            $version=[Diagnostics.FileVersionInfo]::GetVersionInfo($_.FullName).ProductVersion
            if($version -cnotlike "*+$source"){throw "Managed build version differs: $($_.FullName)"}
            [ordered]@{path=[IO.Path]::GetRelativePath($runtime,$_.FullName).Replace('\','/');sha256=Hash $_.FullName;productVersion=$version}
        })
    $readerManifestSha256=Hash (Join-Path $runtime 'core/reader/file-manifest.json')
    $hostExeSha256=Hash (Join-Path $runtime 'core/Search.CoreHost.exe')
    $hostAssemblySha256=Hash (Join-Path $runtime 'core/Search.CoreHost.dll')
}

$nativeNoticePath='licenses/NativeDesktop'
$rustNoticePath='licenses/RustToolchain'
function WriteManifest([string]$directory,[string]$relative='file-manifest.json'){
    $manifest=Join-Path $directory $relative
    $items=@(Get-ChildItem -LiteralPath $directory -Recurse -Force)
    if(@($items|Where-Object {$_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)}).Count){throw 'Linked package member'}
    $entries=@($items|Where-Object {!$_.PSIsContainer -and $_.FullName -cne $manifest}|Sort-Object FullName|ForEach-Object {
        [ordered]@{path=[IO.Path]::GetRelativePath($directory,$_.FullName).Replace('\','/');bytes=$_.Length;sha256=Hash $_.FullName}
    })
    ConvertTo-Json -InputObject $entries -Depth 4|Set-Content -LiteralPath $manifest -Encoding utf8NoBOM
    $entries
}
$package=Join-Path $output 'compact'
$outerNoticePattern='^licenses/(?:NativeDesktop|RustToolchain)/'
if($portable){
    $layoutSha=$original.layoutSha256
    $runtimeRows=@(ReadJson (Join-Path $runtime 'file-manifest.json'))
    $image=@{compactImageSha256=$original.imageSha256;compactDecoderSha256=$original.decoderSha256}
    $nativeNotices=$original.nativeNotices
    Copy-PortableInputs $original $package $DesktopXz $proof
    $nativeNoticePath='Resources/'+$nativeNoticePath
    $rustNoticePath='Resources/'+$rustNoticePath
    $outerNoticePattern='^Resources/licenses/(?:NativeDesktop|RustToolchain)/'
}else{
    $nativeNotices=Write-NativeReleaseNotices (Get-NativeReleaseNoticePlan $repo) (Join-Path $PSScriptRoot 'native-license-sources') (Join-Path $runtime $nativeNoticePath)
    Write-RustToolchainNotices $repo (Join-Path $runtime $rustNoticePath)
    $runtimeRows=@(WriteManifest $runtime)
    $layoutSha=Hash (Join-Path $runtime 'file-manifest.json')
    $imageLog=Join-Path $output 'image.json'
    & py -3 -B (Join-Path $repo 'FileSearch/native/file-pipeline/pack_native_compact.py') --runtime-only $runtime $package $layoutSha |
        Tee-Object -FilePath $imageLog
    if($LASTEXITCODE){throw 'Compact runtime preparation failed'}
    $image=ReadJson $imageLog
    if(!$image.archiveVerified -or $image.packageManifestSha256 -cne $layoutSha -or $image.layoutFiles -ne $runtimeRows.Count){
        throw 'Compact runtime proof differs'
    }
    foreach($row in $runtimeRows | Where-Object path -CMATCH $outerNoticePattern){
        $target=Join-Path $package $row.path
        [IO.Directory]::CreateDirectory((Split-Path -Parent $target))|Out-Null
        [IO.File]::Copy((Join-Path $runtime $row.path),$target,$false)
    }
}
$identity='v1:'+$layoutSha+':'+$image.compactImageSha256+':'+$image.compactDecoderSha256
$runtimeIdentity=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($identity)))

function Get-PortableResources([version]$version) {
    if($version.Build -lt 0 -or $version.Revision -ne -1){throw 'Expected a three-part portable version'}
    $numbers="$($version.Major),$($version.Minor),$($version.Build),0"
    @"
101 ICON "search.ico"
1 VERSIONINFO
 FILEVERSION $numbers
 PRODUCTVERSION $numbers
 FILEOS 0x40004
 FILETYPE 1
BEGIN
 BLOCK "StringFileInfo"
 BEGIN
  BLOCK "040904B0"
  BEGIN
   VALUE "ProductName", "SearchTool\0"
   VALUE "FileDescription", "SearchTool\0"
   VALUE "FileVersion", "$version\0"
   VALUE "ProductVersion", "$version\0"
  END
 END
 BLOCK "VarFileInfo"
 BEGIN
  VALUE "Translation", 0x0409, 1200
 END
END
"@
}
$releaseVersion=if($portable){$original.releaseVersion}elseif($SameSource){'1.0.6'}
$iconFolder=Join-Path $output 'icon'
$null=[IO.Directory]::CreateDirectory($iconFolder)
Copy-Item -LiteralPath (Join-Path $repo 'FileSearch/native/desktop/assets/search.ico') -Destination $iconFolder
$iconScript=Join-Path $iconFolder 'search.rc'
$iconResource=Join-Path $iconFolder 'search.res'
$resources=Get-PortableResources $releaseVersion
[IO.File]::WriteAllText($iconScript,$resources+[Environment]::NewLine,[Text.Encoding]::ASCII)
$rc=Get-NativeReleaseSdkTool 'x64/rc.exe'
Push-Location -LiteralPath $iconFolder
try {
    & $rc /nologo /fo $iconResource $iconScript
    if($LASTEXITCODE -or !(Test-Path -LiteralPath $iconResource -PathType Leaf)){throw 'Failed to compile the original SearchTool icon.'}
}finally{
    Pop-Location
}

$tools=Join-Path (Split-Path -Parent $repo) '_local/SearchTool/tools/rust-ui-lab'
$cargo=Join-Path $tools 'toolchain/bin/cargo.exe'
$env:RUSTC=Join-Path $tools 'toolchain/bin/rustc.exe'
$env:CARGO_HOME=Join-Path $tools 'cargo-home'
$env:CARGO_NET_OFFLINE='true'
$env:CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER=Join-Path $tools 'msvc/VC/Tools/MSVC/14.52.37025/bin/Hostx64/x64/link.exe'
$env:RUSTFLAGS='-C target-feature=+crt-static'
$env:CARGO_TARGET_DIR=Join-Path $work 'rust-release-binding-target'
if (Test-Path -LiteralPath $env:CARGO_TARGET_DIR) {
    $targetDirectory = Get-Item -LiteralPath $env:CARGO_TARGET_DIR -Force
    if ($targetDirectory.LinkType -ceq 'Junction') { $env:CARGO_TARGET_DIR = $targetDirectory.Target }
}
$manifest=Join-Path $PSScriptRoot 'Cargo.toml'
if(!((& $env:RUSTC --version) -match '^rustc 1\.100\.0 ')){throw 'Unexpected locked Rust toolchain'}
if($portable){
    $preview=Join-Path $original.package 'preview.exe'
    $previewSha=$original.previewSha256
    if($original.runtimeIdentity -cne $runtimeIdentity){throw 'Original runtime identity differs'}
}else{
    try{
        $env:SEARCHTOOL_PREVIEW_RUNTIME=$identity
        $env:SEARCHTOOL_RELEASE_ICON_RESOURCE=$iconResource
        Remove-Item Env:SEARCHTOOL_PRODUCTION_DATA -ErrorAction SilentlyContinue
        if($ProductionData){$env:SEARCHTOOL_PRODUCTION_DATA='1'}
        & $cargo test --release --locked --offline --manifest-path $manifest --bin searchtool-native-desktop 2>&1|Tee-Object -FilePath (Join-Path $output 'preview-tests.log')
        if($LASTEXITCODE){throw 'Preview desktop tests failed'}
        # Match the desktop build used for guest parity without changing dependency fingerprints.
        $desktopBuild = @('build','--release','--locked','--offline','--manifest-path',$manifest,'--bin','searchtool-native-desktop')
        $desktopExe=Join-Path $env:CARGO_TARGET_DIR 'release/searchtool-native-desktop.exe'
        $useTrial=$false
        if($SameSource){
            $desktopBuild[0]='rustc'
            if($DesktopSizeBaseline){
                $trialBuild=$desktopBuild+@('--','-C','opt-level=s','-C','codegen-units=1','-C','link-arg=/OPT:REF','-C','link-arg=/OPT:ICF')
                $timer=[Diagnostics.Stopwatch]::StartNew()
                & $cargo @trialBuild 2>&1|Tee-Object -FilePath (Join-Path $output 'preview-size-build.log')
                $timer.Stop()
                if($LASTEXITCODE){throw 'Desktop size trial failed'}
                $trialBytes=(Get-Item -LiteralPath $desktopExe).Length
                $trialSha=Hash $desktopExe
                $useTrial=$trialBytes * 100L -le $baselineBytes * 95L
            }
            $desktopBuild+=@('--','-C','opt-level=z','-C','link-arg=/OPT:REF','-C','link-arg=/OPT:ICF')
        }
        if(!$useTrial){
            & $cargo @desktopBuild 2>&1|Tee-Object -FilePath (Join-Path $output 'preview-build.log')
            if($LASTEXITCODE){throw 'Preview desktop build failed'}
        }
        $preview=Join-Path $package 'preview.exe'
        [IO.File]::Copy($desktopExe,$preview,$false)
        if($signer){Set-NativeReleaseSignature $preview $signer}
        # release_identity::pinned applies this limit to the final signed file.
        if((Get-Item -LiteralPath $preview).Length -gt 64MB){throw 'Desktop exceeds the 64 MiB launcher limit'}
        $previewSha=Hash $preview
        if($useTrial -and $previewSha -cne $trialSha){throw 'Selected trial desktop changed before binding'}
    }finally{
        Remove-Item Env:SEARCHTOOL_PREVIEW_RUNTIME -ErrorAction SilentlyContinue
        Remove-Item Env:SEARCHTOOL_PRODUCTION_DATA -ErrorAction SilentlyContinue
        Remove-Item Env:SEARCHTOOL_RELEASE_ICON_RESOURCE -ErrorAction SilentlyContinue
    }
}
if(![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($preview)).Contains($identity)){throw 'Preview runtime anchor missing'}
$dump=Join-Path $tools 'msvc/VC/Tools/MSVC/14.52.37025/bin/Hostx64/x64/dumpbin.exe'
$imports=& $dump /DEPENDENTS $preview|Out-String
if($LASTEXITCODE -ne 0 -or $imports -match '(?i)\b(?:vcruntime\d+|msvcp\d+)(?:_\d+)?\.dll\b'){throw 'Unexpected preview runtime import'}
Set-Content -LiteralPath (Join-Path $output 'preview-imports.log') -Value $imports

$bindingScript=Join-Path $repo 'FileSearch/native/file-pipeline/New-BoundReleaseVerifier.ps1'
$binding=[ordered]@{Package=$package;LayoutSha256=$layoutSha;ImageSha256=$image.compactImageSha256;
    DecoderSha256=$image.compactDecoderSha256;PreviewExeSha256=$previewSha;ProductionData=[bool]$ProductionData;IconResource=$iconResource}
if($portable){
    $binding.PortableLayout=2
    $binding.DesktopXzSha256=$proof.desktopXzSha256
    $binding.DesktopXzBytes=$proof.desktopXzBytes
    $binding.DesktopPeBytes=$proof.desktopPeBytes
}
$commandSource=$null
$commandLauncherSha256=$null
if($ProductionData -and $IncludeCommandRoles){
    $console=Join-Path $output 'binding-command'
    & $bindingScript @binding -Output $console
    $commandSource=Join-Path $console 'SearchTool-bound-preview.exe'
    if($signer){Set-NativeReleaseSignature $commandSource $signer}
    $commandLauncherSha256=Hash $commandSource
    $binding.CommandLauncherSha256=$commandLauncherSha256
}
$bound=Join-Path $output 'binding'
& $bindingScript @binding -Output $bound -GuiLauncher:$ProductionData
$entry=Join-Path $package 'SearchTool.exe'
[IO.File]::Copy((Join-Path $bound 'SearchTool-bound-preview.exe'),$entry,$false)
if($signer){Set-NativeReleaseSignature $entry $signer}
$entrySha=Hash $entry
if(!$commandSource){$commandSource=$entry}
if($commandLauncherSha256 -and $commandLauncherSha256 -ceq $entrySha){throw 'GUI and command launcher roles were not separated.'}
foreach($role in $commandRoles.Keys){
    $target=Join-Path $package $role
    [IO.Directory]::CreateDirectory($target)|Out-Null
    $launcher=Join-Path $target ($commandRoles[$role].name+'.exe')
    [IO.File]::Copy($commandSource,$launcher,$false)
    $commandRoles[$role].launcherSha256=Hash $launcher
    if($commandRoles[$role].launcherSha256 -cne ($commandLauncherSha256 ?? $entrySha)){throw "Command launcher differs: $role"}
}
if($IncludeCommandRoles -and !$portable){
    $notices=Join-Path $package 'mcp'
    Copy-Item -LiteralPath (Join-Path $repo 'FileSearch/build/MCP-NOTICE.txt') -Destination (Join-Path $notices 'MCP-NOTICE.md')
    Copy-Item -LiteralPath (Join-Path $repo 'FileSearch/build/MCP-MIT-LICENSE.txt') -Destination (Join-Path $notices 'MIT-LICENSE.txt')
    Copy-Item -LiteralPath (Join-Path $runtime 'core/reader/licenses/TIKA-LICENSE') -Destination (Join-Path $notices 'APACHE-2.0-LICENSE.txt')
}
$outerText=[Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($entry))
if(!$outerText.Contains($identity) -or !$outerText.Contains($previewSha) -or
    ($commandLauncherSha256 -and !$outerText.Contains($commandLauncherSha256))){throw 'Outer anchor missing'}
$guide='使用说明.txt'
$archiveName="SearchTool_rust$releaseVersion.zip"
foreach($exe in $entry,$preview,$commandSource){
    $info=[Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    if($info.ProductName -cne 'SearchTool' -or $info.ProductVersion -cne $releaseVersion -or
       $info.FileVersion -cne $releaseVersion){throw "Portable version mismatch: $exe"}
}
$usage=@"
SearchTool $releaseVersion 便携版（Windows x64）

首次使用
请将 $archiveName 完整解压到新目录，保留所有文件和子目录，双击 SearchTool.exe。首次启动会自动准备本地运行环境，无需安装或管理员权限。
程序离线运行。当前用户的数据保存在 %LOCALAPPDATA%\SearchToolNative-v1，移动程序目录不会同时迁移数据。

升级和回退
升级前请退出新旧程序，备份完整数据目录并保留旧版程序。请勿在运行时单独复制数据库，或用新版文件覆盖旧目录。
从 WPF 版导入时，在解压目录打开命令提示符，替换下列示例中的旧数据目录和新配置名。旧数据目录需使用绝对路径，配置名请使用未占用的小写名称。
SearchTool.exe --import-wpf-data "D:\旧版数据" imported
再次启动程序或运行 SearchTool.exe --finish-data-upgrade 核验并启用副本。原目录仍供旧版使用。
如核验失败，可运行 SearchTool.exe --recover-data-upgrade restore 恢复原选择，或排除原因后运行 SearchTool.exe --recover-data-upgrade retry 重试。需要回退时，请退出新版，再用保留的旧版程序和对应的旧版数据。

命令行和本机工具
运行 cli\Search.Cli.exe --help 查看命令。连接本机实例时请指定 --data。
mcp\Search.Mcp.exe 通过标准输入输出通信。请在桌面程序中开启本机工具访问，复制连接配置，并逐项审核、批准或撤销连接。

第三方许可
Rust 依赖清单和许可原文位于 $nativeNoticePath/inventory.json 及其所在目录。Rust 标准库许可位于 $rustNoticePath/。
"@
if($portable){
    $usage+=[Environment]::NewLine+@"

移动或更换版本
请保留 Resources 文件夹。若已启用开机启动或资源管理器右键菜单，请先在旧目录关闭对应功能，退出后再移动。在新目录打开程序并重新启用，更新本机工具连接配置中的程序路径。回退时按相反顺序操作。
首次启动时自动准备的文件位于 %LOCALAPPDATA%\SearchToolNative-r1，无需手动清理。
"@
}
[IO.File]::WriteAllText((Join-Path $package $guide),$usage,[Text.UTF8Encoding]::new($true))
$manifestName=if($portable){'Resources/file-manifest.json'}else{'file-manifest.json'}
$outerRows=@(WriteManifest $package $manifestName)
foreach($row in $outerRows | Where-Object path -CMATCH $outerNoticePattern){
    $innerName=$row.path -creplace '^Resources/',''
    $innerNotice=@($runtimeRows | Where-Object path -CEQ $innerName)
    if($innerNotice.Count -ne 1 -or $row.sha256 -cne $innerNotice[0].sha256){throw "Native notice differs from the runtime: $($row.path)"}
}
$outerManifest=Join-Path $package $manifestName
$zip=Join-Path $output $archiveName
$expected=@($outerRows)+@(@{path=$manifestName;bytes=(Get-Item -LiteralPath $outerManifest).Length;sha256=Hash $outerManifest})
if($portable){
    & $verify -PackageDirectory $package -PortableLayout 2
    Write-PortableArchive $package $zip $expected
}else{
    & $verify -PackageDirectory $package
    [IO.Compression.ZipFile]::CreateFromDirectory($package,$zip,[IO.Compression.CompressionLevel]::Optimal,$false)
}
$archive=[IO.Compression.ZipFile]::OpenRead($zip)
try{
    if($archive.Entries.Count -ne $expected.Count){throw 'Preview ZIP file count differs'}
    foreach($row in $expected){
        $file=$archive.GetEntry($row.path)
        if($null -eq $file -or $file.Length -ne $row.bytes){throw "Preview ZIP member differs: $($row.path)"}
        if($portable){
            $method=if($row.path -clike '*.xz'){'Stored'}else{'Deflate'}
            if($file.CompressionMethod.ToString() -cne $method){throw "Unexpected compression method for $($row.path)"}
        }
        $stream=$file.Open()
        try{$digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))}
        finally{$stream.Dispose()}
        if($digest -cne $row.sha256){throw "Preview ZIP digest differs: $($row.path)"}
        if($row.path -ceq 'preview.exe'){$desktopCompressedBytes=$file.CompressedLength}
    }
}finally{$archive.Dispose()}
Confirm-CandidateSource
if($DesktopSizeBaseline){
    # An updated runtime anchor or source makes this a whole-release comparison.
    $zipBytes=(Get-Item -LiteralPath $zip).Length
    [ordered]@{
        baselineSource=$baseline.sourceCommit;baselineRuntime=$baseline.runtimeIdentity;baselineZipSha256=$baseline.zipSha256
        baselinePreviewSha256=$baseline.previewSha256;baselineBytes=$baselineBytes;baselineCompressedBytes=$baselineCompressedBytes
        sameSourceCommit=($baseline.sourceCommit -ceq $source);sameRuntimeIdentity=($baseline.runtimeIdentity -ceq $runtimeIdentity)
        trialProfile='s+1';trialBytes=$trialBytes;trialSha256=$trialSha;trialBuildMs=$timer.ElapsedMilliseconds
        selectedProfile=if($useTrial){'s+1'}else{'z'};selectedBytes=(Get-Item -LiteralPath $preview).Length
        selectedSha256=$previewSha;selectedCompressedBytes=$desktopCompressedBytes
        zipBytes=$zipBytes;zipDeltaBytes=($zipBytes-$baseline.zipBytes);guestExecuted=$false;distributionReady=$false
    }|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $output 'desktop-size.json') -Encoding utf8NoBOM
}
$publisherSigning = if($signer){$signer | Select-Object thumbprint,subject,timestampUrl}
$receipt=[ordered]@{kind='OrdinaryNativePreviewCandidate';sourceCommit=$source;package=$package;
    releaseVersion=$releaseVersion;guide=$guide;guideSha256=Hash (Join-Path $package $guide);
    candidate=$entry;sha256=$entrySha;bytes=(Get-Item -LiteralPath $entry).Length;
    runtimeIdentity=$runtimeIdentity;layoutSha256=$layoutSha;imageSha256=$image.compactImageSha256;
    decoderSha256=$image.compactDecoderSha256;previewSha256=$previewSha;outerManifestSha256=Hash $outerManifest;
    zip=$zip;zipSha256=Hash $zip;zipBytes=(Get-Item -LiteralPath $zip).Length;
    hostExeSha256=$hostExeSha256;hostAssemblySha256=$hostAssemblySha256;readerManifestSha256=$readerManifestSha256;
    frozenQaRun=$null;sameSource=[bool]$SameSource;managedSources=$managedSources;
    runtimeFiles=$runtimeRows.Count;duplicateQaDesktopInImage=$false;archiveVerified=$true;commandRoles=$commandRoles;
    commandLauncherSha256=$commandLauncherSha256;nativeNotices=$nativeNotices;
    rustToolchainNoticeSha256=Hash (Join-Path $runtime "licenses/RustToolchain/COPYRIGHT-library.html");
    publisherSigning=$publisherSigning;productionData=[bool]$ProductionData;guestExecuted=$false;distributionReady=$false}
if($portable){
    $receipt.sourceCommit=$original.sourceCommit
    $receipt.launcherCommit=$source
    $receipt.packagingCommit=$source
    $receipt.sourceZipSha256=$original.zipSha256
    $receipt.sourceReceipt=$SourceReceipt
    $receipt.sourceReceiptSha256=$SourceReceiptSha256
    $receipt.runtimeLayout=$runtime
    $receipt.desktopReceipt=$DesktopReceipt
    $receipt.desktopReceiptSha256=$DesktopReceiptSha256
    foreach($key in 'portableLayout','desktopXzSha256','desktopXzBytes','desktopPeBytes','encoderSha256'){
        $receipt[$key]=$proof.$key
    }
}
$receiptPath=Join-Path $output 'candidate-receipt.json'
$pending=if($portable){Join-Path $output 'candidate-receipt.pending.json'}else{$receiptPath}
$receipt|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $pending -Encoding utf8NoBOM
if($portable){
    $null=& (Join-Path $PSScriptRoot 'Audit-NativeReleaseNotices.ps1') -CandidateReceipt $pending -Output (Join-Path $output 'notice-audit.json')
    Confirm-CandidateSource
    [IO.File]::Move($pending,$receiptPath,$false)
}
Get-Content -LiteralPath $receiptPath -Raw
