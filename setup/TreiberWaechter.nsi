; Setup-Programm (NSIS). Es packt die Programmdateien aus; das Einrichten selbst erledigt installer/setup/install.ps1,
; damit Setup und ZIP-Paket denselben Weg gehen. build.sh übersetzt zweimal: mit NUR_DEINSTALLIEREN entsteht
; Deinstallieren.exe, danach das Setup, das sie im Programmordner mitbringt.
; Ohne Fenster: TreiberWaechter-Setup.exe /S (Ende-Code 0 = eingerichtet).
Unicode true
SetCompressor /SOLID lzma
!include MUI2.nsh
!include x64.nsh
!include WinVer.nsh
!include LogicLib.nsh

!define PRODUKT "Treiber-Wächter"
Name "${PRODUKT}"
OutFile "${ZIEL}"
RequestExecutionLevel admin
BrandingText "${PRODUKT} ${VERSION}"
ManifestDPIAware true
ShowInstDetails hide
ShowUninstDetails hide

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${PRODUKT}"
VIAddVersionKey "FileDescription" "${PRODUKT} Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Kostenlose Weitergabe erlaubt, kein Verkauf"

!define MUI_ICON "${ICON}"
!define MUI_UNICON "${ICON}"
!define MUI_WELCOMEFINISHPAGE_BITMAP "${SEITE}"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_ABORTWARNING
SpaceTexts none
!define MUI_WELCOMEPAGE_TITLE "${PRODUKT} ${VERSION} einrichten"
!define MUI_WELCOMEPAGE_TEXT "${PRODUKT} hält die Gerätetreiber dieses PCs im Hintergrund aktuell.$\r$\n$\r$\n\
• Neue Treiber kommen nur aus offiziellen Quellen und werden nach 7 Tagen Wartezeit von selbst installiert. Das lässt sich in den Einstellungen ändern.$\r$\n$\r$\n\
• Vorher wird der alte Treiber gesichert. Dafür schaltet das Setup den Computerschutz für das Windows-Laufwerk ein.$\r$\n$\r$\n\
• Das Programm hält sich auch selbst aktuell (abschaltbar).$\r$\n$\r$\n\
Eine vorhandene Version wird ersetzt, Einstellungen und Verlauf bleiben erhalten."
!insertmacro MUI_PAGE_WELCOME
; Die Lizenzseite von NSIS zeigt hinweis.txt und darunter die .NET-Bedingungen (build.sh fügt sie zusammen); /S überspringt sie, die Selbstaktualisierung nutzt das Setup nicht.
!define MUI_PAGE_HEADER_TEXT "Bitte vorher lesen"
!define MUI_PAGE_HEADER_SUBTEXT "Hinweise und Lizenzbedingungen"
!define MUI_LICENSEPAGE_TEXT_TOP " "
!define MUI_LICENSEPAGE_TEXT_BOTTOM " "
!define MUI_LICENSEPAGE_BUTTON "Installieren"
!define MUI_LICENSEPAGE_CHECKBOX
!define MUI_LICENSEPAGE_CHECKBOX_TEXT "Gelesen, ich stimme den Lizenzbedingungen zu"
!insertmacro MUI_PAGE_LICENSE "${BEDINGUNGEN}"
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "${PRODUKT} ist eingerichtet"
!define MUI_FINISHPAGE_TEXT "Das Programm läuft jetzt im Hintergrund. Das Schild-Symbol findest du unten rechts neben der Uhr, die erste Suche beginnt nach etwa zwei Minuten."
; Über den Explorer, damit die Oberfläche ohne Administratorrechte läuft.
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_FUNCTION Oeffnen
!define MUI_FINISHPAGE_RUN_TEXT "${PRODUKT} jetzt öffnen"
!insertmacro MUI_PAGE_FINISH

!define MUI_COMPONENTSPAGE_NODESC
!define MUI_PAGE_HEADER_SUBTEXT "Installierte Treiber bleiben in jedem Fall erhalten."
!define MUI_COMPONENTSPAGE_TEXT_TOP "Wähle, was entfernt werden soll."
!define MUI_COMPONENTSPAGE_TEXT_COMPLIST "Entfernen:"
!insertmacro MUI_UNPAGE_COMPONENTS
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "German"

; Sysnative: Das Setup selbst ist ein 32-Bit-Programm, die Skripte brauchen die 64-Bit-PowerShell.
!macro Skript DATEI PARAMETER FEHLERTEXT
  InitPluginsDir
  nsExec::ExecToLog /OEM '"$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "${DATEI}" -Still ${PARAMETER} -Fehlerdatei "$PLUGINSDIR\fehler.txt"'
  Pop $0
  ${If} $0 != 0
    StrCpy $1 "PowerShell lässt sich nicht ausführen (Code $0)."
    ${If} ${FileExists} "$PLUGINSDIR\fehler.txt"
      FileOpen $2 "$PLUGINSDIR\fehler.txt" r
      FileReadUTF16LE $2 $1
      FileClose $2
    ${EndIf}
    DetailPrint "$1"
    SetDetailsView show
    MessageBox MB_OK|MB_ICONSTOP "${FEHLERTEXT}$\r$\n$\r$\n$1" /SD IDOK
    Abort "${FEHLERTEXT}"
  ${EndIf}
!macroend

Function Oeffnen
  Exec '"$WINDIR\explorer.exe" "$PROGRAMFILES64\TreiberWaechter\TreiberWaechter.exe"'
FunctionEnd

Function .onInit
  ${IfNot} ${RunningX64}
  ${OrIfNot} ${AtLeastBuild} 19045
    MessageBox MB_OK|MB_ICONSTOP "${PRODUKT} braucht Windows 11 oder Windows 10 Version 22H2 (64 Bit)." /SD IDOK
    SetErrorLevel 3
    Quit
  ${EndIf}
FunctionEnd

!ifdef NUR_DEINSTALLIEREN
Section
  WriteUninstaller "$EXEDIR\Deinstallieren.exe"
SectionEnd
!uninstfinalize 'cp "%1" "${NUR_DEINSTALLIEREN}"'
!else
Section "-Programm"
  InitPluginsDir
  SetOutPath "$PLUGINSDIR\paket"
  DetailPrint "Programmdateien werden entpackt ..."
  SetDetailsPrint none
  File /r "${PAKET}\Programm"
  File /r "${PAKET}\setup"
  SetOutPath "$PLUGINSDIR"
  SetDetailsPrint both
  DetailPrint "Hintergrunddienst wird eingerichtet, das kann eine Minute dauern ..."
  !insertmacro Skript "$PLUGINSDIR\paket\setup\install.ps1" "" "Die Einrichtung ist fehlgeschlagen."
SectionEnd
!endif

Section "un.Programm und Hintergrunddienst"
  SectionIn RO
SectionEnd

Section /o "un.Einstellungen, Verlauf, Sicherungen" UN_DATEN
SectionEnd

Section "-un.Entfernen"
  ; Weg aus dem Programmordner, sonst lässt er sich nicht löschen.
  SetOutPath "$TEMP"
  StrCpy $3 ""
  ${If} ${SectionIsSelected} ${UN_DATEN}
    StrCpy $3 "-DatenLoeschen"
  ${EndIf}
  DetailPrint "Treiber-Wächter wird entfernt ..."
  !insertmacro Skript "$INSTDIR\uninstall.ps1" "$3" "Die Deinstallation ist fehlgeschlagen."
SectionEnd
