param([switch]$Manual)

# Desktop-shortcut launcher for dsh-adofai-cadence (Cadence).
# Default: open the AutoPlayer window and immediately arm the Precision engine
# (it waits for the game; just start a level). Use -Manual to leave it unarmed
# so you can press F8 yourself.
$ErrorActionPreference = 'Stop'
$env:ADOFAI_LIVE_AUTO_ENABLE = if ($Manual) { '0' } else { '1' }
$DataDir = Join-Path $env:USERPROFILE '.dsh\adofai-cadence'
$Engine = Join-Path $PSScriptRoot 'engine\run-live.ps1'

if (-not (Test-Path -LiteralPath $Engine)) {
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue
    [void][System.Windows.Forms.MessageBox]::Show("找不到引擎脚本：$Engine")
    exit 1
}

try {
    & $Engine -DataDir $DataDir
} catch {
    try {
        Add-Content -LiteralPath (Join-Path $DataDir 'host-error.log') -Value ($_ | Out-String) -Encoding UTF8
    } catch { }
    exit 1
}
