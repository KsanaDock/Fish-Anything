param(
    [ValidateRange(1024,65535)][int]$Port = 18741,
    [string]$Spool = (Join-Path $env:LOCALAPPDATA 'GullSync\FishDesk'),
    [switch]$NoBrowser,
    [string]$GeneratorDir
)
$ErrorActionPreference = 'Stop'
$refs = 'System.dll','System.Core.dll','System.Drawing.dll','System.Numerics.dll','System.Numerics.Vectors.dll','System.Web.dll','System.Web.Extensions.dll'
$files = @((Join-Path $PSScriptRoot 'GlbModel.cs'),(Join-Path $PSScriptRoot 'FishDeskServer.cs'))
$compiler = New-Object System.CodeDom.Compiler.CompilerParameters
$compiler.GenerateInMemory = $true
$compiler.CompilerOptions = '/optimize+ /codepage:65001'
$compiler.ReferencedAssemblies.AddRange($refs)
Add-Type -LiteralPath $files -CompilerParameters $compiler
$url = "http://127.0.0.1:$Port/"
$service = New-Object FishDesk.FishDeskServer($PSScriptRoot,$Spool,$Port,$GeneratorDir)
Write-Host "FishDesk  $url"
Write-Host "Queue     $Spool"
Write-Host 'Press Ctrl+C to stop.'
try { $service.Run(-not $NoBrowser) }
catch {
    $message = $_.Exception.GetBaseException().Message
    if (-not $NoBrowser) {
        Add-Type -AssemblyName System.Windows.Forms
        [void][System.Windows.Forms.MessageBox]::Show($message, 'GullSync FishDesk')
    }
    throw
}
