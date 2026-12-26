# Run in a child pwsh process. Build by default, connect only with -Connect.
[CmdletBinding()]
param(
    [switch]$Connect,
    [switch]$Rebuild,
    [switch]$Test,
    [switch]$ReadInventory,
    [switch]$ReadWorld,
    [switch]$ReadEntities,
    [switch]$EnableActions,
    [switch]$Stationary,
    [ValidateRange(0,65535)][int]$BridgePort = 0,
    [string]$BridgeTokenFile,
    [string]$Catalog,
    [string]$Lookup,
    [int]$Damage = 0,
    [switch]$HasNbt,
    [string]$ServerHost,
    [ValidateRange(1,65535)][int]$Port = 25565,
    [ValidatePattern('^[a-zA-Z0-9_]{3,16}$')][string]$Player = 'MyCompanion'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$resolvedCatalog = ''
if (![string]::IsNullOrWhiteSpace($Catalog)) {
    $resolvedCatalog = if ([System.IO.Path]::IsPathRooted($Catalog)) {
        [System.IO.Path]::GetFullPath($Catalog)
    } else {
        [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $Catalog))
    }
}
$resolvedBridgeTokenFile = ''
if (![string]::IsNullOrWhiteSpace($BridgeTokenFile)) {
    $resolvedBridgeTokenFile = if ([System.IO.Path]::IsPathRooted($BridgeTokenFile)) {
        [System.IO.Path]::GetFullPath($BridgeTokenFile)
    } else {
        [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $BridgeTokenFile))
    }
}
$stage = Join-Path $root '.research/stage0'
$repo = Join-Path $root 'MCC'
$run = Join-Path $stage 'manual'
$client = Join-Path $stage 'build/MinecraftClient/bin/Release/net10.0/MinecraftClient.dll'
$config = Join-Path $run 'offline.ini'
$paths = @{
    TEMP='tmp'; TMP='tmp'; TMPDIR='tmp'; MCC_BUILD_ROOT='build'
    NUGET_PACKAGES='packages'; NUGET_HTTP_CACHE_PATH='nuget-http'
    NUGET_PLUGINS_CACHE_PATH='plugins'; NUGET_SCRATCH='scratch'
    DOTNET_CLI_HOME='dotnet'; DOTNET_BUNDLE_EXTRACT_BASE_DIR='dotnet-bundle'
}
$settings = @{
    DOTNET_CLI_TELEMETRY_OPTOUT='1'; DOTNET_NOLOGO='1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true'
}
foreach ($key in $paths.Keys) { $settings[$key] = Join-Path $stage $paths[$key] }
$previous = @{}
Push-Location $root
try {
    foreach ($key in $settings.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $settings[$key], 'Process')
    }
    New-Item -ItemType Directory -Force -Path $run,$env:TEMP | Out-Null
    if (!(Test-Path "$repo/MinecraftClient/MinecraftClient.csproj")) { throw 'MCC checkout missing. See README.md' }
    if ($Test -or $Rebuild -or (!$Connect -and !$Lookup) -or !(Test-Path $client)) {
        if (!(Test-Path "$repo/ConsoleInteractive/ConsoleInteractive/ConsoleInteractive/ConsoleInteractive.csproj")) {
            git -C $repo submodule update --init --recursive --depth 1
            if ($LASTEXITCODE) { throw 'Submodule initialization failed.' }
        }
        if ($Test) {
            dotnet test "$repo/MinecraftClient.Tests/MinecraftClient.Tests.csproj" -c Release -p:UseSharedCompilation=false
            if ($LASTEXITCODE) { throw 'MCC tests failed.' }
        } else {
            dotnet build "$repo/MinecraftClient/MinecraftClient.csproj" -c Release -p:UseSharedCompilation=false
            if ($LASTEXITCODE) { throw 'MCC build failed.' }
        }
    }
    if ($Player -notmatch '^[A-Za-z0-9_]{1,16}$') { throw 'Invalid offline player name.' }
    if ($ServerHost) {
        if ($ServerHost -notmatch '^[a-zA-Z0-9.-]+$') { throw 'Supply a DNS hostname or IPv4 address without the port.' }
        @"
[Main.General]
Account = { Login = "$Player", Password = "-" }
Server = { Host = "$ServerHost", Port = $Port }
AccountType = "mojang"
Method = "mcc"

[Main.Advanced]
Language = "en_us"
EnableSentry = false
PlayerHeadAsIcon = false
ShowGithubStarReminder = false
EnableForge = "auto"
MinecraftVersion = "auto"
ResolveSrvRecords = "no"
TerrainAndMovements = false
InventoryHandling = false
EntityHandling = false
LoadResourcePackTranslations = false
LoadForgeModTranslations = false
AutoDiscoverForgeModTranslationSources = false
ExitOnFailure = true
AutoRespawn = false
SessionCache = "none"
ProfileKeyCache = "none"

[Logging]
DebugMessages = true
PacketDebugMessages = false
LogToFile = false

[ChatBot.AutoRelog]
Enabled = false

[ChatBot.McpServer]
Enabled = false
"@ | Set-Content -LiteralPath $config -Encoding utf8NoBOM
    }
    if ($Lookup) {
        $lookupArgs = @('--fml17-lookup', "--catalog=$resolvedCatalog", "--name=$Lookup", "--damage=$Damage")
        if ($HasNbt) { $lookupArgs += '--nbt' }
        dotnet $client @lookupArgs
        if ($LASTEXITCODE) { throw "Offline item lookup exited with code $LASTEXITCODE" }
        return
    }
    if ($Connect) {
        if (!(Test-Path $config)) { throw 'First run requires -ServerHost and -Port. See README.md' }
        Set-Location -LiteralPath $run
        # MCC persists CLI overrides in its ini. Explicitly pass every stage1/stage2 option on every run.
        $inventoryMode = if ($ReadInventory -or $Stationary -or $EnableActions) { 'gtnh' } else { 'off' }
        $worldMode = if ($ReadWorld -or $EnableActions) { 'gtnh' } else { 'off' }
        $entitiesMode = if ($ReadEntities -or $EnableActions) { 'gtnh' } else { 'off' }
        $actions = if ($EnableActions) { 'true' } else { 'false' }
        $idle = if ($Stationary) { 'true' } else { 'false' }
        $options = @(
            "--Main.Advanced.Fml17Inventory=$inventoryMode",
            "--Main.Advanced.Fml17World=$worldMode",
            "--Main.Advanced.Fml17Entities=$entitiesMode",
            "--Main.Advanced.Fml17Actions=$actions",
            "--Main.Advanced.Fml17Stationary=$idle",
            "--Main.Advanced.Fml17BridgePort=$BridgePort",
            "--Main.Advanced.Fml17BridgeTokenFile=$resolvedBridgeTokenFile",
            "--Main.Advanced.Fml17ItemCatalog=$resolvedCatalog"
        )
        dotnet $client offline.ini @options BasicIO-NoColor
        if ($LASTEXITCODE) { throw "MCC exited with code $LASTEXITCODE" }
    }
} finally {
    Pop-Location
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
}
