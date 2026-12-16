param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [string]$Version = "",
    [switch]$SingleFile,
    [switch]$NoZip,
    [switch]$Installer
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$ArtifactsDir = Join-Path $RepoRoot "artifacts"
$OutDir = Join-Path $ArtifactsDir "S3Pane-$Runtime"
$ZipPath = Join-Path $ArtifactsDir "S3Pane-$Runtime.zip"

if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    if (Test-Path $propsPath) {
        [xml]$propsXml = Get-Content $propsPath
        $Version = ($propsXml.Project.PropertyGroup.Version | Select-Object -First 1)
    }
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = "1.0.0"
    }
}

if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$singleFileArg = if ($SingleFile) { "true" } else { "false" }

Write-Host "==> Publishing S3Pane Desktop ($Runtime, v$Version, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\S3Pane.App\S3Pane.App.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:Version=$Version `
    -p:PublishSingleFile=$singleFileArg `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $OutDir `
    -m:1 -p:UseSharedCompilation=false

if ($LASTEXITCODE -ne 0) { throw "S3Pane.App publish failed." }

Write-Host "==> Publishing s3pane-cli ($Runtime, v$Version, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\S3Pane.Cli\S3Pane.Cli.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:Version=$Version `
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

if ($Installer) {
    $issPath = Join-Path $RepoRoot "installer\windows\S3Pane.iss"
    if (-not (Test-Path $issPath)) {
        throw "Inno Setup script not found at $issPath"
    }

    $isccCmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    $isccPath = if ($isccCmd) { $isccCmd.Source } else { $null }
    if (-not $isccPath) {
        $candidates = @(
            "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
            "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        )
        $isccPath = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    }

    if (-not $isccPath) {
        throw "Inno Setup 6 (ISCC.exe) not found. Install it via 'choco install innosetup -y' or 'winget install JRSoftware.InnoSetup'."
    }

    $setupBaseName = "S3Pane-Setup-$Runtime"
    Write-Host "==> Building Windows Installer ($setupBaseName.exe) with $isccPath..." -ForegroundColor Cyan
    & $isccPath `
        "/DMyAppVersion=$Version" `
        "/DSourceDir=$OutDir" `
        "/DOutputDir=$ArtifactsDir" `
        "/DOutputBaseFilename=$setupBaseName" `
        $issPath

    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed with exit code $LASTEXITCODE." }
    Write-Host "==> Installer created: $(Join-Path $ArtifactsDir "$setupBaseName.exe")" -ForegroundColor Green
}

Write-Host "==> Publish complete! Output: $OutDir" -ForegroundColor Green
