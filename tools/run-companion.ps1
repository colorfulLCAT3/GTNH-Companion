# Launch MCC (in a visible desktop console window) with the loopback bridge, then start the Python companion brain.
[CmdletBinding()]
param(
    [int]$BridgePort = 18765,
    [string]$Catalog = 'data/local/gtnh-2.9.3-zh_CN.catalog.json',
    [string]$EnvFile = 'data/local/brain.env',
    [switch]$ReadOnly,
    [string]$OnceChat
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$tokenFile = Join-Path $root '.research/stage0/manual/fml17-bridge.json'
if (Test-Path -LiteralPath $tokenFile) {
    Remove-Item -LiteralPath $tokenFile -Force
}

$catalogPath = if ([System.IO.Path]::IsPathRooted($Catalog)) { $Catalog } else { Join-Path $root $Catalog }
$envPath = if ([System.IO.Path]::IsPathRooted($EnvFile)) { $EnvFile } else { Join-Path $root $EnvFile }

$mccArgs = @(
    '-NoExit',
    '-File', (Join-Path $root 'tools/mcc-stage0.ps1'),
    '-Connect',
    '-ReadInventory',
    '-ReadWorld',
    '-ReadEntities',
    '-BridgePort', "$BridgePort",
    '-BridgeTokenFile', $tokenFile
)
if (-not $ReadOnly) {
    $mccArgs += '-EnableActions'
}
if (Test-Path -LiteralPath $catalogPath) {
    $mccArgs += @('-Catalog', $catalogPath)
}

Write-Host "[companion] Launching visible MCC console window (127.0.0.1:$BridgePort)..."
$mccProc = Start-Process -FilePath 'pwsh' -ArgumentList $mccArgs -WorkingDirectory $root -PassThru

Write-Host "[companion] Waiting for MCC bridge token file..."
$brainArgs = @('-B', '-m', 'brain.run_brain', '--env', $envPath, '--token-file', $tokenFile, '--wait-bridge', '45')
if ($OnceChat) {
    $brainArgs += @('--once-chat', $OnceChat)
}

Push-Location $root
try {
    & python @brainArgs
    if ($LASTEXITCODE) { throw "Brain exited with code $LASTEXITCODE" }
} finally {
    Pop-Location
}
