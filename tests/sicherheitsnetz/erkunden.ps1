$ErrorActionPreference = 'Continue'
foreach ($r in 'win-x64', 'win-arm64') { dotnet publish tests/sicherheitsnetz/Programm -c Release -r $r --self-contained -o "C:\sn\$r" -v q }
function Punkte { Get-CimInstance -Namespace root/default -ClassName SystemRestore | ForEach-Object { "  PUNKT $($_.SequenceNumber) $($_.CreationTime) $($_.Description)" } }
$sr = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
Enable-ComputerRestore -Drive 'C:\'
Set-ItemProperty $sr SystemRestorePointCreationFrequency 0 -Type DWord
function Lauf($name, $r, $com) {
  Write-Host "=== $name ($(Get-Date -f HH:mm:ss))"
  if ($com) { Remove-Item Env:TW_OHNE_COM -ErrorAction SilentlyContinue } else { $env:TW_OHNE_COM = '1' }
  $t = [Diagnostics.Stopwatch]::StartNew()
  & "C:\sn\$r\TreiberWaechter.Sicherheitsnetz.exe" --wiederherstellungspunkt "$name" 2>&1; "  Code $LASTEXITCODE nach $($t.Elapsed.TotalSeconds) s"
  Start-Sleep 5; Punkte
}
Lauf 'x64 mit COM' win-x64 $true
Lauf 'x64 ohne COM' win-x64 $false
Lauf 'arm mit COM' win-arm64 $true
Lauf 'arm ohne COM' win-arm64 $false
vssadmin delete shadows /all /quiet; Write-Host 'geloescht'; Punkte
Lauf 'x64 mit COM 2' win-x64 $true
Lauf 'arm ohne COM 2' win-arm64 $false
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-10) } | Where-Object ProviderName -match 'VSS|System Restore' | Sort-Object TimeCreated | ForEach-Object { "$($_.TimeCreated.ToString('HH:mm:ss')) $($_.ProviderName) $($_.Id) L$($_.Level) $(($_.Message -replace '\s+', ' ').Substring(0, [Math]::Min(300, ($_.Message -replace '\s+', ' ').Length)))" }
exit 0
