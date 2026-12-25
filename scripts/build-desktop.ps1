param(
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "desktop\ModdeckDesktop\ModdeckDesktop.csproj"
if (-not $OutputDir) { $OutputDir = Join-Path $root "downloads" }
$stage = Join-Path $env:TEMP "moddeck-publish"

if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
Write-Host "Publishing ModdeckDesktop (win-x64, self-contained, single file)..."
dotnet publish $project `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -o $stage `
    -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$exe = Join-Path $stage "ModdeckDesktop.exe"
if (-not (Test-Path $exe)) { throw "Publish succeeded but ModdeckDesktop.exe was not produced." }

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$dest = Join-Path $OutputDir "ModdeckDesktop.exe"
Copy-Item $exe $dest -Force
$item = Get-Item $dest
Write-Host ("Done: {0} ({1:N1} MB)" -f $item.FullName, ($item.Length / 1MB))
