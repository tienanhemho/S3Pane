param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [string]$Version = "",
    [switch]$SingleFile,
    [switch]$FrameworkDependent,
    [switch]$Trimmed,
    [switch]$NoZip,
    [switch]$Installer
)

$ErrorActionPreference = "Stop"
if ($Trimmed -and $FrameworkDependent) {
    throw "-Trimmed cannot be combined with -FrameworkDependent (Lite builds already exclude the .NET runtime)."
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$ArtifactsDir = Join-Path $RepoRoot "artifacts"
$EditionSuffix = if ($FrameworkDependent) { "-lite" } else { "" }
$OutDir = Join-Path $ArtifactsDir "S3Pane-$Runtime$EditionSuffix"
$ZipPath = Join-Path $ArtifactsDir "S3Pane-$Runtime$EditionSuffix.zip"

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

$selfContainedArg = if ($FrameworkDependent) { "false" } else { "true" }
# Option A for -Trimmed: both executables use compressed single-file managed bundles with loose native DLLs
# (avoids trimmed System.Private.CoreLib.dll collisions between App & CLI AND avoids %TEMP% native extraction).
$useSingleFile = $SingleFile -or $Trimmed
$singleFileArg = if ($useSingleFile) { "true" } else { "false" }
$compressSingleFileArg = if ($useSingleFile) { "true" } else { "false" }
$extractNativeArg = if ($SingleFile -and -not $Trimmed) { "true" } else { "false" }
$trimmedArg = if ($Trimmed) { "true" } else { "false" }
$editionLabel = if ($FrameworkDependent) {
    "framework-dependent Lite (requires .NET 10)"
} elseif ($Trimmed) {
    "self-contained Trimmed Standalone (TrimMode=partial, compressed single-file + loose natives)"
} else {
    "self-contained Standalone (shared runtime)"
}

Write-Host "==> Publishing S3Pane Desktop ($Runtime, v$Version, $editionLabel)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\S3Pane.App\S3Pane.App.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained $selfContainedArg `
    -p:Version=$Version `
    -p:PublishTrimmed=$trimmedArg `
    -p:PublishSingleFile=$singleFileArg `
    -p:EnableCompressionInSingleFile=$compressSingleFileArg `
    -p:IncludeNativeLibrariesForSelfExtract=$extractNativeArg `
    -p:SatelliteResourceLanguages=en `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $OutDir `
    -m:1 -p:UseSharedCompilation=false

if ($LASTEXITCODE -ne 0) { throw "S3Pane.App publish failed." }

Write-Host "==> Publishing s3pane-cli ($Runtime, v$Version, $editionLabel)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\S3Pane.Cli\S3Pane.Cli.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained $selfContainedArg `
    -p:Version=$Version `
    -p:PublishTrimmed=$trimmedArg `
    -p:PublishSingleFile=$singleFileArg `
    -p:EnableCompressionInSingleFile=$compressSingleFileArg `
    -p:IncludeNativeLibrariesForSelfExtract=$extractNativeArg `
    -p:SatelliteResourceLanguages=en `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $OutDir `
    -m:1 -p:UseSharedCompilation=false

if ($LASTEXITCODE -ne 0) { throw "S3Pane.Cli publish failed." }

# Remove stray native PDB files bundled by third-party NuGet native assets (e.g. libSkiaSharp.pdb, libHarfBuzzSharp.pdb)
Get-ChildItem -Path $OutDir -Recurse -Filter "*.pdb" -File -ErrorAction SilentlyContinue | Remove-Item -Force

$folderSizeMb = [Math]::Round(((Get-ChildItem -Path $OutDir -Recurse -File | Measure-Object -Property Length -Sum).Sum / 1MB), 1)
Write-Host "==> Published folder size: $folderSizeMb MB ($OutDir)" -ForegroundColor Green

if (-not $NoZip) {
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    Write-Host "==> Creating portable archive: $ZipPath" -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $OutDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal
    $zipSizeMb = [Math]::Round(((Get-Item $ZipPath).Length / 1MB), 1)
    Write-Host "==> Portable archive size: $zipSizeMb MB" -ForegroundColor Green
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

    $setupBaseName = "S3Pane-Setup-$Runtime$EditionSuffix"
    Write-Host "==> Building Windows Installer ($setupBaseName.exe) with $isccPath..." -ForegroundColor Cyan
    & $isccPath `
        "/DMyAppVersion=$Version" `
        "/DSourceDir=$OutDir" `
        "/DOutputDir=$ArtifactsDir" `
        "/DOutputBaseFilename=$setupBaseName" `
        $issPath

    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed with exit code $LASTEXITCODE." }
    $setupPath = Join-Path $ArtifactsDir "$setupBaseName.exe"
    $setupSizeMb = [Math]::Round(((Get-Item $setupPath).Length / 1MB), 1)
    Write-Host "==> Installer created: $setupPath ($setupSizeMb MB)" -ForegroundColor Green
}

Write-Host "==> Publish complete! Output: $OutDir" -ForegroundColor Green
