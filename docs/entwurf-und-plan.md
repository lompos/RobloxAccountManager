# Roblox Account Manager: Entwurf und Plan

Stand: 29.12.2026

## Ziel
Viele eigene Roblox-Accounts an einem Ort verwalten und schnell starten, auch mehrere gleichzeitig. Windows, installierbar, mit kurzer Anleitung.

## Entscheidungen des Nutzers
- Technik wie vorgeschlagen: C#, .NET 10, WPF.
- Mehrfachstart ist immer an und so stabil wie möglich. Auf eigenes Risiko (Roblox-Mitteilung vom 11.12.2026).
- Auto-Rejoin kommt hinein. Auf eigenes Risiko.
- Import speichert nur. Angemeldet wird erst auf Auslösung.

## Nicht enthalten
Captcha-Löser, Massen-Login, Account-Erstellung, Anti-AFK, Makros, Änderungen an Client, Speicher oder Prozess von Roblox, Schließen fremder Handles, Tarnung gegenüber Roblox, Telemetrie, Auto-Update.

## Betrachtete Wege für den Mehrfachstart
1. Namen im Hauptprogramm halten: einfach, geht bei Absturz oder Schließen verloren.
2. Handles im Roblox-Prozess schließen: greift in den geschützten Client ein, verworfen.
3. **Gewählt: eigener Wächterprozess.** Hält die Namen dauerhaft, holt sie zurück, sobald sie frei werden, und endet erst, wenn App und verwaltete Clients geschlossen sind.

## Aufbau
| Projekt | Aufgabe |
|---|---|
| Ram.Core | Modelle, Schnittstellen, Fehler, `RobloxConfig` (alles, was Roblox ändern kann) |
| Ram.Storage | Verschlüsselter Speicher, Sicherungen, Backup-Datei |
| Ram.Import | CSV lesen, Spalten zuordnen, Vorschau |
| Ram.Roblox | Web-Schnittstellen, Link-Erkennung, Start-URI |
| Ram.Launching | Wächter, Startwarteschlange, Prozessbeobachtung, Auto-Rejoin |
| Ram.App | Oberfläche, Loginfenster, `--guard`-Modus |

## Regeln für alle Teile
- .NET 10, `net10.0-windows`, Nullable an, Warnungen sind Fehler.
- Oberfläche und Fehlermeldungen Deutsch, Code und Kommentare Englisch.
- Passwörter, Cookies, Tickets, Privatserver-Codes und Start-URIs nie in Logs, Ausnahmen oder `ToString`.
- Netzwerk nur zu Hosts aus `RobloxConfig.AllowedHosts`.
- Nichts blockiert den UI-Thread. Fehler eines Accounts bleiben bei diesem Account.
- Tests nur mit erfundenen Daten, ohne echte Roblox-Anmeldung und ohne Start des echten Clients.

## Startablauf
Ein Account nach dem anderen: Wächter prüfen, Sitzung holen, Ziel auflösen, Ticket holen, Client starten, auf stabiles Fenster warten, Mindestpause, nächster. Der Prozess wird über die eindeutige `launchtime` zugeordnet. „Im Spiel“ meldet erst die Roblox-Präsenz. Verlangt Roblox eine Prüfung oder bremst, hält die Warteschlange an.

## Auto-Rejoin
Ein Schalter für alle Accounts, ab Werk an (Entscheidung des Nutzers). 3 Sekunden nach dem Verbindungsabbruch startet der Account neu.
Erkannt wird der Abbruch in den lokalen Roblox-Logs (nur lesend), ersatzweise über die Präsenz. Kein Rejoin, wenn der Nutzer das Spiel selbst verlässt oder schließt, bei Spielwechsel, nach „Stoppen“, bei abgelaufener Sitzung, verlangter Prüfung oder wenn der Account anderswo geöffnet wurde (264, 273).
Scheitert ein Versuch: 10, 30, 60, 120 Sekunden Pause, nach 5 Fehlversuchen in Folge Stopp mit Meldung. 2 Minuten stabil im Spiel setzen den Zähler zurück.

## Etappen
1. Kernmodule und lauffähige App: Liste, Import, Anmeldung, Start, Mehrfachstart, Auto-Rejoin.
2. Gruppen, Favoriten, Verlauf, Serverliste, Designs.
3. Startprofile, Spieler beitreten, Fenster anordnen, Backup, automatische Sperre.
4. Gesamttest mit mehreren hundert erfundenen Accounts, Installer, Anleitung.

