function Get-NativeReleaseNoticePlan([string]$repo) {
    $roles = [ordered]@{desktop='FileSearch/native/desktop';launcher='FileSearch/native/file-pipeline'}
    $toolchain = Join-Path (Split-Path -Parent $repo) '_local/SearchTool/tools/rust-ui-lab'
    $cargo = Join-Path $toolchain 'toolchain/bin/cargo.exe'
    $cargoHome = Join-Path $toolchain 'cargo-home'
    $registry = (Resolve-Path -LiteralPath (Join-Path $cargoHome 'registry/src')).Path + [IO.Path]::DirectorySeparatorChar
    $localPatches = @{
        'accesskit_windows-0.35.2' = Join-Path $repo 'FileSearch/native/desktop/vendor/accesskit_windows'
        'i-slint-backend-winit-1.19.0' = Join-Path $repo 'FileSearch/native/desktop/vendor/i-slint-backend-winit'
    }
    $target = 'x86_64-pc-windows-msvc'
    $packages = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $roleSummary = [ordered]@{}
    $savedRustc = $env:RUSTC
    $savedCargoHome = $env:CARGO_HOME
    try {
        $env:RUSTC = Join-Path $toolchain 'toolchain/bin/rustc.exe'
        $env:CARGO_HOME = $cargoHome
        foreach ($role in $roles.Keys) {
            $dir = Join-Path $repo $roles[$role]
            $manifest = Join-Path $dir 'Cargo.toml'
            $json = & $cargo metadata --locked --offline --format-version 1 --filter-platform $target --manifest-path $manifest
            if ($LASTEXITCODE) { throw "Cargo metadata failed for $role." }
            $graph = $json | ConvertFrom-Json -Depth 100
            # Metadata can include optional packages outside the default build.
            $tree = & $cargo tree --locked --offline --target $target --edges normal --prefix none --format '{p}' --manifest-path $manifest
            if ($LASTEXITCODE) { throw "Cargo tree failed for $role." }
            $byVersion = $graph.packages | Group-Object -Property { "$($_.name)-$($_.version)" } -AsHashTable -AsString
            $selected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($line in $tree) {
                if ($line -cnotmatch '^(?<name>[A-Za-z0-9_-]+) v(?<version>[A-Za-z0-9.+-]+)(?: .*)?$') { throw "Unexpected Cargo tree row: $line" }
                $name = "$($Matches.name)-$($Matches.version)"
                if (!$byVersion.ContainsKey($name) -or $byVersion[$name].Count -ne 1) { throw "Unresolved Cargo package: $name" }
                $crate = $byVersion[$name][0]
                if ($crate.id -ceq $graph.resolve.root -or !$selected.Add($name)) { continue }
                if (!$packages.ContainsKey($name)) {
                    $source = Split-Path -Parent $crate.manifest_path
                    $isLocalPatch = $localPatches.ContainsKey($name) -and $source -ieq $localPatches[$name]
                    if (!$source.StartsWith($registry,[StringComparison]::OrdinalIgnoreCase) -and !$isLocalPatch) {
                        throw "Unexpected offline crate source: $name"
                    }
                    $files = @(Get-ChildItem -LiteralPath $source -File | Where-Object Name -Match '^(LICENSE|COPYING|COPYRIGHT|NOTICE|UNLICENSE)(\b|[_-])')
                    $nested = Join-Path $source 'LICENSES'
                    if (Test-Path -LiteralPath $nested -PathType Container) { $files += @(Get-ChildItem -LiteralPath $nested -File -Recurse) }
                    if ($crate.license_file) {
                        $licenseFile = [IO.Path]::GetFullPath((Join-Path $source $crate.license_file))
                        if (!$licenseFile.StartsWith($source + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
                            throw "Cargo license file escaped its crate: $name"
                        }
                        $files += Get-Item -LiteralPath $licenseFile
                    }
                    $packages.Add($name,[pscustomobject]@{
                        crate=$name; license=$crate.license; repository=$crate.repository; source=$source
                        roles=[Collections.Generic.List[string]]::new()
                        files=@($files | Sort-Object FullName -Unique)
                    })
                }
                $packages[$name].roles.Add($role)
            }
            $roleSummary[$role] = [ordered]@{
                normalDependencies=$selected.Count;resolvedMetadataPackages=$graph.resolve.nodes.Count
                manifestSha256=(Get-FileHash -LiteralPath $manifest).Hash
                lockSha256=(Get-FileHash -LiteralPath (Join-Path $dir 'Cargo.lock')).Hash
            }
        }
    } finally {
        $env:RUSTC = $savedRustc
        $env:CARGO_HOME = $savedCargoHome
    }
    [pscustomobject]@{target=$target;roles=$roleSummary;packages=$packages}
}

function Write-NativeReleaseNotices($plan,[string]$sources,[string]$destination) {
    $overrides = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $mapping = Get-Content -LiteralPath (Join-Path $sources 'mapping.json') -Raw | ConvertFrom-Json
    foreach ($row in $mapping) { $overrides.Add($row.crate,$row) }
    $texts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [IO.Directory]::CreateDirectory($destination) | Out-Null

    $inventory = @(foreach ($crate in ($plan.packages.Values | Sort-Object crate)) {
        $notices = @()
        $pinnedSource = $null
        $hasPinnedSource = $overrides.Remove($crate.crate,[ref]$pinnedSource)
        if ($crate.files.Count) {
            if ($hasPinnedSource) { throw "Crate now ships its notices. Update the pinned mapping: $($crate.crate)" }
            $notices = @(foreach ($file in $crate.files) {
                [pscustomobject]@{file=$file;name=[IO.Path]::GetRelativePath($crate.source,$file.FullName).Replace('\','/')}
            })
        } elseif ($hasPinnedSource) {
            $vcs = Get-Content -LiteralPath (Join-Path $crate.source '.cargo_vcs_info.json') -Raw | ConvertFrom-Json
            if ($pinnedSource.repository -cne $crate.repository.TrimEnd('/') -or
                $pinnedSource.commit -cnotmatch '^[0-9a-f]{40}$' -or $pinnedSource.commit -cne $vcs.git.sha1) {
                throw "Upstream notice repository or revision differs: $($crate.crate)"
            }
            $notices = @(foreach ($row in $pinnedSource.files) {
                if ($row.path -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]+$' -or
                    $row.upstreamPath -cnotmatch '^[A-Za-z0-9._-]+(?:/[A-Za-z0-9._-]+)*$' -or $row.upstreamPath.Split('/') -contains '..' -or
                    $row.sha256 -cnotmatch '^[0-9A-F]{64}$') { throw "Invalid notice pin: $($crate.crate)" }
                [pscustomobject]@{file=Get-Item -LiteralPath (Join-Path $sources $row.path);name=$row.upstreamPath;sha256=$row.sha256;
                    source="$($pinnedSource.repository)/blob/$($pinnedSource.commit)/$($row.upstreamPath)"}
            })
        }
        if (!$notices.Count) { throw "Missing native notice text: $($crate.crate)" }
        $files = @(foreach ($notice in $notices) {
            if ($notice.file.PSIsContainer -or $notice.file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or !$notice.file.Length) {
                throw "Invalid native notice file: $($notice.file.FullName)"
            }
            $digest = (Get-FileHash -LiteralPath $notice.file.FullName).Hash
            if ($notice.sha256 -and $digest -cne $notice.sha256) { throw "Pinned notice differs: $($notice.file.FullName)" }
            if ($texts.Add($digest)) {
                $path = Join-Path $destination ($digest + '.txt')
                [IO.File]::Copy($notice.file.FullName,$path,$false)
                if ((Get-FileHash -LiteralPath $path).Hash -cne $digest) { throw "Copied native notice differs: $path" }
            }
            $record = [ordered]@{name=$notice.name;sha256=$digest}
            if ($notice.source) { $record.source = $notice.source }
            $record
        })
        [ordered]@{crate=$crate.crate;license=$crate.license;files=$files}
    })
    if ($overrides.Count) { throw "Unused pinned native notice crates: $($overrides.Keys -join ', ')" }
    $inventoryPath = Join-Path $destination 'inventory.json'
    ConvertTo-Json -InputObject $inventory -Depth 8 | Set-Content -LiteralPath $inventoryPath -Encoding utf8NoBOM
    [ordered]@{
        crateCount=$inventory.Count;textCount=$texts.Count
        inventorySha256=(Get-FileHash -LiteralPath $inventoryPath).Hash
    }
}

function Write-RustToolchainNotices([string]$repo,[string]$destination) {
    $docs = Join-Path (Split-Path -Parent $repo) '_local/SearchTool/tools/rust-ui-lab/toolchain/share/doc/rust'
    $sourceFiles = @('COPYRIGHT-library.html') + @(Get-ChildItem -LiteralPath (Join-Path $docs 'licenses') -File |
        Sort-Object Name | ForEach-Object { 'licenses/' + $_.Name })
    if ('licenses/Apache-2.0.txt' -cnotin $sourceFiles -or 'licenses/MIT.txt' -cnotin $sourceFiles) {
        throw 'Locked Rust standard library notice texts are missing.'
    }
    foreach ($relative in $sourceFiles) {
        $file = Get-Item -LiteralPath (Join-Path $docs $relative) -Force
        if ($file.PSIsContainer -or !$file.Length -or $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw "Invalid Rust toolchain notice: $relative"
        }
        $target = Join-Path $destination $relative
        [IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
        [IO.File]::Copy($file.FullName,$target,$false)
    }
}
