# Legt auf einem echten Windows 11 Wiederherstellungspunkte an, mit dem echten Code und als SYSTEM wie der Dienst.
# Nur für Wegwerf-Rechner: löscht vorhandene Wiederherstellungspunkte.
$ErrorActionPreference = 'Stop'
$ordner = 'C:\sn'
$exe = "$ordner\prog\TreiberWaechter.Sicherheitsnetz.exe"
$sr = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
# x64, wie auf den PCs (läuft hier in der Emulation).
dotnet publish tests/sicherheitsnetz/Programm -c Release -r win-x64 --self-contained -o "$ordner\prog" -v q
if ($LASTEXITCODE) { exit 1 }
$script:fehler = 0
function Pruefe($was, $ok) { Write-Host "$(if ($ok) { 'OK    ' } else { $script:fehler++; 'FEHLER' }) $was" }
function Punkte { @(Get-CimInstance -Namespace root/default -ClassName SystemRestore -ErrorAction SilentlyContinue).Count }
function AlsSystem {
    Remove-Item "$ordner\aus.txt" -ErrorAction SilentlyContinue
    schtasks /create /f /tn sn /ru SYSTEM /sc once /st 00:00 /tr "$exe punkt $ordner\aus.txt" | Out-Null
    schtasks /run /tn sn | Out-Null
    for ($i = 0; $i -lt 240 -and -not (Test-Path "$ordner\aus.txt"); $i++) { Start-Sleep 1 }
    Start-Sleep 1
    $text = Get-Content "$ordner\aus.txt" -Raw -Encoding utf8
    Write-Host "  $text"
    $text
}
function Leeren { vssadmin delete shadows /all /quiet | Out-Null; Start-Sleep 2 }

Enable-ComputerRestore -Drive 'C:\'
Leeren
$a = AlsSystem
Pruefe 'Punkt angelegt, direkter Weg genügt' ($a -match 'OK nach' -and $a -match 'direkter Weg: Code 0' -and $a -notmatch 'über WMI' -and $a -notmatch 'COM-Sicherheit')
Pruefe 'genau ein Punkt vorhanden' ((Punkte) -eq 1)
Pruefe '24-Stunden-Sperre von Windows ist wieder wie vorher' ($null -eq (Get-ItemProperty $sr).SystemRestorePointCreationFrequency)
$b = AlsSystem
Pruefe 'vorhandener Punkt genügt, kein zweiter' ($b -match '(^| )OK nach' -and (Punkte) -eq 1)

Leeren
$c = AlsSystem
Pruefe 'neuer Punkt trotz 24-Stunden-Sperre' ($c -match 'OK nach' -and (Punkte) -eq 1)

Leeren
$regel = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore'
New-Item $regel -Force | Out-Null; Set-ItemProperty $regel DisableSR 1 -Type DWord
$d = AlsSystem
Pruefe 'abgeschaltet: klarer Grund statt Erfolg' ($d -match 'FEHLER nach' -and $d -match 'Fehler 1260')
Remove-Item $regel -Force

# Endet der anlegende Prozess zu früh, verwirft Windows den Punkt. Das muss als Fehler auffallen, nicht als Erfolg.
Set-ItemProperty $sr SystemRestorePointCreationFrequency 0 -Type DWord
Leeren
$p = Start-Process $exe '--wiederherstellungspunkt Abgebrochen' -PassThru -NoNewWindow
$beginn = Get-Date
while (-not (Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'System Restore'; Id = 8194; StartTime = $beginn } -ErrorAction SilentlyContinue) -and -not $p.HasExited) { Start-Sleep -Milliseconds 200 }
Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 15
Write-Host "Gegenprobe: nach vorzeitigem Ende $(Punkte) Punkte (erwartet 0)"
foreach ($i in 1..2) {
    Leeren
    & $exe --wiederherstellungspunkt "Lauf $i" | Out-Null
    Pruefe "Lauf ${i}: Punkt bleibt bestehen" ($LASTEXITCODE -eq 0 -and $(Start-Sleep 10; (Punkte) -eq 1))
}
exit $script:fehler
