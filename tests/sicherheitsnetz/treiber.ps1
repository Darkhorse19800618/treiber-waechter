# Baut und signiert harmlose Testtreiber (ohne eigenen Code) mit einem Wegwerf-Zertifikat und spielt das Zurückholen durch.
# Nur für Wegwerf-Rechner: Das Zertifikat wird als vertrauenswürdig eingetragen.
$ErrorActionPreference = 'Stop'
$ordner = "$env:RUNNER_TEMP\testtreiber"
$arch = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'NTarm64' } else { 'NTamd64' }
$zert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=Treiber-Waechter Test' -CertStoreLocation Cert:\LocalMachine\My
foreach ($speicher in 'Root', 'TrustedPublisher') {
    $s = [Security.Cryptography.X509Certificates.X509Store]::new($speicher, 'LocalMachine'); $s.Open('ReadWrite'); $s.Add($zert); $s.Close()
}
function Paket($name, $datei, $id, $datum, $version, $dienst) {
    $ziel = New-Item -ItemType Directory "$ordner\$name" -Force
    @"
[Version]
Signature="`$WINDOWS NT$"
Class=System
ClassGuid={4d36e97d-e325-11ce-bfc1-08002be10318}
Provider=%P%
CatalogFile=$datei.cat
DriverVer=$datum,$version
PnpLockdown=1
[Manufacturer]
%P%=Modelle,$arch
[Modelle.$arch]
%G%=Einbau,$id
[Einbau]
[Einbau.Services]
$dienst
[Strings]
P="Treiber-Waechter Test"
G="Testgeraet $version"
"@ | Set-Content "$ziel\$datei.inf" -Encoding ascii
    New-FileCatalog -Path "$ziel\$datei.inf" -CatalogFilePath "$ziel\$datei.cat" -CatalogVersion 2.0 | Out-Null
    $sig = Set-AuthenticodeSignature "$ziel\$datei.cat" $zert -HashAlgorithm SHA256
    if ($sig.Status -ne 'Valid') { throw "Signatur: $($sig.StatusMessage)" }
}
$ohne = 'AddService=,2'
# Die Dienstdatei fehlt absichtlich: Das Gerät startet damit nicht.
$kaputt = "AddService=TWKaputt,2,Dienst`r`n[Dienst]`r`nServiceType=1`r`nStartType=3`r`nErrorControl=1`r`nServiceBinary=%12%\twkaputt.sys"
Paket v1 twtest 'ROOT\TWTEST' '06/02/2026' '1.0.0.0' $ohne
Paket v2 twtest 'ROOT\TWTEST' '06/03/2026' '2.0.0.0' $ohne
Paket v3 twtest 'ROOT\TWTEST' '06/04/2026' '3.0.0.0' $kaputt
Paket unsigniert twunsig 'ROOT\TWTEST' '06/05/2026' '4.0.0.0' $ohne
Remove-Item "$ordner\unsigniert\twunsig.cat"
# Nach dem Signieren verändert: Die Prüfsumme im Katalog passt nicht mehr zur INF.
Paket veraendert twver 'ROOT\TWTEST' '06/06/2026' '5.0.0.0' $ohne
Add-Content "$ordner\veraendert\twver.inf" '; nachtraeglich geaendert'
# Netzwerkdrucker und ein virtueller Drucker, der nicht erscheinen darf
Add-PrinterDriver -Name 'Generic / Text Only' -ErrorAction Continue
Add-PrinterPort -Name 'IP_192.0.2.10' -PrinterHostAddress '192.0.2.10' -ErrorAction Continue
Add-Printer -Name 'Testdrucker im Netz' -DriverName 'Generic / Text Only' -PortName 'IP_192.0.2.10' -ErrorAction Continue
Get-Printer -ErrorAction Continue | Format-Table Name, DriverName, PortName | Out-String | Write-Host
Paket fremd twfremd 'ROOT\TWINBOX' '06/16/2026' '99.0.0.0' $ohne

dotnet run --project tests/sicherheitsnetz/Programm -c Release -- $ordner "$env:RUNNER_TEMP\sn"
$code = $LASTEXITCODE
if ($code) { Get-Content C:\Windows\INF\setupapi.dev.log -Tail 250 }
exit $code
