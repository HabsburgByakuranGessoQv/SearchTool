function Expand-NativeInstallerPayload(
    [string]$MsiCopy, [string]$Verification, [string]$CabinetSha256, [string]$ExpandLog
) {
    $msiDb = Get-NativeReleaseSdkTool 'x86/MsiDb.exe'
    $files = Join-Path $Verification 'files'
    $cabinet = Join-Path $Verification 'payload.cab'
    [IO.Directory]::CreateDirectory($files) | Out-Null
    $extract = [Diagnostics.ProcessStartInfo]::new($msiDb)
    $extract.WorkingDirectory = $Verification
    $extract.CreateNoWindow = $true
    # MsiDb -x can rewrite its input even when it only extracts a stream.
    foreach ($argument in '-d',$MsiCopy,'-f',$Verification,'-x','payload.cab') { $extract.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($extract)
    try {
        if (!$process.WaitForExit(30000) -or $process.ExitCode -ne 0 -or
            !(Test-Path -LiteralPath $cabinet -PathType Leaf)) { throw 'Could not read the embedded MSI cabinet.' }
    } finally { $process.Dispose() }
    if ((Get-FileHash -LiteralPath $cabinet -Algorithm SHA256).Hash -cne $CabinetSha256) {
        throw 'The cabinet embedded in the finished MSI differs.'
    }
    & (Join-Path $env:SystemRoot 'System32/expand.exe') $cabinet '-F:*' $files *> $ExpandLog
    if ($LASTEXITCODE -ne 0) { throw 'The embedded cabinet did not expand.' }
    $files
}
