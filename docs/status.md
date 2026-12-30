# Status, December 30, 2026

Current version: 1.1.0. Build the installer with `build/release.ps1`. Guide: `docs/guide.html`.

## Tested with real accounts
- Version 1.0.0: signing in and launching games. Launches after the first one often showed "The Roblox client did not start" although the game was running.

## Tested with invented data only
- The fix for that error in 1.0.1.
- The FPS limit, with copies of the Roblox settings file.
- The RAM limit, with other processes. An idle Roblox client in the background went from 160 to 81 MB and kept running.
- Automated tests, plus using the app itself: a list of 500 accounts, import, groups, profiles, player search, master password, backup, both languages.
- Arranging up to 12 test windows.
- Installing, updating while the app is running, uninstalling.

## Open
- Launching several real accounts with 1.0.1 or later.
- The RAM and FPS limits in real games, especially FPS below 60.
- Arranging real Roblox windows below their normal minimum size. It works with a test window.
- Auto-rejoin after a real connection loss. So far it is only tested with recreated log lines.