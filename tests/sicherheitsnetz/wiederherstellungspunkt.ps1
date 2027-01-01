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
Pruefe 'abgeschaltet: klarer Grund statt Erfolg' ($d -match 'FEHLER nach' -and $d -match '1058')
Remove-Item $regel -Force

Leeren
Set-Service swprv -StartupType Disabled
$e = AlsSystem
Pruefe 'Schattenkopie scheitert: Grund aus dem Windows-Protokoll' ($e -match 'OK nach' -or $e -match 'Windows-Protokoll:')
Set-Service swprv -StartupType Manual
exit $script:fehler
