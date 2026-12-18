# Use encoded arguments so spaces in a checkout or profile do not split a mapping.
function Set-SearchToolRustFlags([string]$Repository) {
    $prefixes = [ordered]@{}
    $prefixes[[IO.Path]::GetFullPath($Repository)] = '/src'
    $prefixes[[IO.Path]::GetFullPath($env:CARGO_HOME)] = '/cargo'
    $prefixes[[IO.Path]::GetFullPath($env:CARGO_TARGET_DIR)] = '/build'
    $prefixes[(Split-Path -Parent (Split-Path -Parent $env:RUSTC))] = '/rust'
    $flags = @('-C', 'target-feature=+crt-static')
    foreach ($prefix in ($prefixes.Keys | Sort-Object Length)) {
        foreach ($spelling in @($prefix, $prefix.Replace('\','/'), ('\\?\' + $prefix))) {
            $flags += "--remap-path-prefix=$spelling=$($prefixes[$prefix])"
        }
    }
    $env:CARGO_ENCODED_RUSTFLAGS = $flags -join [char]31
}
