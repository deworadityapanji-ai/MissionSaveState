$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'MissionSaveState\MissionSaveState.csproj'
[xml]$projectInfo = Get-Content -LiteralPath $project -Raw
$version = [string]($projectInfo.Project.PropertyGroup.Version | Select-Object -First 1)
if ($version -notmatch '^\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?$') {
    throw 'Could not read a valid package version from MissionSaveState.csproj.'
}

& (Join-Path $PSScriptRoot 'build.ps1') -Configuration Release

$dll = Join-Path $root 'MissionSaveState\bin\Release\netstandard2.1\MissionSaveState.dll'
$readme = Join-Path $root 'README.md'
$dist = Join-Path $root 'dist'
$null = [System.IO.Directory]::CreateDirectory($dist)
if ((Get-Item -LiteralPath $dist).Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
    throw 'The dist folder must be inside the project.'
}
$target = Join-Path $dist "MissionSaveState-$version.zip"
$temporary = Join-Path $dist ("package-{0}.tmp" -f [Guid]::NewGuid().ToString('N'))

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
try {
    $zip = [System.IO.Compression.ZipFile]::Open($temporary, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $null = [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $dll, 'BepInEx/plugins/MissionSaveState/MissionSaveState.dll')
        $null = [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $readme, 'README.md')
    }
    finally {
        $zip.Dispose()
    }

    if ([System.IO.File]::Exists($target)) {
        [System.IO.File]::Replace($temporary, $target, [System.Management.Automation.Language.NullString]::Value)
    }
    else {
        [System.IO.File]::Move($temporary, $target)
    }
    Write-Output "Packaged $target"
}
finally {
    if ([System.IO.File]::Exists($temporary)) {
        Remove-Item -LiteralPath $temporary
    }
}
