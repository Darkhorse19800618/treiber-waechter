# Spielt das Setup-Programm auf dem Windows-Rechner von GitHub durch (als Administrator).
param([Parameter(Mandatory)][string]$Pakete)
$ErrorActionPreference = 'Stop'
$Pakete = (Resolve-Path $Pakete).Path
$ziel = Join-Path $env:ProgramFiles 'TreiberWaechter'
$daten = Join-Path $env:ProgramData 'TreiberWaechter'
$apps = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TreiberWaechter'
$autostart = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run'
$link = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Treiber-Wächter.lnk'

function Version {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'TreiberWaechter.Dienst', 'InOut')
    try {
        $pipe.Connect(3000)
        $w = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false)); $w.AutoFlush = $true
        $w.WriteLine('{"command":"status"}')
        return ([IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8).ReadLine() | ConvertFrom-Json).data.serviceVersion
    } catch { return $null } finally { $pipe.Dispose() }
}
function Warte([string]$was, [scriptblock]$bis, [int]$sekunden = 90) {
    $ende = (Get-Date).AddSeconds($sekunden)
    while ((Get-Date) -lt $ende) { if (& $bis) { Write-Host "OK: $was"; return }; Start-Sleep 1 }
    throw "Zeit abgelaufen: $was"
}
function Pruefe([string]$was, [bool]$ok) { if (-not $ok) { throw "Falsch: $was" }; Write-Host "OK: $was" }
function Setup([string]$version) {
    $p = Start-Process "$Pakete/v$version/TreiberWaechter-Setup.exe" '/S' -PassThru
    if (-not $p.WaitForExit(180000)) { $p.Kill(); throw 'Das Setup hängt.' }
    return $p.ExitCode
}
function Entfernt {
    -not (Get-Service TreiberWaechter -ErrorAction SilentlyContinue) -and -not (Test-Path $ziel) -and -not (Test-Path $apps) -and
        -not (Test-Path $link) -and -not (Get-ItemProperty $autostart).TreiberWaechter
}

Write-Host '--- Neu einrichten'
Pruefe 'Setup meldet Erfolg' ((Setup '0.0.1') -eq 0)
Warte 'Version 0.0.1 läuft' { (Version) -eq '0.0.1' }
Pruefe 'Startmenü' (Test-Path $link)
Pruefe 'Autostart' ((Get-ItemProperty $autostart).TreiberWaechter -eq "`"$ziel\TreiberWaechter.exe`" --hintergrund")
Pruefe 'Lizenztexte im Programmordner' (@('LIZENZEN', 'NET-MIT', 'NET-Drittanbieter', 'Microsoft-NET-Library', 'NSIS' | Where-Object { -not (Test-Path "$ziel\lizenzen\$_.txt") }).Count -eq 0)
Pruefe 'Version unter Apps' ((Get-ItemProperty $apps).DisplayVersion -eq '0.0.1')

Write-Host '--- Über eine laufende Version'
Set-Content "$daten/probe.txt" 'bleibt'
Start-Process "$ziel\TreiberWaechter.exe" '--hintergrund'
Pruefe 'Setup meldet Erfolg' ((Setup '0.0.2') -eq 0)
Warte 'Version 0.0.2 läuft' { (Version) -eq '0.0.2' }
Pruefe 'Version unter Apps' ((Get-ItemProperty $apps).DisplayVersion -eq '0.0.2')
Pruefe 'Daten bleiben' (Test-Path "$daten/probe.txt")

Write-Host '--- Fehlschlag wird gemeldet, die alte Version läuft weiter'
$sperre = [IO.File]::Open("$ziel\setup\uninstall.ps1", 'Open', 'Read', 'None')
try { $code = Setup '0.0.2' } finally { $sperre.Dispose() }
Pruefe "Ende-Code $code ist nicht 0" ($code -ne 0)
Warte 'Version 0.0.2 läuft weiter' { (Version) -eq '0.0.2' }

Write-Host '--- Entfernen, wie Windows es unter Apps aufruft'
$aufruf = (Get-ItemProperty $apps).QuietUninstallString
Pruefe "Aufruf $aufruf" ($aufruf -eq "`"$ziel\setup\Deinstallieren.exe`" /S")
Start-Process "$ziel\setup\Deinstallieren.exe" '/S'
Warte 'Alles entfernt' { Entfernt }
Pruefe 'Daten bleiben' (Test-Path "$daten/probe.txt")

Write-Host '--- Noch einmal einrichten und samt Daten entfernen'
Pruefe 'Setup meldet Erfolg' ((Setup '0.0.2') -eq 0)
Warte 'Version 0.0.2 läuft' { (Version) -eq '0.0.2' }
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ziel\setup\uninstall.ps1" -Still -DatenLoeschen
Pruefe 'Skript meldet Erfolg' ($LASTEXITCODE -eq 0)
Warte 'Alles entfernt' { Entfernt }
Pruefe 'Daten gelöscht' (-not (Test-Path $daten))
Write-Host 'Alles bestanden.' -ForegroundColor Green
