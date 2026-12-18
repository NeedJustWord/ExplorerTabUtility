<#
.SYNOPSIS
    Builds all release packages (ZIPs), the Inno Setup installer and SHA256SUMS.txt.

.DESCRIPTION
    Same script locally and in CI (.github/workflows/build.yml and release.yml):
      0. Runs the regression tests (tests\NavigationCompletion.Tests.csproj) and checks the language files (tools\check-languages.ps1).
      1. Publishes net10.0-windows and net481 for x64, x86 and arm64 via MSBuild
         (the version is passed in, so a release tag vX.Y.Z decides the version).
      2. Creates the release ZIPs (root folder "ExplorerTabUtility") and an extracted
         copy next to each ZIP (consumed by installer.iss) in -ArtifactsDir.
      3. Optional (-Smoke): startup test of the x64 builds (tools\startup-test.ps1).
      4. Compiles installers\installer.iss with ISCC.
      5. Copies the release files (ZIPs + Setup.exe) to -OutDir\dist and writes SHA256SUMS.txt.
    No code signing.

.EXAMPLE
    .\installers\build-installer.ps1                          # version from the .csproj
    .\installers\build-installer.ps1 -Version v2.6.0-beta.1 -Smoke
#>
param(
    [string]$Version,
    [string[]]$Architectures = @('x64', 'x86', 'arm64'),
    [string]$ArtifactsDir,
    [string]$OutDir,
    [switch]$Smoke
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectName = 'ExplorerTabUtility'
$projectFile = Join-Path $repoRoot "$projectName\$projectName.csproj"
if (-not $ArtifactsDir) { $ArtifactsDir = Join-Path $repoRoot 'artifacts' }
if (-not $OutDir) { $OutDir = $repoRoot }
$distDir = Join-Path $OutDir 'dist'

if (-not $Version) {
    $csprojVersion = ([xml](Get-Content $projectFile)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $Version = "v$csprojVersion"
}
if (-not $Version.StartsWith('v')) { $Version = "v$Version" }
if ($Version -notmatch '^v(\d+\.\d+\.\d+)(-[0-9A-Za-z.-]+)?$') { throw "Version '$Version' does not match vX.Y.Z[-suffix]" }
$semVer = $Version.Substring(1)       # 2.6.0-beta.1 -> NuGet/Informational version
$numericVersion = $Matches[1]          # 2.6.0        -> File/Assembly version
Write-Host "Building $projectName $Version" -ForegroundColor Cyan

# --- Locate tools -----------------------------------------------------------
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = $null
if (Test-Path $vswhere) {
    $msbuild = & $vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
}
if (-not $msbuild) { $msbuild = (Get-Command msbuild -ErrorAction SilentlyContinue).Source }
if (-not $msbuild) { throw 'MSBuild not found. Install Visual Studio (Build Tools) with the .NET desktop workload.' }

$iscc = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found. Install it e.g. with: winget install JRSoftware.InnoSetup' }

# --- Regression tests -------------------------------------------------------
Write-Host 'Running regression tests...' -ForegroundColor Cyan
& dotnet run --project (Join-Path $repoRoot 'tests\NavigationCompletion.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Regression tests failed' }
& (Join-Path $repoRoot 'tools\check-languages.ps1')

# --- Build ------------------------------------------------------------------
foreach ($dir in $ArtifactsDir, $distDir) {
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item $dir -ItemType Directory | Out-Null
}
$publishRoot = Join-Path $repoRoot 'publish'
$smokeExes = @()

foreach ($framework in @('net10.0-windows', 'net481')) {
    $frameworkName = if ($framework -eq 'net10.0-windows') { 'Net10.0_FrameworkDependent' } else { 'NetFW4.8.1' }

    foreach ($arch in $Architectures) {
        $publishDir = Join-Path $publishRoot "$framework\$arch"
        if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
        Write-Host "  -> $framework / $arch" -ForegroundColor Yellow
        # Build output goes to %TEMP%: sync clients (OneDrive) lock freshly written files in bin\ and
        # make the Publish target fail (deps.json is written twice). Retries cover remaining hiccups.
        $outputPath = Join-Path ([IO.Path]::GetTempPath()) "$projectName-build\$framework\$arch\"
        for ($attempt = 1; ; $attempt++) {
            & $msbuild $projectFile /restore /t:Publish /p:Configuration=Release "/p:OutputPath=$outputPath" `
                /p:TargetFramework=$framework /p:RuntimeIdentifier=win-$arch `
                "/p:Version=$semVer" "/p:FileVersion=$numericVersion.0" "/p:AssemblyVersion=$numericVersion.0" `
                "/p:PublishDir=$publishDir\" /p:DebugType=none /v:minimal /nologo
            if ($LASTEXITCODE -eq 0) { break }
            if ($attempt -ge 3) { throw "MSBuild failed for $framework / $arch" }
            Write-Warning "MSBuild failed for $framework / $arch (attempt $attempt of 3) - retrying in 5 s..."
            Start-Sleep -Seconds 5
        }

        $baseName = "${projectName}_${Version}_${arch}_${frameworkName}"
        $stageDir = Join-Path $ArtifactsDir $baseName
        $appDir = Join-Path $stageDir $projectName
        New-Item $appDir -ItemType Directory -Force | Out-Null
        Copy-Item "$publishDir\*" $appDir -Recurse -Force

        Compress-Archive -Path "$stageDir\*" -DestinationPath (Join-Path $ArtifactsDir "$baseName.zip") -Force

        if ($arch -eq 'x64') { $smokeExes += Join-Path $appDir "$projectName.exe" }
    }
}

# --- Startup tests ----------------------------------------------------------
if ($Smoke) {
    if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
        Write-Warning "Startup tests skipped: they need an x64 machine (this is $env:PROCESSOR_ARCHITECTURE)."
    }
    else {
        foreach ($exe in $smokeExes) {
            & (Join-Path $repoRoot 'tools\startup-test.ps1') -Exe $exe -Seconds 10
        }
    }
}

# --- Installer --------------------------------------------------------------
Write-Host 'Compiling installer...' -ForegroundColor Cyan
Push-Location $PSScriptRoot
try {
    # /Q: only warnings and errors
    & $iscc /Q "/DMyAppVersion=$Version" "/DSourceDir=$ArtifactsDir" 'installer.iss' | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'ISCC failed' }
}
finally { Pop-Location }

# --- dist + checksums -------------------------------------------------------
Get-ChildItem -LiteralPath $ArtifactsDir -File |
    Where-Object { $_.Extension -in '.zip', '.exe' } |
    Copy-Item -Destination $distDir

$sums = Get-ChildItem $distDir -File | Sort-Object Name | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
}
Set-Content (Join-Path $distDir 'SHA256SUMS.txt') $sums -Encoding ascii

Write-Host ''
Write-Host "Done. Release files in $distDir" -ForegroundColor Green
Get-ChildItem $distDir -File |
    Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 2) } } |
    Format-Table -AutoSize | Out-Host
