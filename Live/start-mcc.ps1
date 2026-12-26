[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9.-]+$')][string]$ServerHost,
    [ValidateRange(1,65535)][int]$Port = 25565,
    [ValidateRange(1024,65535)][int]$BridgePort = 18765,
    [switch]$EnableActions, [switch]$ReadOnly
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$file=Join-Path $root 'data/local/brain.env'
if (!(Test-Path -LiteralPath $file)) {throw 'Run python -B setup.py --player YourBot --owner YourName first.'}
function Read-PlayerSetting([string]$key) {
    $line=@(Get-Content -LiteralPath $file -Encoding UTF8|Where-Object {$_ -match "^$key="})
    if ($line.Count -ne 1 -or $line[0] -cnotmatch ('^'+$key+'=([a-zA-Z0-9_]{1,16})$')) {throw "Invalid $key in brain.env"}
    $Matches[1]
}
$bot=Read-PlayerSetting 'BOT_NAME'
$owner=Read-PlayerSetting 'OWNER_PLAYERS'
if ($bot -eq $owner -or ($EnableActions -and $ReadOnly)) {throw 'Conflicting setup or flags'}
$token=Join-Path $root '.research/stage0/manual/fml17-bridge.json'
if (Test-Path -LiteralPath $token) {throw 'Bridge token already exists. Check for a running MCC before restarting.'}
$optional=@{}
$catalog=Join-Path $root 'data/local/gtnh-2.9.3-zh_CN.catalog.json'
if (Test-Path -LiteralPath $catalog) { $optional.Catalog=$catalog }
& (Join-Path $root 'tools/mcc-stage0.ps1') -ServerHost $ServerHost -Port $Port -Player $bot -Connect -ReadInventory -ReadWorld -ReadEntities -BridgePort $BridgePort -BridgeTokenFile $token @optional -EnableActions:$EnableActions
