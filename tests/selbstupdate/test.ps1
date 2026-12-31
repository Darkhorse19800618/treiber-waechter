# Läuft auf dem Windows-Rechner von GitHub (als Administrator).
param([Parameter(Mandatory)][string]$Pakete)
$ErrorActionPreference = 'Stop'
$Pakete = (Resolve-Path $Pakete).Path
$ziel = Join-Path $env:ProgramFiles 'TreiberWaechter'
$daten = Join-Path $env:ProgramData 'TreiberWaechter'

function Frage([string]$befehl) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'TreiberWaechter.Dienst', 'InOut')
    try {
        $pipe.Connect(3000)
        $w = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false)); $w.AutoFlush = $true
        $w.WriteLine("{`"command`":`"$befehl`"}")
        return [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8).ReadLine() | ConvertFrom-Json
    } finally { $pipe.Dispose() }
}
function Version { try { (Frage 'status').data.serviceVersion } catch { $null } }
function Warte([string]$was, [scriptblock]$bis, [int]$sekunden = 240) {
    $ende = (Get-Date).AddSeconds($sekunden)
    while ((Get-Date) -lt $ende) { if (& $bis) { Write-Host "OK: $was"; return }; Start-Sleep 1 }
    throw "Zeit abgelaufen: $was"
}
function Verlauf { Get-Content (Join-Path $daten 'verlauf.jsonl') -Encoding utf8 | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object source -eq 'Selbstaktualisierung' }
function Oberflaeche { @(Get-Process TreiberWaechter -ErrorAction SilentlyContinue).Count }

$server = $null
try {
    Expand-Archive "$Pakete/v0.0.1/TreiberWaechter-0.0.1.zip" -DestinationPath "$env:RUNNER_TEMP/alt"
    '' | powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:RUNNER_TEMP/alt/TreiberWaechter-0.0.1/setup/install.ps1"
    Warte 'Version 0.0.1 läuft' { (Version) -eq '0.0.1' }
    if (-not (Oberflaeche)) { Start-Process "$ziel\TreiberWaechter.exe" '--hintergrund' }
    Warte 'Oberfläche läuft' { Oberflaeche } 30

    $server = Start-Process python -ArgumentList '-m', 'http.server', '8765', '--bind', '127.0.0.1', '--directory', "`"$Pakete`"" -PassThru -WindowStyle Hidden
    # Sonst fragt der Dienst manchmal, bevor der Webserver lauscht, und versucht es erst viel später wieder.
    Warte 'Webserver läuft' { try { (Invoke-WebRequest 'http://127.0.0.1:8765/' -TimeoutSec 5).StatusCode -eq 200 } catch { $false } } 60

    Write-Host '--- Gefälschte Beschreibung wird abgelehnt'
    $gut = Get-Content "$Pakete/v0.0.2/programm.json" -Raw | ConvertFrom-Json
    $boese = Get-Content "$Pakete/v0.0.3/programm.json" -Raw | ConvertFrom-Json
    @{ data = $gut.data; signature = $boese.signature } | ConvertTo-Json | Set-Content "$Pakete/programm.json"
    Frage 'programm-aktualisieren' | Out-Null
    Warte 'Signatur abgelehnt' { (Frage 'status').data.programUpdateMessage -like '*Signatur*' }
    if ((Version) -ne '0.0.1') { throw 'Version hat sich geändert.' }

    Write-Host '--- Update auf eine gute Version'
    # Wie auf PCs, die mit 0.8.0 oder älter eingerichtet wurden.
    $apps = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TreiberWaechter'
    Set-ItemProperty $apps UninstallString 'powershell.exe alt'
    Copy-Item "$Pakete/v0.0.2/programm.json" "$Pakete/programm.json" -Force
    Frage 'programm-aktualisieren' | Out-Null
    Warte 'Version 0.0.2 läuft' { (Version) -eq '0.0.2' }
    Warte 'Verlauf meldet Erfolg' { @(Verlauf | Where-Object { $_.kind -eq 'Installiert' -and $_.newVersion -eq '0.0.2' }).Count -eq 1 } 30
    Warte 'Version unter Apps & Features' { (Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TreiberWaechter').DisplayVersion -eq '0.0.2' } 30
    $eintrag = (Get-ItemProperty $apps).UninstallString
    if ($eintrag -ne "`"$ziel\setup\Deinstallieren.exe`"" -or -not (Test-Path "$ziel\setup\Deinstallieren.exe")) { throw "Deinstallation nicht umgestellt: $eintrag" }
    Warte 'Oberfläche wieder da' { Oberflaeche } 30
    if ((Get-Process TreiberWaechter)[0].MainModule.FileName -ne "$ziel\TreiberWaechter.exe") { throw 'Oberfläche läuft aus dem falschen Ordner.' }
    if (-not (Test-Path "$ziel\setup\uninstall.ps1")) { throw 'uninstall.ps1 fehlt.' }

    Write-Host '--- Kaputte Version: die alte kommt zurück'
    Copy-Item "$Pakete/v0.0.3/programm.json" "$Pakete/programm.json" -Force
    Frage 'programm-aktualisieren' | Out-Null
    Warte 'Verlauf meldet Fehlschlag' { @(Verlauf | Where-Object { $_.kind -eq 'Fehlgeschlagen' -and $_.newVersion -eq '0.0.3' }).Count -eq 1 } 420
    Warte 'Version 0.0.2 läuft wieder' { (Version) -eq '0.0.2' }
    Warte 'Oberfläche wieder da' { Oberflaeche } 30

    Write-Host '--- Aufräumen'
    Copy-Item "$Pakete/v0.0.2/programm.json" "$Pakete/programm.json" -Force
    Frage 'programm-aktualisieren' | Out-Null
    Warte 'Zwischendateien gelöscht' { -not (Test-Path "$ziel-Update") } 60
    Write-Host 'Alles bestanden.' -ForegroundColor Green
}
catch {
    # Was macht der Dienst gerade? Ohne das lässt sich ein seltener Hänger hinterher nicht erklären.
    Write-Host '--- Zustand beim Fehler'
    try { $d = (Frage 'status').data; Write-Host "Version $($d.serviceVersion), beschäftigt $($d.isBusy), Tätigkeit '$($d.activity)', Meldung '$($d.programUpdateMessage)', Geräte $($d.devices.Count)" } catch { Write-Host "Dienst antwortet nicht: $_" }
    if ($server) { Write-Host "Webserver beendet: $($server.HasExited)"; try { Write-Host "Webserver antwortet: $((Invoke-WebRequest 'http://127.0.0.1:8765/programm.json' -TimeoutSec 10).StatusCode)" } catch { Write-Host "Webserver: $_" } }
    $p = Get-Process TreiberWaechter.Dienst -ErrorAction SilentlyContinue
    if ($p) { dotnet tool install -g dotnet-stack | Out-Null; & "$env:USERPROFILE\.dotnet\tools\dotnet-stack.exe" report -p $p[0].Id }
    throw
}
finally {
    Write-Host '--- programm-update.log'
    Get-Content "$daten/programm-update.log" -ErrorAction SilentlyContinue
    Write-Host '--- Ereignisse'
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'TreiberWaechter', '.NET Runtime' } -MaxEvents 25 -ErrorAction SilentlyContinue |
        ForEach-Object { "$($_.TimeCreated) $($_.Message -split "`n" | Select-Object -First 6 | Join-String -Separator ' ')" }
    if ($server) { Stop-Process $server -Force -ErrorAction SilentlyContinue }
}
