# Treiber-Wächter – Einrichtung
# Installiert das Programm nach "C:\Program Files\TreiberWaechter", richtet den Hintergrunddienst ein,
# schaltet den Computerschutz (Wiederherstellungspunkte) für das Systemlaufwerk ein und startet das Symbol im Infobereich.
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

$istAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $istAdmin) {
    # Einmalig nach Administratorrechten fragen.
    Start-Process powershell.exe -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    exit
}

function Schritt($text) { Write-Host "-> $text" -ForegroundColor Cyan }

try {
    $dienstName = 'TreiberWaechter'
    $ziel = Join-Path $env:ProgramFiles 'TreiberWaechter'
    $paket = Split-Path $PSScriptRoot -Parent
    $quelle = Join-Path $paket 'Programm'

    Write-Host ''
    Write-Host 'Treiber-Wächter wird eingerichtet' -ForegroundColor White
    Write-Host '================================='

    # Voraussetzungen: Windows 10 22H2 (Build 19045) oder Windows 11, 64 Bit.
    $build = [Environment]::OSVersion.Version.Build
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'Treiber-Wächter braucht ein 64-Bit-Windows.' }
    if ($build -lt 19045) { throw "Treiber-Wächter braucht Windows 10 Version 22H2 oder Windows 11 (gefunden: Build $build)." }
    if (-not (Test-Path (Join-Path $quelle 'TreiberWaechter.Dienst.exe'))) { throw "Programmdateien nicht gefunden in $quelle." }

    $dienst = Get-Service -Name $dienstName -ErrorAction SilentlyContinue
    if ($dienst) {
        Schritt 'Vorhandene Version wird angehalten'
        Get-Process -Name 'TreiberWaechter' -ErrorAction SilentlyContinue | Stop-Process -Force
        if ($dienst.Status -ne 'Stopped') { Stop-Service -Name $dienstName -Force; $dienst.WaitForStatus('Stopped', '00:01:00') }
    }

    Schritt "Dateien werden nach $ziel kopiert"
    New-Item -ItemType Directory -Force -Path $ziel | Out-Null
    Copy-Item -Path (Join-Path $quelle '*') -Destination $ziel -Recurse -Force
    New-Item -ItemType Directory -Force -Path (Join-Path $ziel 'setup') | Out-Null
    Copy-Item -Path (Join-Path $PSScriptRoot 'uninstall.ps1') -Destination (Join-Path $ziel 'setup') -Force
    Get-ChildItem -Path $ziel -Recurse | Unblock-File

    if (-not $dienst) {
        Schritt 'Hintergrunddienst wird eingerichtet'
        New-Service -Name $dienstName -BinaryPathName "`"$ziel\TreiberWaechter.Dienst.exe`"" `
            -DisplayName 'Treiber-Wächter' -StartupType Automatic `
            -Description 'Hält die Gerätetreiber aktuell. Sucht bei offiziellen Quellen, sichert vor jeder Installation und setzt bei Problemen zurück.' | Out-Null
    }
    # Verzögerter Autostart schont den Systemstart; bei Absturz automatisch neu starten.
    sc.exe config $dienstName start= delayed-auto | Out-Null
    sc.exe failure $dienstName reset= 86400 actions= restart/60000/restart/60000/restart/600000 | Out-Null

    if (-not [Diagnostics.EventLog]::SourceExists($dienstName)) {
        New-EventLog -LogName Application -Source $dienstName
    }

    Schritt 'Computerschutz für das Systemlaufwerk wird eingeschaltet (für Wiederherstellungspunkte)'
    try {
        Enable-ComputerRestore -Drive "$env:SystemDrive\"
    } catch {
        Write-Warning "Computerschutz konnte nicht eingeschaltet werden: $($_.Exception.Message)"
        Write-Warning 'Ohne Computerschutz installiert Treiber-Wächter keine Treiber (änderbar in den Einstellungen).'
    }

    Schritt 'Autostart und Startmenü-Eintrag werden angelegt'
    Set-ItemProperty -Path 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run' -Name $dienstName `
        -Value "`"$ziel\TreiberWaechter.exe`" --hintergrund"
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut((Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Treiber-Wächter.lnk'))
    $link.TargetPath = Join-Path $ziel 'TreiberWaechter.exe'
    $link.WorkingDirectory = $ziel
    $link.Description = 'Treiber aktuell halten'
    $link.Save()

    # Eintrag unter "Apps & Features", damit man das Programm normal deinstallieren kann.
    $version = (Get-Item (Join-Path $ziel 'TreiberWaechter.Dienst.exe')).VersionInfo.ProductVersion
    $uninstallKey = "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$dienstName"
    New-Item -Path $uninstallKey -Force | Out-Null
    Set-ItemProperty -Path $uninstallKey -Name DisplayName -Value 'Treiber-Wächter'
    Set-ItemProperty -Path $uninstallKey -Name DisplayVersion -Value ($version -replace '\+.*$', '')
    Set-ItemProperty -Path $uninstallKey -Name Publisher -Value 'Treiber-Wächter'
    Set-ItemProperty -Path $uninstallKey -Name InstallLocation -Value $ziel
    Set-ItemProperty -Path $uninstallKey -Name DisplayIcon -Value (Join-Path $ziel 'TreiberWaechter.exe')
    Set-ItemProperty -Path $uninstallKey -Name UninstallString -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$ziel\setup\uninstall.ps1`""
    Set-ItemProperty -Path $uninstallKey -Name NoModify -Value 1 -Type DWord
    Set-ItemProperty -Path $uninstallKey -Name NoRepair -Value 1 -Type DWord

    Schritt 'Dienst wird gestartet'
    Start-Service -Name $dienstName

    Schritt 'Treiber-Wächter wird geöffnet'
    # Über den Explorer starten, damit die Oberfläche ohne Administratorrechte läuft.
    Start-Process explorer.exe -ArgumentList "`"$ziel\TreiberWaechter.exe`""

    Write-Host ''
    Write-Host 'Fertig. Treiber-Wächter läuft jetzt im Hintergrund (Symbol unten rechts im Infobereich).' -ForegroundColor Green
    Write-Host 'Die erste Suche startet etwa zwei Minuten nach dem Start des Dienstes oder sofort mit "Jetzt prüfen".'
}
catch {
    Write-Host ''
    Write-Host "Die Einrichtung ist fehlgeschlagen: $($_.Exception.Message)" -ForegroundColor Red
}
Write-Host ''
Read-Host 'Zum Schließen Enter drücken'
