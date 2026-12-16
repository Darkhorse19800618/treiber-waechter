# Treiber-Wächter

Windows-Programm, das Gerätetreiber im Hintergrund aktuell hält. Grundlage ist das
[Lastenheft](https://claude.ai/artifact/3mZR5oCKSzKVYReuL1Z4zU).

Version 0.1.0 ist die erste Testversion.

## Aufbau

| Projekt | Aufgabe |
|---|---|
| `src/TreiberWaechter.Core` | Regeln und Ablauf ohne Windows-Abhängigkeit: Versionsvergleich, Wartezeit, Modi, Ausschlüsse, Verlauf, Sicherungsverwaltung, Erfolgskontrolle. Vollständig getestet. |
| `src/TreiberWaechter.Windows` | Windows-Anbindung: Geräteerkennung (WMI), Treibersuche und Installation über die Windows Update Agent API, Sicherung aus dem Treiberspeicher, Rollback (`UpdateDriverForPlugAndPlayDevices`), Wiederherstellungspunkt, Akku/Netz/CPU. |
| `src/TreiberWaechter.Dienst` | Windows-Dienst (LocalSystem). Zeitplan, Named-Pipe-Schnittstelle für die Oberfläche, Testlauf (`--testlauf`). |
| `src/TreiberWaechter.App` | Oberfläche ohne Adminrechte: Symbol im Infobereich, Benachrichtigungen, Fenster mit Geräten, Verlauf, Sicherungen, Einstellungen. |
| `tests/TreiberWaechter.Core.Tests` | 58 Tests der Kernlogik. |
| `installer/` | Einrichtungs- und Deinstallationsskript, Testlauf, Anleitung. |

Ablauf eines Updates: erkennen → suchen → prüfen → sichern (Treiberpaket und Wiederherstellungspunkt) →
installieren → kontrollieren. Läuft das Gerät danach nicht, wird automatisch zurückgesetzt und die Version gesperrt.

## Stand gegenüber dem Lastenheft

Umgesetzt: F01–F16 und F17 (Export), N01 (nur signierte Treiber aus Windows Update), N03, N04, N05, N06, N08, N09, N10, N12.

Noch offen:

- **Herstellerquellen (Rang 1 und 2)**: NVIDIA, AMD, Intel, Realtek, Drucker- und PC-Hersteller. Die Schnittstelle `IDriverSource` ist vorbereitet; jede Quelle wird einzeln angebunden, weil kaum ein Hersteller eine offizielle Abfrage anbietet.
- **N02** Abgleich mit der Microsoft-Sperrliste für anfällige Treiber (bei Windows-Update-Treibern bereits durch Microsoft abgedeckt, wird mit den Herstellerquellen nötig).
- **N11** signierte, nachladbare Quellenliste.
- **F18/F19** Beta-Treiber und Problemhinweise.
- **F20** Selbstaktualisierung.
- Richtiger Installer (MSI oder Inno Setup) und digitale Signatur des Programms (SmartScreen).
- **N07** Messung von CPU und Speicher im Leerlauf auf echten Testsystemen.

## Bauen

Benötigt das .NET 10 SDK (Linux oder Windows).

```
./build.sh
```

Ergebnis: `artifacts/TreiberWaechter-<Version>.zip` mit eigenständiger Laufzeit (kein .NET auf dem Ziel-PC nötig).
