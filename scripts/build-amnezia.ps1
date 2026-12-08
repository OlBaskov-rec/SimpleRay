#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$revision = '16724484cfa00d9b2c14d8280dc055564e2e12ba'
$version = 'v1.260910.0'
$repoRoot = Split-Path -Parent $PSScriptRoot
$coreDir = Join-Path $repoRoot 'src\SimpleRay.App\runtime\core'
$sourceDir = Join-Path ([IO.Path]::GetTempPath()) ('simpleray-awg-' + [Guid]::NewGuid().ToString('N'))
$previous = @{}
foreach ($name in @('GOTOOLCHAIN','GOWORK','GOOS','GOARCH','CGO_ENABLED')) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
    git -c advice.detachedHead=false clone --quiet --depth 1 --branch $version https://github.com/amnezia-vpn/amnezia-box.git $sourceDir
    if ($LASTEXITCODE -ne 0) { throw 'Cannot fetch Amnezia source.' }
    $actual = git -C $sourceDir rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $actual -ne $revision) { throw 'Amnezia source revision mismatch.' }
    $env:GOTOOLCHAIN = 'go1.25.5'
    $env:GOWORK = 'off'
    $env:GOOS = 'windows'
    $env:GOARCH = 'amd64'
    $env:CGO_ENABLED = '0'
    New-Item -ItemType Directory -Force $coreDir | Out-Null
    Push-Location $sourceDir
    try {
        go mod verify
        if ($LASTEXITCODE -ne 0) { throw 'Go module verification failed.' }
        go build -trimpath -tags 'with_gvisor,with_quic,with_wireguard,with_utls,with_clash_api,with_awg' -ldflags '-X github.com/sagernet/sing-box/constant.Version=1.260910.0 -s -w -buildid=' -o amnezia-box.exe ./cmd/sing-box
        if ($LASTEXITCODE -ne 0) { throw 'Amnezia build failed.' }
        ./amnezia-box.exe version
        if ($LASTEXITCODE -ne 0) { throw 'Amnezia binary verification failed.' }
        Copy-Item -LiteralPath (Join-Path $sourceDir 'amnezia-box.exe') -Destination (Join-Path $coreDir 'amnezia-box.exe') -Force
        Copy-Item -LiteralPath (Join-Path $sourceDir 'LICENSE') -Destination (Join-Path $coreDir 'amnezia-box-LICENSE.txt') -Force
        @("Source: https://github.com/amnezia-vpn/amnezia-box", "Tag: $version", "Commit: $revision", 'Go: 1.25.5', 'Tags: with_gvisor,with_quic,with_wireguard,with_utls,with_clash_api,with_awg') | Set-Content (Join-Path $coreDir 'amnezia-box-SOURCE.txt') -Encoding utf8
        Get-FileHash (Join-Path $coreDir 'amnezia-box.exe') -Algorithm SHA256
    } finally { Pop-Location }
} finally {
    foreach ($name in $previous.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') }
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    $resolvedSource = [IO.Path]::GetFullPath($sourceDir)
    if ($resolvedSource.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and (Split-Path $resolvedSource -Leaf).StartsWith('simpleray-awg-')) {
        if (Test-Path -LiteralPath $resolvedSource) { Remove-Item -LiteralPath $resolvedSource -Recurse -Force }
    }
}
