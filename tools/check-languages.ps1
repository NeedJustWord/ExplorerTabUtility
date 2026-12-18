<#
.SYNOPSIS
    Checks the language files in ExplorerTabUtility\Languages and their use in the source code.

.DESCRIPTION
    Fails if
      - a file is not valid JSON or contains a text twice,
      - a language lacks texts of en.json, has unknown ones or uses other placeholders ({0}),
      - the app uses a text that is missing in en.json, or en.json contains a text that is not used,
      - Colors.xaml and Colors.Light.xaml do not contain the same keys.
    Called by installers\build-installer.ps1, i.e. also by the GitHub workflows.

.EXAMPLE
    .\tools\check-languages.ps1
#>
$ErrorActionPreference = 'Stop'
$app = Join-Path (Split-Path -Parent $PSScriptRoot) 'ExplorerTabUtility'
$problems = [System.Collections.Generic.List[string]]::new()

function Read-Text([string]$Path) { [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8) }

function Get-Placeholders([string]$Text) {
    ([regex]::Matches($Text, '\{\d+\}') | ForEach-Object { $_.Value } | Sort-Object -Unique) -join ' '
}

# --- Language files ---------------------------------------------------------
$languages = @{}
foreach ($file in Get-ChildItem (Join-Path $app 'Languages') -Filter '*.json') {
    $json = Read-Text $file.FullName
    try { $parsed = $json | ConvertFrom-Json }
    catch { $problems.Add("$($file.Name): $($_.Exception.Message)"); continue }

    $texts = [System.Collections.Generic.Dictionary[string, string]]::new()
    foreach ($property in $parsed.PSObject.Properties) { $texts[$property.Name] = [string]$property.Value }
    $languages[$file.BaseName] = $texts

    # ConvertFrom-Json silently keeps the last one
    [regex]::Matches($json, '(?m)^\s*"([^"]+)"\s*:') | ForEach-Object { $_.Groups[1].Value } | Group-Object |
        Where-Object Count -gt 1 | ForEach-Object { $problems.Add("$($file.Name): '$($_.Name)' exists $($_.Count) times") }
}
if (-not $languages.ContainsKey('en')) { throw "en.json is missing or invalid: $($problems -join '; ')" }
$english = $languages['en']

foreach ($code in $languages.Keys | Where-Object { $_ -ne 'en' } | Sort-Object) {
    $texts = $languages[$code]
    foreach ($key in $english.Keys) {
        if (-not $texts.ContainsKey($key) -or -not $texts[$key]) { $problems.Add("$code.json: '$key' is missing") }
        elseif ((Get-Placeholders $texts[$key]) -ne (Get-Placeholders $english[$key])) {
            $problems.Add("$code.json: '$key' needs the placeholders '$(Get-Placeholders $english[$key])'")
        }
    }
    foreach ($key in $texts.Keys) {
        if (-not $english.ContainsKey($key)) { $problems.Add("$code.json: '$key' does not exist in en.json") }
    }
}

# --- Use in the source code -------------------------------------------------
$used = [System.Collections.Generic.HashSet[string]]::new()
[void]$used.Add('LanguageName')
$sources = Get-ChildItem $app -Recurse -Include '*.xaml', '*.cs' | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
foreach ($source in $sources) {
    $pattern = if ($source.Extension -eq '.xaml') { '\{DynamicResource ([\w]+(?:\.[\w]+)+)\}' }
               else { '\b(?:Get|Find|Format)\("(\w+(?:\.\w+)+)"' }
    foreach ($match in [regex]::Matches((Read-Text $source.FullName), $pattern)) {
        $key = $match.Groups[1].Value
        [void]$used.Add($key)
        if (-not $english.ContainsKey($key)) { $problems.Add("$($source.Name): '$key' is missing in en.json") }
    }
}

# Enum values in lists, see LocalizedTextConverter
foreach ($enum in 'HotKeyAction', 'HotkeyScope', 'AppTheme') {
    $code = (Read-Text (Join-Path $app "Models\$enum.cs")) -replace '//.*', ''
    $body = [regex]::Match($code, "enum $enum\s*\{([^}]*)\}").Groups[1].Value
    $values = $body -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ }
    if (-not $values) { $problems.Add("$enum.cs: no values found") }
    foreach ($value in $values) {
        [void]$used.Add("$enum.$value")
        [void]$used.Add("$enum.$value.Description")
        if (-not $english.ContainsKey("$enum.$value")) { $problems.Add("$enum.cs: '$enum.$value' is missing in en.json") }
    }
}
foreach ($key in $english.Keys) { if (-not $used.Contains($key)) { $problems.Add("en.json: '$key' is not used") } }

# --- Themes -----------------------------------------------------------------
$colors = foreach ($name in 'Colors.xaml', 'Colors.Light.xaml') {
    , @([regex]::Matches((Read-Text (Join-Path $app "UI\Themes\$name")), 'x:Key="(\w+)"') | ForEach-Object { $_.Groups[1].Value })
}
Compare-Object $colors[0] $colors[1] | ForEach-Object {
    $problems.Add("'$($_.InputObject)' is only defined in $(if ($_.SideIndicator -eq '<=') { 'Colors.xaml' } else { 'Colors.Light.xaml' })")
}

if ($problems.Count) {
    $problems | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    throw "$($problems.Count) problem(s) in the language files or themes"
}
Write-Host "Languages: $(($languages.Keys | Sort-Object) -join ', ') ($($english.Count) texts each), themes OK"
