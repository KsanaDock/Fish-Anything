[CmdletBinding()]
param(
    [string]$NodePath,
    [string]$EnvFile,
    [string]$ThreePath,
    [AllowEmptyString()][string]$Proxy
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$tools = Join-Path $project 'tools'
$appRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'GullSync'
$destination = Join-Path $appRoot 'Hydrogen'
$threeVersion = '0.180.0'
$utf8 = [Text.UTF8Encoding]::new($false)

function Test-ThreePackage([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    $manifest = Join-Path $Path 'package.json'
    if (!(Test-Path -LiteralPath $manifest -PathType Leaf)) { return $false }
    $package = [IO.File]::ReadAllText($manifest) | ConvertFrom-Json
    return $package.name -eq 'three' -and $package.version -eq $threeVersion -and
        (Test-Path -LiteralPath (Join-Path $Path 'examples/jsm/exporters/GLTFExporter.js') -PathType Leaf)
}

function New-WorkerToken {
    $bytes = New-Object byte[] 32
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) }
    finally { $random.Dispose() }
    return ([BitConverter]::ToString($bytes)).Replace('-', '').ToLowerInvariant()
}

function Read-LoopbackProxy([string]$Address) {
    if ([string]::IsNullOrWhiteSpace($Address)) { return $null }
    $localAddress = $Address.Trim()
    if ($localAddress -notmatch '^http://(?:127\.0\.0\.1|\[::1\]):([1-9][0-9]{0,4})/?$' -or
        [int]$Matches[1] -gt 65535 -or [int]$Matches[1] -eq 80) {
        throw 'Hydrogen needs an explicit loopback HTTP proxy with a non-default port.'
    }
    return $localAddress.TrimEnd('/')
}

function Remove-TemporaryInstall([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Container)) { return }
    $directory = Get-Item -LiteralPath $Path
    if ($directory.Parent.FullName -ne [IO.Path]::GetFullPath($appRoot) -or
        $directory.Name -notmatch '^\.Hydrogen-(?:stage|previous)-[0-9a-f]{32}$' -or
        ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The temporary install path failed verification.'
    }
    Remove-Item -LiteralPath $directory.FullName -Recurse -Force
}

$proxySpecified = $PSBoundParameters.ContainsKey('Proxy')
$proxyAddress = if ($proxySpecified) { Read-LoopbackProxy $Proxy }

if ([string]::IsNullOrWhiteSpace($NodePath)) {
    $NodePath = (Get-Command 'node.exe' -CommandType Application -ErrorAction Stop | Select-Object -First 1).Path
}
$node = Get-Item -LiteralPath $NodePath
if ($node.PSIsContainer -or $node.Name -ne 'node.exe') { throw 'Provide a native node.exe path.' }
$version = & $node.FullName -p 'process.versions.node'
if ($LASTEXITCODE -ne 0 -or $version -notmatch '^\d+\.\d+\.\d+$' -or [version]$version -lt [version]'20.12.0') {
    throw 'Hydrogen requires Node.js 20.12 or later.'
}

if ([string]::IsNullOrWhiteSpace($EnvFile)) {
    $EnvFile = Join-Path (Split-Path -Parent $project) 'ksanadock-ai\.env.local'
}
$privateEnvironment = Get-Item -LiteralPath $EnvFile
if ($privateEnvironment.PSIsContainer) { throw 'Provide the private dotenv file path.' }

$sources = 'hydrogen_worker.mjs', 'prototype_hydrogen.mjs', 'three_script_export.mjs', 'three_script_runtime.mjs'
foreach ($name in $sources) {
    $file = Join-Path $tools $name
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Hydrogen source is missing: $name" }
    & $node.FullName --check $file
    if ($LASTEXITCODE -ne 0) { throw "Hydrogen source failed syntax validation: $name" }
}
$converter = Join-Path $project 'semantic-search\converter\GullAssetConvert.exe'
if (!(Test-Path -LiteralPath $converter -PathType Leaf)) {
    throw 'Build semantic-search\Build-AssetConverter.ps1 before installing Hydrogen.'
}

if ([string]::IsNullOrWhiteSpace($ThreePath)) {
    $candidates = @(
        (Join-Path $destination 'node_modules\three'),
        (Join-Path $project 'bin\verification\hydrogen\node_modules\three')
    )
    $ThreePath = $candidates | Where-Object { Test-ThreePackage $_ } | Select-Object -First 1
} elseif (!(Test-ThreePackage $ThreePath)) {
    throw "Provide the installed three@$threeVersion package directory."
}

[void][IO.Directory]::CreateDirectory($appRoot)
$operation = [guid]::NewGuid().ToString('N')
$stage = Join-Path $appRoot ('.Hydrogen-stage-' + $operation)
$previous = Join-Path $appRoot ('.Hydrogen-previous-' + $operation)
$movedPrevious = $false
$published = $false

try {
    [void][IO.Directory]::CreateDirectory($stage)
    foreach ($name in $sources) {
        Copy-Item -LiteralPath (Join-Path $tools $name) -Destination (Join-Path $stage $name)
    }
    Copy-Item -LiteralPath $converter -Destination (Join-Path $stage 'AssetConverter.exe')

    $modules = Join-Path $stage 'node_modules'
    $packages = @('google-auth-library@10.9.1', 'https-proxy-agent@7.0.6', 'quickjs-emscripten@0.32.0', 'acorn@8.15.0')
    if (!$ThreePath) { $packages += "three@$threeVersion" }
    $npm = Join-Path $node.DirectoryName 'npm.cmd'
    if (!(Test-Path -LiteralPath $npm -PathType Leaf)) {
        $npm = (Get-Command 'npm.cmd' -CommandType Application -ErrorAction Stop | Select-Object -First 1).Path
    }
    & $npm install --prefix $stage --no-save --no-package-lock --ignore-scripts --no-audit --no-fund --prefer-offline @packages
    if ($LASTEXITCODE -ne 0) { throw 'Hydrogen dependencies failed to install.' }
    if ($ThreePath) {
        Copy-Item -LiteralPath $ThreePath -Destination (Join-Path $modules 'three') -Recurse
    }
    if (!(Test-ThreePackage (Join-Path $modules 'three'))) { throw 'The staged Three.js dependency is invalid.' }

    Push-Location -LiteralPath $stage
    try {
        & $node.FullName --input-type=module -e "await import('three'); await import('three/addons/exporters/GLTFExporter.js'); await import('google-auth-library'); await import('https-proxy-agent'); await import('acorn'); await (await import('quickjs-emscripten')).getQuickJS();"
        if ($LASTEXITCODE -ne 0) { throw 'The staged Hydrogen libraries failed to load.' }
    }
    finally { Pop-Location }

    $prior = $null
    $current = Join-Path $destination 'config.json'
    if (Test-Path -LiteralPath $current -PathType Leaf) {
        try { $prior = [IO.File]::ReadAllText($current) | ConvertFrom-Json }
        catch { $prior = $null }
    }
    $token = $prior.token
    if ($token -notmatch '^[0-9a-fA-F]{64}$') { $token = New-WorkerToken }
    if (!$proxySpecified) { $proxyAddress = Read-LoopbackProxy $prior.proxy }
    $config = @{ envFile = $privateEnvironment.FullName; token = $token }
    if ($proxyAddress) { $config.proxy = $proxyAddress }
    [IO.File]::WriteAllText((Join-Path $stage 'config.json'), ($config | ConvertTo-Json -Compress), $utf8)
    [IO.File]::WriteAllText((Join-Path $stage 'node-path.txt'), $node.FullName + [Environment]::NewLine, $utf8)

    if ([IO.Directory]::Exists($destination)) {
        if ((Get-Item -LiteralPath $destination).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The existing Hydrogen install is a folder link.'
        }
        [IO.Directory]::Move($destination, $previous)
        $movedPrevious = $true
    }
    [IO.Directory]::Move($stage, $destination)
    $published = $true
}
finally {
    if (!$published -and $movedPrevious) { [IO.Directory]::Move($previous, $destination) }
    Remove-TemporaryInstall $stage
    if ($published -and $movedPrevious) { Remove-TemporaryInstall $previous }
}

Write-Output "Hydrogen installed at $destination (Node.js $version, Three.js $threeVersion)."
