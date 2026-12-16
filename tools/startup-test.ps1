<#
.SYNOPSIS
    Startet ExplorerTabUtility, prüft, dass es ohne Absturz läuft, und beendet es wieder.

.DESCRIPTION
    Wird lokal und im CI (build.yml / release.yml) genutzt. Schlägt fehl, wenn sich der Prozess
    innerhalb von -Seconds selbst beendet (Absturz, fehlende Runtime, fehlende DLL ...).
    Eine bereits laufende Instanz wird vorher nicht angetastet: dann bricht der Test ab, weil die
    App nur einmal laufen darf.

.EXAMPLE
    .\tools\startup-test.ps1 -Exe .\artifacts\...\ExplorerTabUtility\ExplorerTabUtility.exe
#>
param(
    [Parameter(Mandatory)][string]$Exe,
    [int]$Seconds = 10
)

$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
$name = [IO.Path]::GetFileNameWithoutExtension($Exe)

if (Get-Process $name -ErrorAction SilentlyContinue) {
    throw "$name läuft bereits – bitte erst beenden (die App erlaubt nur eine Instanz)."
}

Write-Host "Starttest: $Exe ($Seconds s)"
$process = Start-Process $Exe -PassThru
try {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        if ($process.HasExited) {
            throw "$name hat sich nach dem Start beendet (Exitcode $($process.ExitCode))."
        }
    }
    Write-Host "OK: $name läuft nach $Seconds s noch." -ForegroundColor Green
}
finally {
    if (-not $process.HasExited) {
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit(5000) | Out-Null
    }
}
