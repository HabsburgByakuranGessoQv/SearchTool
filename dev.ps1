param(
    [Parameter(Mandatory=$true)][string]$FilePath,
    [string[]]$Arguments=@(),
    [string]$WorkingDirectory=(Join-Path $PSScriptRoot 'FileSearch')
)
$ErrorActionPreference='Stop'
$base=[IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$directory=[IO.Path]::GetFullPath($WorkingDirectory)
if (!$directory.StartsWith($base+'\',[StringComparison]::OrdinalIgnoreCase) -or !(Test-Path -LiteralPath $directory -PathType Container)) { throw 'Working directory must be an existing directory under the repository parent.' }
if (![IO.Path]::IsPathFullyQualified($FilePath) -or $FilePath.Replace('/','\').StartsWith('\\',[StringComparison]::Ordinal)) { throw 'Choose a fully qualified local executable or script.' }
$workingItem=Get-Item -LiteralPath $directory -Force
for(;$null -ne $workingItem;$workingItem=$workingItem.Parent) {
    if ($workingItem.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Working directory must not pass through a link.' }
}
$executable=(Get-Item -LiteralPath $FilePath -Force).FullName
$values=@{
    TEMP=(Join-Path $base '_temp\SearchTool')
    TMP=(Join-Path $base '_temp\SearchTool')
    DOTNET_CLI_HOME=(Join-Path $base '_cache\dotnet-cli')
    NUGET_PACKAGES=(Join-Path $base '_cache\nuget')
    DOTNET_ROOT=(Join-Path $base '_local/SearchTool/tools/dotnet')
    DOTNET_CLI_TELEMETRY_OPTOUT='1'
    MSBUILDDISABLENODEREUSE='1'
    DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER='1'
}
$previous=@{}
$location=Get-Location
try {
    foreach($name in $values.Keys) {
        $previous[$name]=[Environment]::GetEnvironmentVariable($name,'Process')
        [Environment]::SetEnvironmentVariable($name,$values[$name],'Process')
    }
    foreach($path in @($values.TEMP,$values.DOTNET_CLI_HOME,$values.NUGET_PACKAGES)) {
        [IO.Directory]::CreateDirectory($path)|Out-Null
        $item=Get-Item -LiteralPath $path -Force
        for(;$null -ne $item;$item=$item.Parent) {
            if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Development storage must use ordinary local directories.' }
        }
    }
    Set-Location -LiteralPath $directory
    & $executable @Arguments
    $result=$LASTEXITCODE
}
finally {
    Set-Location -LiteralPath $location.Path
    foreach($name in $previous.Keys) {
        if ($null -eq $previous[$name]) { Remove-Item -LiteralPath ('Env:\'+$name) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($name,$previous[$name],'Process') }
    }
}
if ($null -ne $result) { exit $result }

