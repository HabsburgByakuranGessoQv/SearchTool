function ItemId([string]$value) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($value)))
}
function StableGuid([string]$value) {
    $hex = ItemId $value
    ([guid]::ParseExact($hex.Substring(0,32),'N')).ToString('B').ToUpperInvariant()
}
function CallMsi($object,[string]$method,[object[]]$arguments) {
    $object.GetType().InvokeMember($method,[Reflection.BindingFlags]::InvokeMethod,$null,$object,$arguments)
}
function ReleaseMsi($object) {
    if ($object) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($object) }
}

function New-NativeInstallerTables(
    [string]$Tables,[object[]]$Manifest,[string]$Version,[string]$Manufacturer,[string]$PackageCode,$Candidate
) {
    if ($Manufacturer -cnotmatch '^[A-Za-z0-9][A-Za-z0-9 .&-]{0,69}$' -or
        $PackageCode -cnotmatch '^\{[A-F0-9]{8}(?:-[A-F0-9]{4}){3}-[A-F0-9]{12}\}$' -or
        $Version -cnotmatch '^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,4})$' -or
        [int]$Matches[1] -gt 255 -or [int]$Matches[2] -gt 255 -or [int]$Matches[3] -gt 65535) {
        throw 'Invalid Windows Installer table inputs.'
    }
    $upgradeCode = '{FE3A45A0-3CCA-4CDB-B37F-F85442B55C09}'
    $productCode = StableGuid "$upgradeCode/product/$Version/$($candidate.zipSha256)"
    [IO.Directory]::CreateDirectory($tables) | Out-Null
    function WriteTable([string]$name,[string]$columns,[string]$types,[string]$primary,[string[]]$rows) {
        [IO.File]::WriteAllLines((Join-Path $tables "$name.idt"),
            @($columns.Replace('|',"`t"),$types.Replace('|',"`t"),"$name`t$($primary.Replace('|',"`t"))") + $rows,
            [Text.Encoding]::ASCII)
    }

    $directories = [Collections.Generic.List[string]]::new()
    $directories.AddRange([string[]]@("TARGETDIR`t`tSourceDir","LocalAppDataFolder`tTARGETDIR`t.","ProgramMenuFolder`tTARGETDIR`t.",
        "ProgramsFolder`tLocalAppDataFolder`tPrograms","InstallRoot`tProgramsFolder`tSEARCHTL|SearchTool"))
    $directoryIds = @{''='InstallRoot'}
    $components = [Collections.Generic.List[string]]::new()
    $registry = [Collections.Generic.List[string]]::new()
    $featureComponents = [Collections.Generic.List[string]]::new()
    $files = [Collections.Generic.List[string]]::new()
    $cabLines = [Collections.Generic.List[string]]::new()
    $cabLines.AddRange([string[]]@('.OPTION EXPLICIT','.Set Cabinet=ON','.Set Compress=ON','.Set CompressionType=MSZIP',
        '.Set CabinetNameTemplate=payload.cab','.Set DiskDirectoryTemplate=.','.Set MaxDiskSize=0',
        '.Set ReservePerCabinetSize=0','.Set RptFileName=cabinet.rpt','.Set InfFileName=cabinet.inf'))
    $payload = [ordered]@{}
    $componentKey = 'Software\SearchTool\Installer\Components'
    # Cabinet file sequences must agree on the publisher and verifier machines.
    foreach ($entry in $manifest | Sort-Object -Property path -CaseSensitive -Culture 'en-US') {
        $path = ([string]$entry.path).Replace('\','/')
        if ($path -cnotmatch '^[A-Za-z0-9_-][A-Za-z0-9_.-]*(/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*$' -or
            $entry.bytes -lt 0 -or $entry.bytes -gt [int]::MaxValue) {
            throw "Invalid Windows Installer file row: $path"
        }
        $parts = $path.Split('/')
        $parent = ''
        for ($level = 0; $level -lt $parts.Count - 1; $level++) {
            $name = $parts[$level]
            $relativeDirectory = if ($parent) { "$parent/$name" } else { $name }
            if (!$directoryIds.ContainsKey($relativeDirectory)) {
                $digest = ItemId $relativeDirectory.ToLowerInvariant()
                $directoryId = 'D' + $digest.Substring(0,24)
                $directoryIds[$relativeDirectory] = $directoryId
                $shortName = 'D' + $digest.Substring(0,7)
                $directories.Add("$directoryId`t$($directoryIds[$parent])`t$shortName|$name")
            }
            $parent = $relativeDirectory
        }
        $file = $parts[-1]
        if ($file.Length -gt 240) { throw "Installer file name is too long: $path" }
        $hash = ItemId $path.ToLowerInvariant()
        $id = 'F' + $hash.Substring(0,24)
        $component = 'C' + $hash.Substring(0,24)
        $key = 'R' + $hash.Substring(0,24)
        $guid = StableGuid "$upgradeCode/component/$($path.ToLowerInvariant())"
        $sequence = $files.Count + 1
        $directory = $directoryIds[$parent]
        $shortFile = ('F{0:D7}.BIN' -f $sequence)
        $files.Add("$id`t$component`t$shortFile|$file`t$($entry.bytes)`t`t`t512`t$sequence")
        $components.Add("$component`t$guid`t$directory`t260`t`t$key")
        $registry.Add("$key`t1`t$componentKey`t$id`t1`t$component")
        $featureComponents.Add("MainFeature`t$component")
        $cabLines.Add(('"{0}" "{1}"' -f (Join-Path 'payload' $path),$id))
        $payload.Add($id,[ordered]@{path=$path;bytes=$entry.bytes;sha256=$entry.sha256})
        if ($path -ceq 'SearchTool.exe') { $launcherId = $id; $launcherComponent = $component }
    }
    $removeDirectories = @(foreach ($directory in $directoryIds.Values) { "Remove$directory`t$launcherComponent`t`t$directory`t2" })

    WriteTable Directory 'Directory|Directory_Parent|DefaultDir' 's72|S72|l255' 'Directory' $directories
    WriteTable Component 'Component|ComponentId|Directory_|Attributes|Condition|KeyPath' 's72|S38|s72|i2|S255|S72' 'Component' $components
    WriteTable File 'File|Component_|FileName|FileSize|Version|Language|Attributes|Sequence' 's72|s72|l255|i4|S72|S20|I2|i2' 'File' $files
    WriteTable Registry 'Registry|Root|Key|Name|Value|Component_' 's72|i2|l255|L255|L0|s72' 'Registry' $registry
    WriteTable Feature 'Feature|Feature_Parent|Title|Description|Display|Level|Directory_|Attributes' 's38|S38|L64|L255|I2|i2|S72|i2' 'Feature' @(
        "MainFeature`t`tSearchTool`tSearchTool`t1`t1`tInstallRoot`t0")
    WriteTable FeatureComponents 'Feature_|Component_' 's38|s72' 'Feature_|Component_' $featureComponents
    WriteTable Media 'DiskId|LastSequence|DiskPrompt|Cabinet|VolumeLabel|Source' 'i2|i2|L64|S255|S32|S72' 'DiskId' @(
        "1`t$($files.Count)`t`t#payload.cab`t`t")
    WriteTable Shortcut 'Shortcut|Directory_|Name|Component_|Target|Arguments|Description|Hotkey|Icon_|IconIndex|ShowCmd|WkDir' `
        's72|s72|l128|s72|s72|S255|L255|I2|S72|I2|I2|S72' 'Shortcut' @(
        "SearchToolLink`tProgramMenuFolder`tSEARCHTL|SearchTool`t$launcherComponent`t[#$launcherId]`t`tSearchTool`t`t`t`t1`tInstallRoot")
    WriteTable RemoveFile 'FileKey|Component_|FileName|DirProperty|InstallMode' 's72|s72|L255|s72|i2' 'FileKey' $removeDirectories
    WriteTable Property 'Property|Value' 's72|l0' 'Property' @(
        "ProductCode`t$productCode","ProductName`tSearchTool","ProductVersion`t$Version","ProductLanguage`t1033",
        "Manufacturer`t$Manufacturer","UpgradeCode`t$upgradeCode","SecureCustomProperties`tOLDPRODUCTS;NEWERPRODUCTS",
        "ARPNOMODIFY`t1","ARPNOREPAIR`t1","MSIDEPLOYMENTCOMPLIANT`t1")
    WriteTable Upgrade 'UpgradeCode|VersionMin|VersionMax|Language|Attributes|Remove|ActionProperty' `
        's38|S20|S20|S255|i4|S255|s72' 'UpgradeCode|VersionMin|VersionMax|Language|Attributes' @(
        "$upgradeCode`t`t$Version`t`t0`t`tOLDPRODUCTS","$upgradeCode`t$Version`t`t`t258`t`tNEWERPRODUCTS")
    WriteTable LaunchCondition 'Condition|Description' 's255|l255' 'Condition' @(
        "VersionNT64`tSearchTool requires 64-bit Windows.",
        "Installed OR NOT ALLUSERS`tSearchTool installs only for the current Windows user.",
        "NOT SHORTFILENAMES`tSearchTool requires long file names.",
        "Installed OR NOT NEWERPRODUCTS`tAn equal or newer SearchTool version is already installed.")
    $actions = [ordered]@{FindRelatedProducts=25;LaunchConditions=100;CostInitialize=800;FileCost=900;CostFinalize=1000;
        InstallValidate=1400;InstallInitialize=1500;RemoveExistingProducts=1550;ProcessComponents=1600;
        UnpublishFeatures=1800;RemoveRegistryValues=2600;RemoveShortcuts=3200;RemoveFiles=3500;RemoveFolders=3600;
        InstallFiles=4000;CreateShortcuts=4500;WriteRegistryValues=5000;RegisterUser=6000;RegisterProduct=6100;
        PublishFeatures=6300;PublishProduct=6400;InstallFinalize=6600}
    # Remove the old payload inside the transaction, before copying the new hash-bound files.
    WriteTable InstallExecuteSequence 'Action|Condition|Sequence' 's72|S255|I2' 'Action' @(
        foreach ($action in $actions.Keys) { "$action`t`t$($actions[$action])" }
    )
    WriteTable InstallUISequence 'Action|Condition|Sequence' 's72|S255|I2' 'Action' @(
        "FindRelatedProducts`t`t25","LaunchConditions`t`t100","CostInitialize`t`t800","FileCost`t`t900",
        "CostFinalize`t`t1000","ExecuteAction`t`t1300")
    WriteTable _SummaryInformation 'PropertyId|Value' 'i2|l255' 'PropertyId' @(
        "1`t1252","2`tInstallation Database","3`tSearchTool $Version","4`t$Manufacturer","5`tInstaller, MSI, Database",
        "6`tSource $($candidate.sourceCommit); ZIP SHA256 $($candidate.zipSha256)","7`tx64;1033","9`t$packageCode",
        "14`t500","15`t10","18`tSearchTool build","19`t2")
    @{upgradeCode=$upgradeCode;productCode=$productCode;payload=$payload;cabLines=$cabLines}
}

function Export-NativeInstallerTables([string]$MsiPath,[string]$Destination) {
    $expected = @('Component','Directory','Feature','FeatureComponents','File','InstallExecuteSequence','InstallUISequence',
        'LaunchCondition','Media','Property','Registry','RemoveFile','Shortcut','Upgrade')
    $nativeInstaller = New-Object -ComObject WindowsInstaller.Installer
    $database = $view = $record = $null
    try {
        $database = CallMsi $nativeInstaller 'OpenDatabase' @($MsiPath,[int]0)
        $view = CallMsi $database 'OpenView' @('SELECT `Name` FROM `_Tables`')
        $null = CallMsi $view 'Execute' $null
        $actual = @(while ($record = CallMsi $view 'Fetch' $null) {
            $record.GetType().InvokeMember('StringData',[Reflection.BindingFlags]::GetProperty,$null,$record,@([int]1))
            ReleaseMsi $record
            $record = $null
        })
        if ((($actual | Sort-Object -CaseSensitive) -join [char]10) -cne (($expected | Sort-Object -CaseSensitive) -join [char]10)) {
            throw 'Unexpected Windows Installer table inventory.'
        }
        ReleaseMsi $view
        $view = $null
        [IO.Directory]::CreateDirectory($Destination) | Out-Null
        foreach ($name in $expected + '_SummaryInformation') {
            $null = CallMsi $database 'Export' @($name,$Destination,"$name.idt")
        }
    } finally {
        ReleaseMsi $record
        ReleaseMsi $view
        ReleaseMsi $database
        ReleaseMsi $nativeInstaller
    }
}

function Assert-NativeInstallerTables([string]$ExpectedDirectory,[string]$ActualDirectory) {
    $tableFiles = @(Get-ChildItem -LiteralPath $ExpectedDirectory -File -Filter '*.idt')
    if ($tableFiles.Count -ne @(Get-ChildItem -LiteralPath $ActualDirectory -File -Filter '*.idt').Count) {
        throw 'Windows Installer table count differs from the planned layout.'
    }
    foreach ($file in $tableFiles) {
        $expectedRows = [IO.File]::ReadAllLines($file.FullName)
        $actualRows = [IO.File]::ReadAllLines((Join-Path $ActualDirectory $file.Name))
        [Array]::Sort($expectedRows,[StringComparer]::Ordinal)
        [Array]::Sort($actualRows,[StringComparer]::Ordinal)
        if (($expectedRows -join [char]10) -cne ($actualRows -join [char]10)) {
            throw "Finished MSI table differs: $($file.BaseName)"
        }
    }
    $tableFiles.Count
}
