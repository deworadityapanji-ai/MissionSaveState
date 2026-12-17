param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Nuclear Option'
)
$ErrorActionPreference = 'Stop'
if (Get-Process NuclearOption -ErrorAction SilentlyContinue) { throw 'Nuclear Option is running: close it before installing.' }

$dll = Join-Path $PSScriptRoot "..\MissionSaveState\bin\$Configuration\netstandard2.1\MissionSaveState.dll"
if (-not (Test-Path $dll)) { throw "Not built yet: $dll" }

$target = Join-Path $GameDir 'BepInEx\plugins\MissionSaveState'
New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item $dll $target -Force
$installed = Get-Item (Join-Path $target 'MissionSaveState.dll')
"Installed $($installed.FullName) ($($installed.LastWriteTime))"
