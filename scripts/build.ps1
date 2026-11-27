param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\MissionSaveState\MissionSaveState.csproj'
dotnet build $project -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
