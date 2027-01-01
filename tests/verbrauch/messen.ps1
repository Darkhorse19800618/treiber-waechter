# Misst auf einem echten Windows, was Dienst und Infobereich-Symbol im Leerlauf brauchen (Lastenheft N07).
# Läuft auf dem Windows-Rechner von GitHub (als Administrator). Installiert keine Treiber (Modus „Nur melden“).
param([Parameter(Mandatory)][string]$Paket, [int]$Sekunden = 125, [double]$MaxCpuProzent = 0, [double]$MaxSpeicherMB = 0)
$ErrorActionPreference = 'Stop'
$ziel = Join-Path $env:ProgramFiles 'TreiberWaechter'
$daten = Join-Path $env:ProgramData 'TreiberWaechter'
$namen = 'TreiberWaechter.Dienst', 'TreiberWaechter'
$ergebnis = [Collections.Generic.List[object]]::new()

function Frage([string]$befehl, [string]$daten = 'null') {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'TreiberWaechter.Dienst', 'InOut')
    try {
        $pipe.Connect(5000)
        $w = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false)); $w.AutoFlush = $true
        $w.WriteLine("{`"command`":`"$befehl`",`"data`":$daten}")
        return [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8).ReadLine() | ConvertFrom-Json
    } finally { $pipe.Dispose() }
}
function Warte([string]$was, [scriptblock]$bis, [int]$sek) {
    $ende = (Get-Date).AddSeconds($sek)
    while ((Get-Date) -lt $ende) { if (& $bis) { Write-Host "OK: $was"; return }; Start-Sleep 2 }
    throw "Zeit abgelaufen: $was"
}
# „Privater Arbeitsspeicher“ ist der Wert, den der Task-Manager zeigt.
function Privat([int]$id) { (Get-CimInstance Win32_PerfRawData_PerfProc_Process -Filter "IDProcess=$id").WorkingSetPrivate / 1MB }
function Miss([string]$phase, [int]$sek) {
    $vorher = @{}; foreach ($n in $namen) { $vorher[$n] = (Get-Process $n).TotalProcessorTime.TotalSeconds }
    $uhr = [Diagnostics.Stopwatch]::StartNew()
    $spitze = @{}
    while ($uhr.Elapsed.TotalSeconds -lt $sek) {
        Start-Sleep 15
        foreach ($n in $namen) { $spitze[$n] = [Math]::Max([double]$spitze[$n], (Privat (Get-Process $n).Id)) }
    }
    foreach ($n in $namen) {
        $p = Get-Process $n
        $cpu = $p.TotalProcessorTime.TotalSeconds - $vorher[$n]
        $ergebnis.Add([pscustomobject]@{
            Phase = $phase; Programm = $n; 'CPU s' = [Math]::Round($cpu, 2)
            'CPU %' = [Math]::Round(100 * $cpu / $uhr.Elapsed.TotalSeconds / [Environment]::ProcessorCount, 3)
            'Speicher MB' = [Math]::Round((Privat $p.Id), 1); 'Spitze MB' = [Math]::Round($spitze[$n], 1)
            'Zugesagt MB' = [Math]::Round($p.PrivateMemorySize64 / 1MB, 1)
        })
    }
}

New-Item -ItemType Directory -Force $daten | Out-Null
'{ "mode": "NurMelden", "autoUpdateProgram": false }' | Set-Content "$daten/einstellungen.json"
# Ein gewachsener Verlauf, wie er nach Monaten aussieht.
1..2000 | ForEach-Object { "{`"time`":`"2026-01-01T00:00:00Z`",`"kind`":`"Hinweis`",`"deviceName`":`"Testgerät $_`",`"message`":`"Beispieleintrag für die Messung, so lang wie eine echte Meldung im Verlauf.`"}" } |
    Set-Content "$daten/verlauf.jsonl" -Encoding utf8NoBOM

'' | powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$Paket/setup/install.ps1"
Warte 'Dienst antwortet und kennt die Geräte' { try { (Frage 'status').data.devices.Count -gt 0 } catch { $false } } 180
Get-Process TreiberWaechter -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Process "$ziel\TreiberWaechter.exe" '--hintergrund'
Warte 'Oberfläche läuft' { @(Get-Process TreiberWaechter -ErrorAction SilentlyContinue).Count -eq 1 } 30
Write-Host "Geräte: $((Frage 'status').data.devices.Count)"

# Dieselben Auskünfte von Windows Update, die der Dienst nutzt, um Konflikte zu erkennen.
$wu = New-Object -ComObject Microsoft.Update.Session
$verlauf = $wu.CreateUpdateSearcher(); $anzahl = $verlauf.GetTotalHistoryCount()
Write-Host "Windows Update: installiert gerade = $($wu.CreateUpdateInstaller().IsBusy), Einträge im Verlauf = $anzahl"
if ($anzahl) { $verlauf.QueryHistory(0, [Math]::Min(3, $anzahl)) | ForEach-Object { Write-Host "  $($_.Date) $($_.Date.Kind) [$($_.ClientApplicationID)] $($_.Title)" } }

Frage 'jetzt-pruefen' | Out-Null
Start-Sleep 5
$start = Get-Date; $script:max = 0
Warte 'Prüfung fertig' {
    $script:max = [Math]::Max($script:max, (Privat (Get-Process TreiberWaechter.Dienst).Id))
    $s = (Frage 'status').data; -not $s.isBusy -and $s.lastRun
} 1200
Write-Host ("Prüfung: {0:0} s, Dienst höchstens {1:0} MB, Ergebnis: {2}" -f ((Get-Date) - $start).TotalSeconds, $script:max, (Frage 'status').data.lastCheckResult)
Get-Content "$daten/verlauf.jsonl" -Tail 5
Start-Sleep 5
Miss 'Leerlauf nach Prüfung' $Sekunden

# Fenster öffnen und wieder schließen: Danach soll der Speicher wieder frei sein.
Start-Process "$ziel\TreiberWaechter.exe"
Start-Sleep 20
# Wie ein länger benutztes Fenster auf einem PC mit vielen Geräten (am 01.01.2027 auf einem echten PC: danach 56 MB).
1..150 | ForEach-Object { Frage 'verlauf' '2000' | Out-Null }
Write-Host ("Dienst nach vielen Anfragen: {0:0.0} MB" -f (Privat (Get-Process TreiberWaechter.Dienst).Id))
Write-Host ("Oberfläche mit offenem Fenster: {0:0.0} MB" -f (Privat (Get-Process TreiberWaechter).Id))
(Get-Process TreiberWaechter).CloseMainWindow() | Out-Null
Start-Sleep 5
Miss 'Leerlauf nach geschlossenem Fenster' 200

$ergebnis | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
if ($env:GITHUB_STEP_SUMMARY) {
    $k = $ergebnis[0].PSObject.Properties.Name
    "| $($k -join ' | ') |`n|$('---|' * $k.Count)" | Add-Content $env:GITHUB_STEP_SUMMARY
    $ergebnis | ForEach-Object { "| $($_.PSObject.Properties.Value -join ' | ') |" } | Add-Content $env:GITHUB_STEP_SUMMARY
}
foreach ($g in $ergebnis | Group-Object Phase) {
    $cpu = ($g.Group.'CPU %' | Measure-Object -Sum).Sum; $mb = ($g.Group.'Speicher MB' | Measure-Object -Sum).Sum
    Write-Host ("{0}: zusammen {1:0.000} % CPU, {2:0.0} MB" -f $g.Name, $cpu, $mb)
    if ($MaxCpuProzent -and $cpu -gt $MaxCpuProzent) { throw "Zu viel CPU im Leerlauf: $cpu % (erlaubt $MaxCpuProzent %)." }
    if ($MaxSpeicherMB -and $mb -gt $MaxSpeicherMB) { throw "Zu viel Speicher im Leerlauf: $mb MB (erlaubt $MaxSpeicherMB MB)." }
}
