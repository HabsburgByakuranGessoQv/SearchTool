function Get-NativeReleaseSdkTool([string]$RelativePath) {
    $sdkBin = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits/10/bin'
    $tool = Get-ChildItem -LiteralPath $sdkBin -Directory |
        Where-Object Name -Match '^\d+(\.\d+){3}$' |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName $RelativePath } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$tool) { throw "Windows SDK $RelativePath is required." }
    $tool
}

function New-NativeReleaseSigner($Parameters) {
    if (!$Parameters.ContainsKey('SigningCertificateThumbprint') -and
        !$Parameters.ContainsKey('TimestampUrl') -and !$Parameters.ContainsKey('SigningStore')) { return }
    $Thumbprint = $Parameters['SigningCertificateThumbprint']
    $TimestampUrl = $Parameters['TimestampUrl']
    $Store = $Parameters['SigningStore'] ?? 'CurrentUser'
    if ($Thumbprint -notmatch '^[0-9A-Fa-f]{40}$' -or !$TimestampUrl -or !$TimestampUrl.IsAbsoluteUri -or
        $TimestampUrl.Scheme -cne 'https' -or $TimestampUrl.UserInfo -or $TimestampUrl.Fragment -or
        $Store -cnotin 'CurrentUser','LocalMachine') {
        throw 'Specify an exact code-signing certificate thumbprint, its personal store, and an HTTPS timestamp URL.'
    }
    $Thumbprint = $Thumbprint.ToUpperInvariant()
    $certificate = Get-Item -LiteralPath "Cert:/$Store/My/$Thumbprint" -ErrorAction SilentlyContinue
    $now = Get-Date
    if (!$certificate -or !$certificate.HasPrivateKey -or $certificate.NotBefore -gt $now -or $certificate.NotAfter -le $now -or
        $certificate.EnhancedKeyUsageList.ObjectId -notcontains '1.3.6.1.5.5.7.3.3') {
        throw "No in-date code-signing certificate with a private key matches $Thumbprint in $Store/My."
    }
    [pscustomobject]@{
        thumbprint = $Thumbprint; subject = $certificate.Subject; store = $Store
        timestampUrl = $TimestampUrl.AbsoluteUri; signTool = Get-NativeReleaseSdkTool 'x64/signtool.exe'
    }
}

function Assert-NativeReleaseSignature([string]$Path, $Signer) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        $signature.SignerCertificate.Thumbprint -cne $Signer.thumbprint -or !$signature.TimeStamperCertificate) {
        throw "Expected publisher signature and timestamp were not verified: $Path"
    }
    & $Signer.signTool verify /pa /all /tw /sha1 $Signer.thumbprint /q $Path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "SignTool verification failed: $Path" }
}

function Set-NativeReleaseSignature([string[]]$Paths, $Signer) {
    foreach ($path in $Paths) {
        $file = Get-Item -LiteralPath $path -Force
        if ($file.PSIsContainer -or $file.Extension -cnotin '.exe','.msi') { throw "Unexpected signing input: $path" }
        for ($item = $file; $item; $item = if ($item.PSIsContainer) { $item.Parent } else { $item.Directory }) {
            if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Linked signing input: $path" }
        }
        if ((Get-AuthenticodeSignature -LiteralPath $path).Status -ne 'NotSigned') { throw "Use a fresh unsigned signing input: $path" }
    }
    $arguments = @('sign','/s','My','/sha1',$Signer.thumbprint,'/fd','SHA256','/tr',$Signer.timestampUrl,'/td','SHA256')
    if ($Signer.store -ceq 'LocalMachine') { $arguments += '/sm' }
    & $Signer.signTool @arguments @Paths | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Signing or timestamping failed. Start the build again in a fresh output directory.' }
    foreach ($path in $Paths) { Assert-NativeReleaseSignature $path $Signer }
}
