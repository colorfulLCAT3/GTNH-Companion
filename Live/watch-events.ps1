[CmdletBinding()]
param([double]$TimeoutSec=0)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $root
try {
    $env:TMP=$env:TEMP=$env:TMPDIR=(New-Item -ItemType Directory -Force .research/tmp).FullName
    python -B -X utf8 -m brain.watch_events --repo-root $root --mirror-notes (Join-Path $PSScriptRoot 'notes.md') --timeout "$TimeoutSec"
    exit $LASTEXITCODE
} finally {Pop-Location}
