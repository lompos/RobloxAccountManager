# Roblox Account Manager: design

## Goal
Manage many of your own Roblox accounts in one place and launch them quickly, several at once if needed. For Windows, with an installer and a short guide.

## Decisions
- C#, .NET 10, WPF.
- Running several accounts at once is always on and as stable as possible, at the user's own risk (Roblox notice of December 11, 2026).
- Auto-rejoin is included, also at the user's own risk.
- The import only saves. Signing in happens when the user asks for it.
- English is the default language, German can be chosen in the settings.

## Left out on purpose
Captcha solver, mass login, account creation, anti-AFK, macros, changes to the Roblox client or the content of its memory, closing handles of other processes, hiding from Roblox, telemetry, automatic updates.

## Ways to run several clients
1. Hold the names in the main program: simple, but lost when the app crashes or closes.
2. Close handles inside the Roblox process: tampers with the protected client, rejected.
3. **Chosen: a separate guard process.** It holds the names, takes them back as soon as they are free, and only ends when the app and all managed clients are closed.

## Structure
| Project | Purpose |
|---|---|
| Ram.Core | Models, interfaces, errors, texts, `RobloxConfig` (everything Roblox may change) |
| Ram.Storage | Encrypted storage, daily backups, backup file |
| Ram.Import | Reading CSV files, assigning columns, preview |
| Ram.Roblox | Web interfaces, link recognition, launch URI |
| Ram.Guard | Guard process, finding and closing Roblox processes |
| Ram.ClientLog | Reads connection events from the local Roblox logs |
| Ram.Launching | Launch queue, monitoring, auto-rejoin |
| Ram.App | User interface, sign-in window, `--guard` mode |

## Rules for all parts
- .NET 10, `net10.0-windows`, nullable enabled, warnings are errors.
- Code, comments and texts are English. Texts for the user go through `L.T("...")`, `L.F($"...")` or `{l:T '...'}` in XAML. German translations are in `src/Ram.Core/German.cs`, and a test checks that none is missing.
- Passwords, cookies, tickets, private server codes and launch URIs never appear in logs, exceptions or `ToString`.
- Network access only to hosts in `RobloxConfig.AllowedHosts`.
- Nothing blocks the UI thread. An error of one account stays with that account.
- Tests use invented data only, no real Roblox sign-in and no real client.

## Launching
One account after another: check the guard, get the session, resolve the target, get the ticket, start the client, wait for a stable window, minimum pause, next account. The process is matched through its unique `launchtime`. The client log or Roblox presence confirms that an account is in a game. When Roblox asks for a verification or limits requests, the queue waits.

## RAM and FPS limits
Both are off by default and apply to all Roblox windows.
- **RAM:** when a client uses more than the limit, Windows is asked to empty its working set (`K32EmptyWorkingSet`). Pages the client still needs come back by themselves. A hard limit through a job object was rejected, because the client would crash there. Checked every 5 seconds, at most one trim per client every 30 seconds, none in the first 30 seconds.
- **FPS:** `FramerateCap` in `GlobalBasicSettings_13.xml`. Fast flags no longer work for this, Roblox has only accepted flags from its allowlist since September 2025. Roblox saves the file when a client closes, so the value is written again right before every launch. The previous value is remembered and comes back when the limit is turned off.

## Arranging windows
The minimum size comes from the game window itself, Windows asks it whenever its size changes. The app resizes with `SWP_NOSENDCHANGING`, which skips that question. If the game goes back to a larger size, the windows overlap evenly.

## Auto-rejoin
One switch for all accounts, on by default. The account launches again 3 seconds after a connection loss.
The loss is detected in the local Roblox logs (read-only), with presence as a fallback. There is no rejoin when the user leaves or closes the game, on teleports, after "Stop", with an expired session, when a verification is needed, or when the account was opened elsewhere (264, 273).
After a failed attempt the app waits 10, 30, 60 and then 120 seconds. After 5 failed attempts in a row it stops with a message. Two stable minutes in a game reset the counter.