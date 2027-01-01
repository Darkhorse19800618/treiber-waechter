# Treiber-Wächter

Windows-Programm, das Gerätetreiber im Hintergrund aktuell hält. Grundlage ist das
[Lastenheft](https://claude.ai/artifact/3mZR5oCKSzKVYReuL1Z4zU).

## Herunterladen

> **Bitte vorher lesen:** Der Treiber-Wächter ist ein privates Hobbyprojekt und noch in Erprobung. Bisher lief er nur auf wenigen PCs.
> Die Nutzung erfolgt auf eigenes Risiko und ohne Gewähr. Auch ein offizieller Treiber kann im Einzelfall Probleme machen.
> Sichere deshalb vorher deine wichtigen Daten: Das Programm sichert nur Treiber, nicht deine eigenen Dateien.

[TreiberWaechter-Setup.exe](https://github.com/Darkhorse19800618/treiber-waechter/releases/latest/download/TreiberWaechter-Setup.exe)
für Windows 11 und Windows 10 22H2. Das Setup ist noch nicht digital signiert, deshalb warnt Windows beim Start:
„Weitere Informationen“, dann „Trotzdem ausführen“.

## Lizenzen

Das Programm enthält keine Treiber, es lädt sie direkt bei Microsoft oder beim Hersteller. Für jeden Treiber gelten dessen
Lizenzbedingungen; das Setup holt dafür die Zustimmung ein. Die Lizenzen der enthaltenen Bausteine (.NET, Windows SDK, NSIS) stehen in
[`lizenzen/`](lizenzen/LIZENZEN.txt). `build.sh` legt sie samt den Texten der mitgelieferten .NET-Laufzeit in den Programmordner.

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
| `setup/` | Setup-Programm und `Deinstallieren.exe` (NSIS). Beide rufen die Skripte aus `installer/setup` auf. |

Ablauf eines Updates: erkennen → suchen → prüfen → sichern (Treiberpaket und Wiederherstellungspunkt) →
installieren → kontrollieren. Läuft das Gerät danach nicht, wird automatisch zurückgesetzt und die Version gesperrt.

## Sicherheitsnetz

Windows meldet einen Wiederherstellungspunkt als erstellt, während die Schattenkopie noch entsteht. Endet der anlegende Prozess
vorher, verschwindet der Punkt wieder (Ereignis VSS 8193, `QueryFullProcessImageNameW`). Deshalb legt ihn ein eigener Hilfsprozess an
(`SrClient`, `--wiederherstellungspunkt`), der erst endet, wenn der Punkt wirklich da ist. Scheitert es, nennt die Meldung den Grund
aus dem Windows-Protokoll. Der Ablauf „Sicherheitsnetz“ prüft das auf Windows 11 und spielt Sichern, Ersetzen und Zurückholen mit
Testtreibern durch.

Jede Installation steht vor dem Eingriff in `EngineState.Running`. Steht sie beim Start des Dienstes noch da (Stromausfall, Absturz),
sieht er nach, was angekommen ist, und setzt ein gestörtes Gerät auf die Sicherung zurück.

## Netzwerkdrucker

`PrinterInventory` liest Netzwerkdrucker aus der Druckerliste von Windows. Sie erscheinen mit Treiberversion als „Nur Anzeige“ und werden
nie aktualisiert, weil ein neuer Treiber im Treiberspeicher an einer bestehenden Warteschlange nichts ändert. USB-Drucker laufen wie andere Geräte.
PDF- und Bilddrucker erscheinen nicht: Als Netzwerkdrucker zählt nur, wessen Anschluss erkennbar ins Netz führt (`NetworkPrinters`).

## Treiberquelle sperren

Liefert eine Quelle wiederholt fehlerhafte Pakete, kommt ihre Kennung (`hersteller`, `hersteller-beta`, `lenovo`, `dell`, `hp`, `asus`, `wu`)
in `pruefdienst/gesperrte-quellen.json`, zum Beispiel `["hp"]`. Der Ablauf „Problemliste“ verteilt das signiert, ohne neue Programmversion.

## Zusammenspiel mit Windows Update

Der Treiber-Wächter merkt sich, welche Version er je Gerät installiert hat (`EngineState.InstalledDrivers`). Setzt Windows
Update oder ein anderes Programm danach eine ältere Version ein, zeigt das Gerät „Konflikt, bitte entscheiden“ und nichts
wechselt von selbst zurück (`DriverConflicts`). Neuere oder genauer passende Treiber von Windows bleiben ohne Rückfrage.
Solange Windows Update selbst installiert, warten eigene Installationen.

## Bekannte Probleme (F19)

`pruefdienst/probleme.json` nennt Treiberversionen mit ernsten bekannten Problemen (Abstürze, Bluescreens, Geräteausfall). Der Ablauf
„Problemliste“ signiert die Datei und legt sie in den Zweig `probleme`; die PCs lesen sie bei jeder Prüfung, ohne neue
Programmversion. Ein betroffenes Update wird nie automatisch installiert, auch nicht über „Alle installieren“: Das Gerät zeigt
„Bekanntes Problem, bitte entscheiden“. Gibt es eine neuere Version ohne Problem, wird diese genommen. Betrifft das Problem den schon
installierten Treiber, gibt es einmal einen Hinweis.

Neuer Eintrag: Versionen so, wie Windows sie zeigt (NVIDIA 595.59 = `32.0.15.9559`), `hardwareIds` als Anfang der betroffenen
Kennungen, `url` als Beleg. `confirmed` nur auf `true`, wenn Hersteller oder Microsoft das Problem bestätigen. Optional `fixedIn`,
`minOsBuild` und `maxOsBuild`.

## Beta-Treiber (F18)

Vorabversionen gibt es nur für Geräte, bei denen der Nutzer sie erlaubt hat (`Settings.BetaDevices`), und sie werden nie von selbst
installiert. Fertige Versionen gehen vor; die Beta kommt erst an die Reihe, wenn keine neuere fertige Version ohne bekanntes Problem da ist.

Der Prüfdienst schreibt sie in eine eigene signierte Liste (`beta-liste.json` im Zweig `liste`), weil Programmversionen bis 0.11.0 eine
Beta in der normalen Liste statt des fertigen Treibers auswählen und dann gar nichts anbieten würden. Quellen:

- NVIDIA: Betas aus der Treibersuche von NVIDIA kommen automatisch in die Liste (nur Desktop-Grafikkarten). Hotfix-Treiber meldet diese
  Suche nicht, und die Hotfix-Seiten verbieten automatische Abrufe. Deshalb stehen sie von Hand in `pruefdienst/beta.json`. Einträge, die
  nicht neuer sind als der fertige Treiber, überspringt der Prüfdienst.
- Intel: Beta-Grafiktreiber gibt es nur als Installationsprogramm, das Windows nicht entpacken kann. AMD weist Downloads ab. Die
  Kataloge von Microsoft, Lenovo, Dell, HP und ASUS kennzeichnen keine Betas.

Auch für Betas gelten WHQL-Signatur, Sperrliste und SHA-256.

## Stand gegenüber dem Lastenheft

Umgesetzt: F01–F16 und F17 (Export), F18, F19, F20, N01, N02 (Sperrliste: `DriverBlocklist`, Prüfdienst und PC-Herstellerpakete), N03, N04, N05, N06, N08, N09, N10, N12.

Noch offen:

- **N11** nur teilweise: Hersteller in der Treiberliste lassen sich ohne neue Programmversion ergänzen, eigene Kataloge von PC-Herstellern nicht.
- Digitale Signatur des Programms (SmartScreen). Das Setup-Programm gibt es seit 0.9.0.
- **N07** am echten PC nachmessen: 0.13.0 brauchte dort am 01.01.2027 nach geschlossenem Fenster 56 MB, seit 0.13.1 gibt
  `MemoryRelease` den Speicher regelmäßig frei. Auf dem Windows-Rechner von GitHub prüft der Ablauf „Verbrauch“ die Grenzwerte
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

Benötigt Linux mit .NET 10 SDK, `zip` und NSIS (`apt install nsis`).

```
./build.sh
```

Ergebnis: `artifacts/TreiberWaechter-Setup.exe` zum Weitergeben und `artifacts/TreiberWaechter-<Version>.zip` für die
Selbstaktualisierung und den Testlauf, beide mit eigenständiger Laufzeit (kein .NET auf dem Ziel-PC nötig).
