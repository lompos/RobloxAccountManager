# Roblox Account Manager

A Windows app to manage and launch several of your own Roblox accounts, even at the same time. In English and German.

- **Accounts:** search, sort, group, add aliases and notes, see the status at a glance
- **Sign-in:** through the official Roblox page, credentials can be imported from CSV files
- **Launching:** by place ID, game link, server, private server link or into a player's server, with favorites and launch profiles
- **Auto-rejoin:** one switch for all accounts, launches again 3 seconds after a connection loss
- **Performance:** optional RAM limit per Roblox window and FPS limit from 5 to 240 for less CPU load
- **Security:** data encrypted on your own PC, optional master password, no telemetry, connections to Roblox only

> **Status:** signing in and launching games have worked with real accounts. The launch fix in 1.0.1, the RAM and FPS limits and smaller windows in 1.1.0 and auto-rejoin after a real connection loss are so far not confirmed in real games.

## Risk

This is not a Roblox product. Running several accounts at once and auto-rejoin are not Roblox features, and Roblox may restrict or ban accounts for using them. Use the app at your own risk. It does not modify the Roblox client. The optional limits ask Windows to free the RAM of the client and change one value in the Roblox settings file. The app does not solve captchas or create accounts.

## Install

Download the installer from [Releases](https://github.com/lompos/RobloxAccountManager/releases/latest). It is not signed, so Windows may show a warning when you open it. Administrator rights are not needed.

The app starts in English. To use it in German, open **Settings** and change **Language**.

## Build the installer

You need Windows 10 or 11 (64-bit) and the .NET 10 SDK.

```powershell
powershell -ExecutionPolicy Bypass -File build\release.ps1
```

The script runs the tests, downloads Inno Setup from nuget.org and puts the installer into `dist\`.

## More

- [Guide](docs/guide.html) ([German](docs/guide.de.html)), also in the Start menu after installation
- [Design and structure](docs/design.md)
- [Current status](docs/status.md)

## License

[MIT](LICENSE). The licenses of the bundled libraries are in the `licenses` folder after installation.