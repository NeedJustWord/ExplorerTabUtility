<#
.SYNOPSIS
  Sucht neue Versionen und bekannte Schwachstellen der verwendeten NuGet-Pakete und GitHub-Actions sowie neue
  Releases beobachteter Repos und schreibt einen Bericht als Markdown. Ändert nichts am Projekt.
.EXAMPLE
  ./.github/scripts/check-dependencies.ps1 -Report report.md
#>
param([string]$Report = 'dependency-report.md')

$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../.."
$project = Join-Path $root 'ExplorerTabUtility/ExplorerTabUtility.csproj'

# Pakete, die bei ihrer Hauptversion bleiben sollen
$sameMajorOnly = @{ 'System.Text.Json' = 'passend zu .NET 10' }

# Repos ohne direkte Paketabhängigkeit. "Seen" nach dem Ansehen eines neuen Release hier hochsetzen.
$watched = @(
    @{ Repo = 'ravibpatel/AutoUpdater.NET'; Seen = 'v1.9.3'; Why = 'Original von Autoupdater.NET.Extended, Korrekturen kommen dort nicht automatisch an' }
    @{ Repo = 'w4po/ExplorerTabUtility'; Seen = 'v2.5.0'; Why = 'ursprüngliches Projekt' }
)

# Nur diese Workflows laufen in diesem Repo
$workflows = 'build.yml', 'release.yml', 'dependency-check.yml'

function Get-Packages([string[]]$Options) {
    $output = dotnet list $project package @Options --format json
    if ($LASTEXITCODE -ne 0) { throw "dotnet list package $Options`: $($output -join "`n")" }
    foreach ($framework in ($output -join "`n" | ConvertFrom-Json).projects.frameworks) {
        @($framework.topLevelPackages) + @($framework.transitivePackages) | Where-Object { $_ }
    }
}

function Get-LatestRelease([string]$Repo) {
    $json = gh api "repos/$Repo/releases/latest" 2>&1
    if ($LASTEXITCODE -eq 0) { return $json -join "`n" | ConvertFrom-Json }
    if ("$json" -match 'HTTP 404') { return $null } # Keine Releases
    throw "GitHub-Abfrage für $Repo fehlgeschlagen: $json"
}

dotnet restore $project | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'dotnet restore fehlgeschlagen' }

$sections = @()

# Schwachstellen und abgekündigte Pakete, auch indirekte
$problems = @()
foreach ($package in Get-Packages '--vulnerable', '--include-transitive') {
    foreach ($v in $package.vulnerabilities) { $problems += "- **$($package.id) $($package.resolvedVersion)**: Schwachstelle ($($v.severity)) $($v.advisoryurl)" }
}
foreach ($package in Get-Packages '--deprecated', '--include-transitive') {
    $problems += "- **$($package.id) $($package.resolvedVersion)**: abgekündigt ($($package.deprecationReasons -join ', '))"
}
if ($problems) { $sections += "## Schwachstellen und abgekündigte Pakete`n`n$(($problems | Sort-Object -Unique) -join "`n")" }

# Neue Versionen der direkt verwendeten Pakete
$updates = @(Get-Packages '--outdated' | Where-Object { !$sameMajorOnly.ContainsKey($_.id) }) +
           @(Get-Packages '--outdated', '--highest-minor' | Where-Object { $sameMajorOnly.ContainsKey($_.id) })
$rows = $updates | Where-Object { $_.latestVersion -as [version] -and [version]$_.latestVersion -gt [version]($_.resolvedVersion -replace '-.*') } |
    Sort-Object id -Unique | ForEach-Object {
        "| [$($_.id)](https://www.nuget.org/packages/$($_.id)) | $($_.resolvedVersion) | $($_.latestVersion) | $($sameMajorOnly[$_.id]) |"
    }
if ($rows) { $sections += "## NuGet-Pakete`n`n| Paket | Verwendet | Neu | Hinweis |`n|---|---|---|---|`n$($rows -join "`n")" }

# GitHub-Actions: nur neue Hauptversionen, kleinere kommen über das Tag (z. B. v7) von selbst
$actions = foreach ($workflow in $workflows) {
    $file = Join-Path $root ".github/workflows/$workflow"
    if (Test-Path $file) {
        [regex]::Matches((Get-Content $file -Raw), '(?m)^\s*(?:-\s*)?uses:\s*([\w.-]+/[\w.-]+)[^@\s]*@v(\d+)') |
            ForEach-Object { [pscustomobject]@{ Repo = $_.Groups[1].Value; Major = [int]$_.Groups[2].Value } }
    }
}
$rows = foreach ($action in $actions | Sort-Object Repo, Major -Unique) {
    $latest = Get-LatestRelease $action.Repo
    if ($latest.tag_name -match '^v?(\d+)' -and [int]$Matches[1] -gt $action.Major) {
        "| $($action.Repo) | v$($action.Major) | [$($latest.tag_name)]($($latest.html_url)) |"
    }
}
if ($rows) { $sections += "## GitHub-Actions`n`n| Action | Verwendet | Neu |`n|---|---|---|`n$($rows -join "`n")" }

# Beobachtete Repos
$rows = foreach ($entry in $watched) {
    $latest = Get-LatestRelease $entry.Repo
    if ($latest -and $latest.tag_name -ne $entry.Seen) {
        "- **$($entry.Repo)**: [$($latest.tag_name)]($($latest.html_url)) statt $($entry.Seen) – $($entry.Why)"
    }
}
if ($rows) { $sections += "## Beobachtete Repos`n`n$($rows -join "`n")" }

$found = $sections.Count -gt 0
$text = if ($found) { $sections -join "`n`n" } else { 'Alles aktuell, keine bekannten Schwachstellen.' }
Set-Content $Report $text -Encoding utf8
Write-Host $text
if ($env:GITHUB_OUTPUT) { "found=$("$found".ToLower())" >> $env:GITHUB_OUTPUT }
