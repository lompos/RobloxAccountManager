# Stand 30.12.2026

## Fertig
- Liste, Import, Anmeldefenster, Speicher, Mehrfachstart, Startwarteschlange, Auto-Rejoin.
- Installer (`build/release.ps1`): Installation, Start und Update bei laufender App getestet.

## Eingebaut, aber noch nicht fertig getestet
- Startprofile, Spieler beitreten, Fenster anordnen, Abmelden, Menü zum Umbenennen und Löschen von Gruppen.
- Master-Passwort und Sicherung über die Einstellungen (der Speicher selbst hat bestandene Tests).
- Deinstallation: Der leere Programmordner blieb stehen. Korrektur steht in `build/installer.iss`, Installer danach noch nicht neu gebaut.

## Offen
1. Diese Funktionen in der App prüfen, Fehler beheben, passende Tests ergänzen.
2. Gesamte Tests ausführen, Installer neu bauen, Installation, Update und Deinstallation erneut prüfen.
3. Kurze Anleitung schreiben.
4. Erste echte Anmeldung und erster echter Start durch den Nutzer, am besten mit einem unwichtigen Account.