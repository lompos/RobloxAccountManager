# Roblox Account Manager: Entwurf und Plan

Stand: 29.12.2026

## Ziel
Viele eigene Roblox-Accounts an einem Ort verwalten und schnell starten, auch mehrere gleichzeitig. Windows, installierbar, mit kurzer Anleitung.

## Entscheidungen des Nutzers
- Technik wie vorgeschlagen: C#, .NET 10, WPF.
- Mehrfachstart ist immer an und so stabil wie mÃ¶glich. Auf eigenes Risiko (Roblox-Mitteilung vom 11.12.2026).
- Auto-Rejoin kommt hinein. Auf eigenes Risiko.
- Import speichert nur. Angemeldet wird erst auf AuslÃ¶sung.

## Nicht enthalten
Captcha-LÃ¶ser, Massen-Login, Account-Erstellung, Anti-AFK, Makros, Ã„nderungen an Client, Speicher oder Prozess von Roblox, SchlieÃŸen fremder Handles, Tarnung gegenÃ¼ber Roblox, Telemetrie, Auto-Update.

## Betrachtete Wege fÃ¼r den Mehrfachstart
1. Namen im Hauptprogramm halten: einfach, geht bei Absturz oder SchlieÃŸen verloren.
2. Handles im Roblox-Prozess schlieÃŸen: greift in den geschÃ¼tzten Client ein, verworfen.
3. **GewÃ¤hlt: eigener WÃ¤chterprozess.** HÃ¤lt die Namen dauerhaft, holt sie zurÃ¼ck, sobald sie frei werden, und endet erst, wenn App und verwaltete Clients geschlossen sind.

## Aufbau
| Projekt | Aufgabe |
|---|---|
| Ram.Core | Modelle, Schnittstellen, Fehler, `RobloxConfig` (alles, was Roblox Ã¤ndern kann) |
| Ram.Storage | VerschlÃ¼sselter Speicher, Sicherungen, Backup-Datei |
| Ram.Import | CSV lesen, Spalten zuordnen, Vorschau |
| Ram.Roblox | Web-Schnittstellen, Link-Erkennung, Start-URI |
| Ram.Launching | WÃ¤chter, Startwarteschlange, Prozessbeobachtung, Auto-Rejoin |
| Ram.App | OberflÃ¤che, Loginfenster, `--guard`-Modus |

## Regeln fÃ¼r alle Teile
- .NET 10, `net10.0-windows`, Nullable an, Warnungen sind Fehler.
- OberflÃ¤che und Fehlermeldungen Deutsch, Code und Kommentare Englisch.
- PasswÃ¶rter, Cookies, Tickets, Privatserver-Codes und Start-URIs nie in Logs, Ausnahmen oder `ToString`.
- Netzwerk nur zu Hosts aus `RobloxConfig.AllowedHosts`.
- Nichts blockiert den UI-Thread. Fehler eines Accounts bleiben bei diesem Account.
- Tests nur mit erfundenen Daten, ohne echte Roblox-Anmeldung und ohne Start des echten Clients.

## Startablauf
Ein Account nach dem anderen: WÃ¤chter prÃ¼fen, Sitzung holen, Ziel auflÃ¶sen, Ticket holen, Client starten, auf stabiles Fenster warten, Mindestpause, nÃ¤chster. Der Prozess wird Ã¼ber die eindeutige `launchtime` zugeordnet. â€žIm Spielâ€œ meldet erst die Roblox-PrÃ¤senz. Verlangt Roblox eine PrÃ¼fung oder bremst, hÃ¤lt die Warteschlange an.

## Auto-Rejoin
Pro Account schaltbar. Wiederholung nach 15, 30, 60, 120, 300 Sekunden, hÃ¶chstens 5 Versuche in 30 Minuten, danach Stopp mit Meldung. Kein Rejoin nach â€žStoppenâ€œ, bei abgelaufener Sitzung oder verlangter PrÃ¼fung.

## Etappen
1. Kernmodule und lauffÃ¤hige App: Liste, Import, Anmeldung, Start, Mehrfachstart, Auto-Rejoin.
2. Gruppen, Favoriten, Verlauf, Serverliste, Designs.
3. Startprofile, Spieler beitreten, Fenster anordnen, Backup, automatische Sperre.
4. Gesamttest mit mehreren hundert erfundenen Accounts, Installer, Anleitung.

