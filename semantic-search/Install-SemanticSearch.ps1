[CmdletBinding()]
param([string]$DatasetPath = '')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'GullSync'))
$destination = Join-Path $root 'SemanticSearch'
if ($PSScriptRoot.TrimEnd('\') -eq $destination) {
    Write-Output "Semantic search is already installed."
    exit 0
}
$token = [guid]::NewGuid().ToString('N')
$stage = Join-Path $root ('semantic-stage-' + $token)
$backup = Join-Path $root ('semantic-backup-' + $token)
$utf8 = [Text.UTF8Encoding]::new($false,$true)

function Assert-LocalFolder([string]$path) {
    if ([IO.Directory]::Exists($path) -and ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint)) {
        throw "A link cannot be used for the semantic search install: $path"
    }
}

function Remove-StageFolder([string]$path) {
    $full = [IO.Path]::GetFullPath($path)
    if ([IO.Path]::GetDirectoryName($full) -ne $root -or
        [IO.Path]::GetFileName($full) -cnotmatch '^semantic-(stage|backup)-[a-f0-9]{32}$') {
        throw "Unexpected temporary path: $path"
    }
    Assert-LocalFolder $full
    if ([IO.Directory]::Exists($full)) { [IO.Directory]::Delete($full, $true) }
}

function Find-CcoreDataset([string]$path) {
    if ([string]::IsNullOrWhiteSpace($path) -or ![IO.Directory]::Exists($path)) { return $null }
    $full = (Resolve-Path -LiteralPath $path).ProviderPath
    foreach ($view in @('meshes','previews')) {
        $folder = Join-Path $full $view
        if (![IO.Directory]::Exists($folder) -or ![IO.Directory]::EnumerateFiles($folder,'*.parquet').GetEnumerator().MoveNext()) { return $null }
    }
    return $full
}

$mutex = New-Object Threading.Mutex($false,'Local\GullSyncSemanticSearchInstaller')
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'A semantic search install is already running.' }
    Assert-LocalFolder $root
    Assert-LocalFolder $destination
    $dataset = Find-CcoreDataset $DatasetPath
    if (!$dataset -and ![string]::IsNullOrWhiteSpace($DatasetPath)) {
        throw 'The provided CCORE folder must contain the downloaded meshes and previews Parquet shards.'
    }
    $previousDataset = Join-Path $destination 'dataset-path.txt'
    if (!$dataset -and [IO.File]::Exists($previousDataset)) {
        $dataset = Find-CcoreDataset ([IO.File]::ReadAllText($previousDataset,$utf8).Trim())
    }
    if (!$dataset) { $dataset = Find-CcoreDataset (Join-Path $PSScriptRoot 'datasets\ccore') }
    if (!$dataset) { $dataset = Find-CcoreDataset (Join-Path (Split-Path -Parent $PSScriptRoot) 'datasets\ccore') }
    [void][IO.Directory]::CreateDirectory($stage)
    $prefix = $stage + '\'
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        foreach ($line in [IO.File]::ReadLines((Join-Path $PSScriptRoot 'payload-sha256.tsv'),$utf8)) {
            $entry = $line -split "`t",2
            if ($entry.Count -ne 2 -or $entry[0] -cnotmatch '^[a-f0-9]{64}$' -or $entry[1].Contains(':')) {
                throw 'The package checksum file is invalid.'
            }
            $target = [IO.Path]::GetFullPath((Join-Path $stage $entry[1]))
            $source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $entry[1]))
            if (!$target.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -or
                !$source.StartsWith($PSScriptRoot.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase)) {
                throw 'The archive contains an invalid path.'
            }
            $stream = [IO.File]::OpenRead($source)
            try { $signature = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') }
            finally { $stream.Dispose() }
            if ($signature -ne $entry[0]) { throw "The package file is damaged: $($entry[1])" }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.File]::Copy($source,$target,$false)
        }
    } finally { $sha.Dispose() }
    foreach ($required in @('runtime\pythonw.exe','search_service.py','index.npz','full-index.npz','asset-map.json','asset_store.py','converter\GullAssetConvert.exe')) {
        if (![IO.File]::Exists((Join-Path $stage $required))) { throw "Missing semantic search component: $required" }
    }
    if ($dataset) { [IO.File]::WriteAllText((Join-Path $stage 'dataset-path.txt'),$dataset,$utf8) }
    $oldExecutable = Join-Path $destination 'runtime\pythonw.exe'
    $oldScript = Join-Path $destination 'search_service.py'
    $workers = Get-CimInstance Win32_Process -Filter "Name='pythonw.exe'" |
        Where-Object {
            $_.ExecutablePath -eq $oldExecutable -and $_.CommandLine -and
            $_.CommandLine.IndexOf($oldScript,[StringComparison]::OrdinalIgnoreCase) -ge 0
        }
    foreach ($worker in $workers) {
        Stop-Process -Id $worker.ProcessId -ErrorAction SilentlyContinue
        Wait-Process -Id $worker.ProcessId -ErrorAction SilentlyContinue -Timeout 5
    }
    if ([IO.Directory]::Exists($destination)) { [IO.Directory]::Move($destination,$backup) }
    try { [IO.Directory]::Move($stage,$destination) }
    catch {
        if ([IO.Directory]::Exists($backup) -and ![IO.Directory]::Exists($destination)) {
            [IO.Directory]::Move($backup,$destination)
        }
        throw
    }
    Remove-StageFolder $backup
    Write-Output "Semantic search installed: $destination"
    if ($dataset) { Write-Output "Full CCORE catalog configured: $dataset" }
    else { Write-Output 'Built-in library ready. Provide the CCORE data folder to enable the full catalog.' }
} finally {
    try { Remove-StageFolder $stage }
    finally { if($locked){$mutex.ReleaseMutex()}; $mutex.Dispose() }
}
