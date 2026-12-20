param(
    [Parameter(Mandatory = $true)][string]$DataDir
)

# dsh-adofai-cadence (Cadence) engine host.
# Loads the vendored ADOFAI Auto Player fork *inside this PowerShell process*.
# This matters on Windows: a child .exe launched by the DSH host can inherit a
# restricted token that cannot open the game or write data; a PowerShell
# process launched by the host (or by the user) with the desktop token can.
$ErrorActionPreference = 'Stop'
$env:ADOFAI_AUTO_DATA = $DataDir

try {
    [void][IO.Directory]::CreateDirectory($DataDir)
    $dll = Join-Path $PSScriptRoot 'AdofaiLiveLibrary.dll'
    if (-not (Test-Path -LiteralPath $dll)) { throw "Engine DLL missing: $dll" }
    $bytes = [IO.File]::ReadAllBytes($dll)
    $asm = [Reflection.Assembly]::Load($bytes)
    $type = $asm.GetType('AdofaiAutoPlayer.Program')
    $method = $type.GetMethod('Main', [Reflection.BindingFlags]'NonPublic,Static')
    if ($null -eq $method) { throw 'Engine entry point not found in DLL.' }
    $result = $method.Invoke($null, @(, [string[]]@()))
    exit ([int]$result)
}
catch {
    try { ($_.Exception.ToString() | Out-String) | Add-Content -LiteralPath (Join-Path $DataDir 'host-error.log') -Encoding UTF8 } catch { }
    exit 1
}
