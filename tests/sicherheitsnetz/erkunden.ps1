# Vorübergehend: echter Code als SYSTEM, nativ und als x64.
$ErrorActionPreference = 'Continue'
New-Item -ItemType Directory C:\sn -Force | Out-Null
foreach ($r in 'win-arm64', 'win-x64') { dotnet publish tests/sicherheitsnetz/Programm -c Release -r $r --self-contained -o "C:\sn\$r" -v q }
function Punkte { Get-CimInstance -Namespace root/default -ClassName SystemRestore | ForEach-Object { "  PUNKT $($_.SequenceNumber) $($_.CreationTime) $($_.Description)" } }
function AlsSystem($r) {
  Remove-Item C:\sn\aus.txt -ErrorAction SilentlyContinue
  schtasks /create /f /tn sn /ru SYSTEM /sc once /st 00:00 /tr "C:\sn\$r\TreiberWaechter.Sicherheitsnetz.exe punkt C:\sn\aus.txt" 2>&1 | Out-Null
  schtasks /run /tn sn | Out-Null
  for ($i = 0; $i -lt 180 -and -not (Test-Path C:\sn\aus.txt); $i++) { Start-Sleep 1 }
  Start-Sleep 1; Write-Host "SYSTEM $r : $(Get-Content C:\sn\aus.txt -Encoding utf8)"; Punkte
}
function Loeschen { vssadmin delete shadows /all /quiet | Out-Null; Start-Sleep 2; Write-Host 'nach dem Löschen:'; Punkte }
Enable-ComputerRestore -Drive 'C:\'
foreach ($r in 'win-arm64', 'win-x64') { AlsSystem $r; Loeschen }
Write-Host '### VSS deaktiviert'; Set-Service VSS -StartupType Disabled; AlsSystem win-x64; Set-Service VSS -StartupType Manual
Write-Host '### Schattenspeicher zu klein'; vssadmin resize shadowstorage /for=C: /on=C: /maxsize=320MB; AlsSystem win-x64
Write-Host '### Abfrage für Pascal'
powershell.exe -NoProfile -Command "Get-WinEvent -FilterHashtable @{LogName='Application';StartTime=(Get-Date).AddDays(-5)} | ? {`$_.ProviderName -eq 'System Restore' -or (`$_.ProviderName -eq 'VSS' -and `$_.Level -le 3)} | fl TimeCreated,ProviderName,Id,Message"
exit 0
