$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $PSCommandPath
    exit $LASTEXITCODE
}
$source = Join-Path $PSScriptRoot 'AssetConverter.cs'
$converter = Join-Path (Split-Path -Parent $PSScriptRoot) 'local-service\GlbModel.cs'
$output = Join-Path $PSScriptRoot 'converter\GullAssetConvert.exe'
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('gullsync-converter-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($temporary)
$stage = Join-Path $temporary 'GullAssetConvert.exe'
$references = 'System.dll','System.Core.dll','System.Drawing.dll','System.Numerics.dll',
    'System.Numerics.Vectors.dll','System.Web.Extensions.dll'
$provider = New-Object Microsoft.CSharp.CSharpCodeProvider
try {
    $compiler = New-Object System.CodeDom.Compiler.CompilerParameters
    $compiler.GenerateExecutable = $true
    $compiler.OutputAssembly = $stage
    $compiler.CompilerOptions = '/optimize+ /codepage:65001'
    $compiler.ReferencedAssemblies.AddRange($references)
    [string[]]$inputs = $source, $converter
    $result = $provider.CompileAssemblyFromFile($compiler, $inputs)
    if ($result.Errors.HasErrors) {
        throw (($result.Errors | ForEach-Object ToString) -join [Environment]::NewLine)
    }
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $output))
    [IO.File]::Copy($stage, $output, $true)
    Write-Output $output
} finally {
    $provider.Dispose()
    if ([IO.File]::Exists($stage)) { [IO.File]::Delete($stage) }
    if ([IO.Directory]::Exists($temporary)) { [IO.Directory]::Delete($temporary) }
}
