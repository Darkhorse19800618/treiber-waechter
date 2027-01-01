# Vorübergehend: Wie verhält sich Windows 11 beim Anlegen von Wiederherstellungspunkten, wenn SYSTEM fragt?
$ErrorActionPreference = 'Continue'
$arbeit = 'C:\sn'; New-Item -ItemType Directory $arbeit -Force | Out-Null
(Get-CimInstance Win32_OperatingSystem | Format-List Caption, BuildNumber, OSArchitecture | Out-String).Trim()
Get-Service VSS, swprv, SDRSVC, Winmgmt | Format-Table Name, Status, StartType
Get-PSDrive C | Format-Table Used, Free
function Punkte { Get-CimInstance -Namespace root/default -ClassName SystemRestore | ForEach-Object { "  PUNKT $($_.SequenceNumber) $($_.CreationTime) typ=$($_.RestorePointType) event=$($_.EventType) $($_.Description)" } }

Set-Content "$arbeit\als-system.ps1" -Encoding utf8BOM @'
param($weg, $typ)
$aus = "C:\sn\aus.txt"
"wer: $([Security.Principal.WindowsIdentity]::GetCurrent().Name)" | Set-Content $aus
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Sr {
  [StructLayout(LayoutKind.Sequential, Pack=1, CharSet=CharSet.Unicode)] public struct Info { public int Ev; public int Typ; public long Seq; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=256)] public string Text; }
  [StructLayout(LayoutKind.Sequential, Pack=1)] public struct St { public uint Status; public long Seq; }
  [DllImport("srclient.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SRSetRestorePointW(ref Info i, out St s);
  [DllImport("ole32.dll")] public static extern int CoInitializeSecurity(IntPtr sd, int c, IntPtr a, IntPtr r, uint authn, uint imp, IntPtr l, uint cap, IntPtr r3);
  [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string s, uint rev, out IntPtr sd, out uint len);
  public static string Mach(string t, int typ) { var i = new Info{Ev=100,Typ=typ,Text=t}; St s; var ok = SRSetRestorePointW(ref i, out s); var e = Marshal.GetLastWin32Error(); var r = "ok="+ok+" status="+s.Status+" seq="+s.Seq+" lasterr="+e; if (ok) { var x = new Info{Ev=101,Typ=0,Seq=s.Seq,Text=""}; St s2; r += " ende="+SRSetRestorePointW(ref x, out s2)+"/"+s2.Status; } return r; }
}
"@
$t = [Diagnostics.Stopwatch]::StartNew()
try {
  if ($weg -eq 'wmi') { $r = Invoke-CimMethod -Namespace root/default -ClassName SystemRestore -MethodName CreateRestorePoint -Arguments @{ Description = "wmi-$typ"; RestorePointType = [uint32]$typ; EventType = [uint32]100 }; "wmi: $($r.ReturnValue)" | Add-Content $aus }
  else { [Sr]::Mach("api-$typ", $typ) | Add-Content $aus }
} catch { "FEHLER $_" | Add-Content $aus }
"dauer: $($t.Elapsed.TotalSeconds)" | Add-Content $aus
'fertig' | Add-Content $aus
'@
function AlsSystem($weg, $typ) {
  Write-Host "=== SYSTEM $weg typ=$typ"
  Remove-Item "$arbeit\aus.txt" -ErrorAction SilentlyContinue
  schtasks /create /f /tn sn /ru SYSTEM /sc once /st 00:00 /tr "powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\sn\als-system.ps1 $weg $typ" 2>&1 | Out-Null
  schtasks /run /tn sn | Out-Null
  for ($i = 0; $i -lt 150; $i++) { Start-Sleep 1; if ((Get-Content "$arbeit\aus.txt" -ErrorAction SilentlyContinue) -contains 'fertig') { break } }
  Get-Content "$arbeit\aus.txt"; Start-Sleep 5; Punkte
}
$sr = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
Write-Host '### Schutz aus'; AlsSystem wmi 10; AlsSystem api 10
Write-Host '### Schutz an'; Enable-ComputerRestore -Drive 'C:\'; vssadmin list shadowstorage; Get-ItemProperty $sr | Out-String
AlsSystem wmi 10
Write-Host '### gleich noch einmal, mit 24-Stunden-Sperre'; AlsSystem wmi 10; AlsSystem api 10
Write-Host '### ohne Sperre'; Set-ItemProperty $sr SystemRestorePointCreationFrequency 0 -Type DWord
AlsSystem wmi 10; AlsSystem api 10; AlsSystem wmi 12; AlsSystem api 12; AlsSystem api 0
Write-Host '### gleiche Uhrzeit mit Checkpoint-Computer'; Checkpoint-Computer -Description 'von-hand' -RestorePointType MODIFY_SETTINGS; Punkte
vssadmin list shadows
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-30) } -ErrorAction SilentlyContinue | Where-Object ProviderName -match 'VSS|System Restore|SPP' | Select-Object -First 30 TimeCreated, ProviderName, Id, Message | Format-List
exit 0
