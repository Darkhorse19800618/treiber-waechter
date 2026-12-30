# Treiber-Wächter

Windows-Programm, das Gerätetreiber im Hintergrund aktuell hält. Grundlage ist das
[Lastenheft](https://claude.ai/artifact/3mZR5oCKSzKVYReuL1Z4zU).

## Treiberquellen

| Quelle | Wer sucht | Umfang |
|---|---|---|
| Windows Update | der PC | alles, was Microsoft diesem PC anbietet |
| Microsoft Update Catalog | Prüfdienst, signierte Liste | Komponenten- und Zubehörhersteller, siehe `pruefdienst/suchbegriffe.json` |
| NVIDIA, Intel (Netzwerkkarten) | Prüfdienst, signierte Liste | direkt vom Hersteller |
| Lenovo, Dell, HP, ASUS-Notebooks | der PC | Treiberliste genau dieses Modells |

Neue Hersteller im Microsoft-Katalog brauchen nur einen Eintrag in `pruefdienst/suchbegriffe.json`: `byName` sucht nach
Herstellernamen statt Gerätekennung, `maxAgeYears` erlaubt ältere Treiber, `pages` liest weitere Ergebnisseiten.

Nicht angebunden (Stand 30.12.2026): MSI und Gigabyte weisen automatische Abfragen ab, AMD weist direkte Downloads ab,
Acer war nicht erreichbar, der Fujitsu-Katalog enthält nur Server.

## Aufbau

| Projekt | Aufgabe |
|---|---|
| `src/TreiberWaechter.Core` | Regeln und Ablauf ohne Windows-Abhängigkeit: Versionsvergleich, Wartezeit, Modi, Ausschlüsse, Verlauf, Sicherungsverwaltung, Erfolgskontrolle. Vollständig getestet. |
| `src/TreiberWaechter.Windows` | Windows-Anbindung: Geräteerkennung (WMI), Treibersuche und Installation über die Windows Update Agent API, Sicherung aus dem Treiberspeicher, Rollback (`UpdateDriverForPlugAndPlayDevices`), Wiederherstellungspunkt, Akku/Netz/CPU. |
| `src/TreiberWaechter.Dienst` | Windows-Dienst (LocalSystem). Zeitplan, Named-Pipe-Schnittstelle für die Oberfläche, Testlauf (`--testlauf`). |
| `src/TreiberWaechter.App` | Oberfläche ohne Adminrechte: Symbol im Infobereich, Benachrichtigungen, Fenster mit Geräten, Verlauf, Sicherungen, Einstellungen. |
| `tests/TreiberWaechter.Core.Tests` | Tests der Kernlogik. |
| `installer/` | Einrichtungs- und Deinstallationsskript, Testlauf, Anleitung. |

Ablauf eines Updates: erkennen → suchen → prüfen → sichern (Treiberpaket und Wiederherstellungspunkt) →
installieren → kontrollieren. Läuft das Gerät danach nicht, wird automatisch zurückgesetzt und die Version gesperrt.

## Zusammenspiel mit Windows Update

Der Treiber-Wächter merkt sich, welche Version er je Gerät installiert hat (`EngineState.InstalledDrivers`). Setzt Windows
Update oder ein anderes Programm danach eine ältere Version ein, zeigt das Gerät „Konflikt, bitte entscheiden“ und nichts
wechselt von selbst zurück (`DriverConflicts`). Neuere oder genauer passende Treiber von Windows bleiben ohne Rückfrage.
Solange Windows Update selbst installiert, warten eigene Installationen.

## Stand gegenüber dem Lastenheft

Umgesetzt: F01–F16 und F17 (Export), F20, N01, N02 (Sperrliste: `DriverBlocklist`, Prüfdienst und PC-Herstellerpakete), N03, N04, N05, N06, N08, N09, N10, N12.

Noch offen:

- **N11** nur teilweise: Hersteller in der Treiberliste lassen sich ohne neue Programmversion ergänzen, eigene Kataloge von PC-Herstellern nicht.
- **F18/F19** Beta-Treiber und Problemhinweise.
- Richtiger Installer (MSI oder Inno Setup) und digitale Signatur des Programms (SmartScreen).
- **N07** auf Pascals PCs nachmessen. Auf dem Windows-Rechner von GitHub prüft der Ablauf „Verbrauch“ die Grenzwerte
  (30.12.2026: Dienst und Symbol zusammen 0,05 % CPU, 13 bis 17 MB; vorher 121 MB).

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
