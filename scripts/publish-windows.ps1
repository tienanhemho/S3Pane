param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [switch]$SingleFile,
    [switch]$NoZip
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$OutDir = Join-Path $RepoRoot "artifacts\S3Pane-$Runtime"
$ZipPath = Join-Path $RepoRoot "artifacts\S3Pane-$Runtime.zip"

if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$singleFileArg = if ($SingleFile) { "true" } else { "false" }

Write-Host "==> Publishing S3Pane Desktop ($Runtime, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\S3Pane.App\S3Pane.App.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=$singleFileArg `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $OutDir `
    -m:1 -p:UseSharedCompilation=false

if ($LASTEXITCODE -ne 0) { throw "S3Pane.App publish failed." }

Write-Host "==> Publishing s3pane-cli ($Runtime, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\S3Pane.Cli\S3Pane.Cli.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $OutDir `
    -m:1 -p:UseSharedCompilation=false

if ($LASTEXITCODE -ne 0) { throw "S3Pane.Cli publish failed." }

if (-not $NoZip) {
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    Write-Host "==> Creating portable archive: $ZipPath" -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $OutDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal
}

Write-Host "==> Publish complete! Output: $OutDir" -ForegroundColor Green
