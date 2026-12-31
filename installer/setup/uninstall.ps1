# Treiber-Wächter – Deinstallation
#Requires -Version 5.1
# -Still: aufgerufen von Deinstallieren.exe, ohne Rückfragen. Der Grund eines Fehlers steht danach in -Fehlerdatei.
param([switch]$Still, [switch]$DatenLoeschen, [string]$Fehlerdatei)
$ErrorActionPreference = 'Stop'

$istAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $istAdmin -and -not $Still) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    exit
}

try {
    $dienstName = 'TreiberWaechter'
    $ziel = Join-Path $env:ProgramFiles 'TreiberWaechter'
    $daten = Join-Path $env:ProgramData 'TreiberWaechter'
    Set-Location $env:SystemRoot

    Write-Host 'Treiber-Wächter wird entfernt …'
    Get-Process -Name 'TreiberWaechter' -ErrorAction SilentlyContinue | Stop-Process -Force
    $dienst = Get-Service -Name $dienstName -ErrorAction SilentlyContinue
    if ($dienst) {
        if ($dienst.Status -ne 'Stopped') { Stop-Service -Name $dienstName -Force; $dienst.WaitForStatus('Stopped', '00:01:00') }
        sc.exe delete $dienstName | Out-Null
    }

    Remove-ItemProperty -Path 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run' -Name $dienstName -ErrorAction SilentlyContinue
    Remove-Item -Path (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Treiber-Wächter.lnk') -ErrorAction SilentlyContinue
    Remove-Item -Path "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$dienstName" -Recurse -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    Remove-Item -Path $ziel -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -Path "$ziel-Update" -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host ''
    Write-Host 'Installierte Treiber bleiben erhalten.'
    if (-not $Still) { $DatenLoeschen = (Read-Host "Auch Verlauf und Treibersicherungen in $daten löschen? (j/n)") -match '^[jJyY]' }
    if ($DatenLoeschen) {
        Remove-Item -Path $daten -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host 'Daten gelöscht.'
    } else {
        Write-Host "Daten bleiben in $daten erhalten."
    }
    Write-Host ''
    Write-Host 'Treiber-Wächter wurde entfernt.' -ForegroundColor Green
}
catch {
    Write-Host "Die Deinstallation ist fehlgeschlagen: $($_.Exception.Message)" -ForegroundColor Red
    if ($Fehlerdatei) { Set-Content -Path $Fehlerdatei -Value $_.Exception.Message -Encoding Unicode }
    if ($Still) { exit 1 }
}
if ($Still) { exit 0 }
Read-Host 'Zum Schließen Enter drücken'
