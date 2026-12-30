# Treiber-Wächter

Windows-Programm, das Gerätetreiber im Hintergrund aktuell hält. Grundlage ist das
[Lastenheft](https://claude.ai/artifact/3mZR5oCKSzKVYReuL1Z4zU).

Version 0.2.0: Programmteil für die signierte Herstellerliste ist fertig, die Liste selbst (Prüfdienst) folgt.

## Aufbau

| Projekt | Aufgabe |
|---|---|
| `src/TreiberWaechter.Core` | Regeln und Ablauf ohne Windows-Abhängigkeit: Versionsvergleich, Wartezeit, Modi, Ausschlüsse, Verlauf, Sicherungsverwaltung, Erfolgskontrolle. Vollständig getestet. |
| `src/TreiberWaechter.Windows` | Windows-Anbindung: Geräteerkennung (WMI), Treibersuche und Installation über die Windows Update Agent API, Sicherung aus dem Treiberspeicher, Rollback (`UpdateDriverForPlugAndPlayDevices`), Wiederherstellungspunkt, Akku/Netz/CPU. |
| `src/TreiberWaechter.Dienst` | Windows-Dienst (LocalSystem). Zeitplan, Named-Pipe-Schnittstelle für die Oberfläche, Testlauf (`--testlauf`). |
| `src/TreiberWaechter.App` | Oberfläche ohne Adminrechte: Symbol im Infobereich, Benachrichtigungen, Fenster mit Geräten, Verlauf, Sicherungen, Einstellungen. |
| `tests/TreiberWaechter.Core.Tests` | 81 Tests der Kernlogik. |
| `installer/` | Einrichtungs- und Deinstallationsskript, Testlauf, Anleitung. |

Ablauf eines Updates: erkennen → suchen → prüfen → sichern (Treiberpaket und Wiederherstellungspunkt) →
installieren → kontrollieren. Läuft das Gerät danach nicht, wird automatisch zurückgesetzt und die Version gesperrt.

## Stand gegenüber dem Lastenheft

Umgesetzt: F01–F16 und F17 (Export), N01 (nur signierte Treiber aus Windows Update), N03, N04, N05, N06, N08, N09, N10, N12.

Noch offen:

- **Prüfdienst für die Herstellerliste**: läuft täglich bei GitHub, sucht Treiber (zuerst im Microsoft Update Catalog, dann bei Herstellern), prüft Pakete und signiert die Liste. Im Programm fertig: `VendorCatalogSource` (Signatur, Ablaufdatum, nur Herstellerserver, SHA-256, fortsetzbarer Download, Installation per pnputil). Ausgeschaltet, bis `CatalogConfig` Adresse und Schlüssel hat.
- Pakete im EXE-Format (z. B. NVIDIA-Installer) werden noch nicht entpackt, nur zip und cab.
- **N02** Abgleich mit der Microsoft-Sperrliste für anfällige Treiber (bei Windows-Update-Treibern bereits durch Microsoft abgedeckt, wird mit den Herstellerquellen nötig).
- **N11** signierte, nachladbare Quellenliste.
- **F18/F19** Beta-Treiber und Problemhinweise.
- Richtiger Installer (MSI oder Inno Setup) und digitale Signatur des Programms (SmartScreen).
- **N07** Messung von CPU und Speicher im Leerlauf auf echten Testsystemen.

## Selbstaktualisierung (F20)

Der Dienst liest alle 12 Stunden `programm.json` im Zweig `programm`. Die Datei ist mit demselben Schlüssel signiert wie die
Treiberliste und nennt Version, Adresse und SHA-256 des Pakets. Nur neuere Versionen werden angenommen. Eine Kopie der neuen
Version hält den Dienst an, tauscht den Programmordner aus und prüft, ob der neue Dienst antwortet; sonst kommt die alte
Version zurück (`ProgramSwap`). Protokoll: `C:\ProgramData\TreiberWaechter\programm-update.log`.

**Neue Version veröffentlichen:** `Version` in `Directory.Build.props` erhöhen und auf `main` bringen. Der Ablauf
„Veröffentlichung“ testet den Wechsel auf einem echten Windows, baut das Paket, signiert es und stellt es bereit. Danach
richten alle PCs die Version von selbst ein.

## Bauen

Benötigt das .NET 10 SDK (Linux oder Windows).

```
./build.sh
```

Ergebnis: `artifacts/TreiberWaechter-<Version>.zip` mit eigenständiger Laufzeit (kein .NET auf dem Ziel-PC nötig).
