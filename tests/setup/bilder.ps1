# Vorübergehend: Fenster des Setups fotografieren und als Text ins Protokoll schreiben.
param([string]$Pakete)
Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type 'using System;using System.Runtime.InteropServices;public class W{[DllImport("user32.dll")]public static extern bool GetWindowRect(IntPtr h,out R r);[DllImport("user32.dll")]public static extern bool SetForegroundWindow(IntPtr h);public struct R{public int L,T,Ri,B;}}'
function Bild($name, $muster) {
    $p = Get-Process | Where-Object { $_.MainWindowTitle -like $muster } | Select-Object -First 1
    if (-not $p) { Write-Host "Kein Fenster für $name"; Get-Process | Where-Object MainWindowTitle | ForEach-Object { Write-Host $_.Name $_.MainWindowTitle }; return }
    [W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Start-Sleep 1
    $r = New-Object W+R; [W]::GetWindowRect($p.MainWindowHandle, [ref]$r) | Out-Null
    $b = New-Object Drawing.Bitmap ($r.Ri - $r.L), ($r.B - $r.T)
    [Drawing.Graphics]::FromImage($b).CopyFromScreen($r.L, $r.T, 0, 0, $b.Size)
    $m = New-Object IO.MemoryStream; $b.Save($m, [Drawing.Imaging.ImageFormat]::Png)
    $t = [Convert]::ToBase64String($m.ToArray())
    for ($i = 0; $i -lt $t.Length; $i += 4000) { Write-Host "BILD:${name}:$($t.Substring($i, [Math]::Min(4000, $t.Length - $i)))" }
}
Start-Process "$Pakete/v0.0.2/TreiberWaechter-Setup.exe"; Start-Sleep 8
Bild willkommen 'Treiber*Setup*' ; [Windows.Forms.SendKeys]::SendWait('{ENTER}'); Start-Sleep 5
Bild fortschritt 'Treiber*Setup*'
$ende = (Get-Date).AddSeconds(90); while ((Get-Date) -lt $ende -and (Get-Service TreiberWaechter -ea 0).Status -ne 'Running') { Start-Sleep 1 }; Start-Sleep 5
Bild fertig 'Treiber*Setup*'; [Windows.Forms.SendKeys]::SendWait('{ENTER}'); Start-Sleep 8
Write-Host "Oberfläche: $(@(Get-Process TreiberWaechter -ea 0).Count)"
Start-Process "$env:ProgramFiles\TreiberWaechter\setup\Deinstallieren.exe"; Start-Sleep 5
Bild entfernen 'Treiber*entfernen*'; Bild entfernen2 'Treiber*Deinst*'
[Windows.Forms.SendKeys]::SendWait('{ENTER}'); Start-Sleep 20
Write-Host "Ordner noch da: $(Test-Path "$env:ProgramFiles\TreiberWaechter")"
Bild ende 'Treiber*Deinst*'; Bild ende2 'Treiber*entfernen*'
Get-Process | Where-Object MainWindowTitle -like 'Treiber*' | Stop-Process -Force
