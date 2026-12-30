# Roblox Account Manager

Eine Windows-App, um mehrere eigene Roblox-Accounts zu verwalten und zu starten, auch gleichzeitig.

- **Accounts:** suchen, sortieren, gruppieren, mit Alias und Notizen versehen, Status auf einen Blick
- **Anmeldung:** über die offizielle Roblox-Seite, Import von Zugangsdaten aus CSV-Dateien
- **Starten:** per Place-ID, Spiel-Link, Server, Privatserver-Link oder zu einem Spieler, dazu Favoriten und Startprofile
- **Auto-Rejoin:** ein Schalter für alle Accounts, startet 3 Sekunden nach einem Verbindungsabbruch neu
- **Sicherheit:** Daten verschlüsselt auf dem eigenen PC, optionales Master-Passwort, keine Telemetrie, Verbindungen nur zu Roblox

> **Stand:** Version 1.0.0 ist bisher nur mit erfundenen Daten getestet. Echte Anmeldung, echter Spielstart und Auto-Rejoin bei einem echten Verbindungsabbruch stehen noch aus.

## Risiko

Dies ist kein Produkt von Roblox. Mehrfachstart und Auto-Rejoin sind keine Funktionen von Roblox, und Roblox kann Accounts dafür einschränken oder sperren. Die Nutzung erfolgt auf eigenes Risiko. Die App verändert den Roblox-Client nicht, löst keine Captchas und erstellt keine Accounts.

## Installieren

Den Installer gibt es unter [Releases](https://github.com/lompos/RobloxAccountManager/releases/latest). Er ist nicht signiert, deshalb warnt Windows möglicherweise beim Öffnen. Adminrechte sind nicht nötig.

## Installer bauen

Nötig sind Windows 10 oder 11 (64 Bit) und das .NET 10 SDK.

```powershell
powershell -ExecutionPolicy Bypass -File build\release.ps1
```

Das Skript führt die Tests aus, lädt Inno Setup von nuget.org und legt den Installer in `dist\` ab.

## Mehr dazu

- [Anleitung](docs/Anleitung.html) (nach der Installation auch im Startmenü)
- [Entwurf und Aufbau](docs/entwurf-und-plan.md)
- [Aktueller Stand](docs/stand.md)

## Lizenz

[MIT](LICENSE). Die Lizenzen der mitgelieferten Bibliotheken liegen nach der Installation im Ordner `licenses`.
