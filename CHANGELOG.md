# Changelog

Changes since the first public release of Satisfactory Dev Mod Manager. The first public release itself is described in the [README](README.md); this file lists what changed in each public update after it.

## 0.4.10 (2026-12-11)

### Added
- **Check again after being away:** when SDMM comes back after 30 minutes or more in the background, it checks GitHub for new builds and reads the selected game or server again, without pop-ups (problems go to the activity log). Set the time (15, 30, 60 or 120 minutes) or turn it off under **Settings → Updates**.

### Changed
- Switching between **My game** and **Server** no longer reads the game or server again each time: it shows what was read last. **Check for new mod builds** reads the selected one again (the other is read again the next time you switch to it), and a change SDMM makes to the side you're not looking at (for example with Sync) makes it read that side again.
- Removing or updating a mod on a hosted SFTP server deletes the old files several at a time instead of one by one. In a test on a hosted server, deleting a 60-file mod took about 1.3 s instead of about 8 s.

## 0.4.9 (2026-12-10)

### Fixed
- Repos added to your sources one at a time (as `owner/repo`) now show their GitHub description. Before, their mods showed "No description." in the details pane, and in the list too unless the mod is on SMR. Without a token, SDMM reads each description once and then keeps it, to save GitHub requests.

## 0.4.8 (2026-12-09)

The command line tool caught up with changes the app got since 0.4.0, and both exes are built with the December 2026 .NET security update.

### Added
- **Command line `deps`:** installs missing or outdated dependencies of one mod (`deps <mod>`) or of every installed mod, from your sources and imported zips, like the app's **Install missing dependencies**. `mods` points it out when something is missing.

### Changed
- Built with the December 2026 .NET 10 security update (runtime 10.0.16, SDK 10.0.405). Several of its fixes apply to this program's downloads and file handling: network connections on Windows, and reading zip files and JSON.
- **Command line `modpack`:**
  - Mods that can't be found are left out and listed with the reason (a repo that isn't in your sources or can't be read, or no such build), and the rest of the modpack is applied, as in the app since 0.4.4. It exits with 3 when something was left out.
  - With `--newest`, a saved modpack is updated to the newer versions it installed, as in the app.
- **Command line, other changes:**
  - Installing one mod on a server no longer asks first, as in the app since 0.4.5.
  - It warns about low disk space before downloading, and when removing a mod that other installed mods need.
  - On a hosted server it connects once per command and plans from the mods it has just read, instead of connecting and reading the server again for each step.
  - A server that locks its files partway through an install is now reported as locked (exit code 4).
  - Clearer wording in several messages.

### Fixed
- Applying a saved modpack with the command line tool also recorded its changes in the modpack the game or server followed before. They now only go into the applied modpack, which becomes the followed one.

## 0.4.7 (2026-12-05)

### Changed
- Clearer wording in several hints and messages, including the Sync with server explanation, errors about invalid version ranges in a `.uplugin`, and the message shown when a server's key has changed.

### Fixed
- The update prompt said startup update checks could be turned off in the sidebar; they're under **Settings → Updates**.

## 0.4.6 (2026-12-04)

### Changed
- Moved the alternate mode into its own program.

## 0.4.5 (2026-12-03)

### Changed
- **Fewer pop-ups when changing a server's mods:** installing or updating one mod on a server no longer asks "Install … on the server?" first, and the "Restart the server" message you had to click away after every change is now a banner over the server's mod list. Hide the banner once the server has restarted. On hosts that lock the server's files while it runs, it also goes away by itself the next time SDMM finds them locked. Applying a modpack to a server no longer ends with its own "Modpack applied" message either. Real warnings (missing or mismatched dependencies, low disk space, VirusTotal, a locked server) still ask.
- **Hosted SFTP servers are much faster to work with:**
  - SDMM reads up to 16 mod folders at a time instead of one after another. On a test server with 43 mods about 60 ms away, reading them went from about 32 seconds to about 3.
  - The check that the server's Mods folder can be changed runs while the mods are read, not after.
  - Installing uploads a mod's files several at a time, and no longer checks the mod's folder before every file.
  - The connection stays open between actions (closed after 3 minutes unused), instead of connecting again for every install, refresh and check, which took about 2 seconds each time.
  - A request the server never answers now fails after 2 minutes instead of waiting forever.
  - FTP servers work as before: one request at a time, a new connection for each action.

## 0.4.4 (2026-11-22)

### Added
- **Saved or newest versions:** applying a modpack when newer versions of its mods are available lists them and asks whether to keep the saved versions or update. Updating also updates the modpack. This replaces the "Use the newest versions" checkbox in the Modpacks window, and also applies to a modpack picked in the main window or applied from its banner.
- **Missing GitHub sources:** importing or applying a modpack with dev builds from GitHub repos that aren't in your sources offers to add them. Applying no longer stops at mods it can't find; they're listed and left out, and the rest of the modpack is applied.
- **Mods SMR reports as broken or damaged** are marked in red or yellow, with SMR's note, in the mod list and in the Modpacks and Compare windows. SDMM uses the report for your game's branch (Early Access or Experimental) when it can tell it from Steam or Epic.
- The Modpacks and Compare windows have a **Note** column: broken or damaged on SMR, or a GitHub repo that isn't in your sources.

### Fixed
- Using the newest versions could install a pre-release even with pre-release builds switched off, and reinstalled mods that were already at the newest version. Both apply to the command line tool's `modpack --newest` too, which now also lists what it updates.
- An open Modpacks window now shows the changes applying a modpack made to it.
- The search box has a name for screen readers.

## 0.4.3 (2026-11-17)

### Added
- **Compare modpacks:** **Compare…** in the Modpacks window shows two modpacks side by side: the mods both have, and the ones each is missing, with tabs to show only one group. A mod in both is marked when its version, source, side or on/off switch differs.

### Changed
- Updated the SFTP library (SSH.NET 2026.0.1): hardening fixes and better throughput on high-latency connections.

## 0.4.2 (2026-11-14)

### Changed
- Built with the November 2026 .NET 10 security update (runtime 10.0.15, SDK 10.0.404).
- Mods from ficsit.app are only installed when SMR lists a SHA-256 checksum for the file and the download matches it. Before, a file without a checksum was used unchecked; only a few mods from 2019, which don't run on today's game, lack one.
- A GitHub download that redirects to a plain `http://` address is now refused instead of followed.

## 0.4.1 (2026-11-10)

### Added
- **Settings → Security → Show server login names in log files** (off by default).

### Changed
- Installing and updating on a hosted (SFTP/FTP) server is much faster: SDMM plans from the list of mods it has just read instead of reading every mod on the server again, and listing a folder over SFTP takes one request fewer. With the detailed log on, each full read of an install is logged with how long it took.
- The log files no longer contain server login names or your Windows user name: a server's address is written as `sftp://<login>@host` and your user folder as `%USERPROFILE%`, so logs can be shared in a bug report.

## 0.4.0 (2026-11-10)

### Added
- **Filters and sorting:** the filter list next to the search box is now a **Filters** menu. Combine where a mod is available from (GitHub, imported zip), who installed it here (SDMM, SMM, the host or by hand), installed or not, and "updates available" or "has problems", and sort by name, needs attention first, installed first or newest release. The old filters are one-click quick filters in the same menu, and the filters in effect show under the search box, each with an × to remove it.
- **Where each mod comes from:** every row in the list now says what it can be installed from and who installed the copy here, for example "Available: GitHub · Installed by SMM".
- **Active modpack:** each game or server can follow a modpack, picked under the game or server list, like SMM's profiles. Installs, updates and removals made in SDMM (and the command line tool) update it. When the game or server differs from it because of changes made elsewhere, a banner says what's different and offers **Update the modpack** or **Apply the modpack**. Applying a saved modpack makes it the one that game or server follows.
- **Duplicate** in the Modpacks window makes a separate copy of a modpack.
- From this version on, the app's update also updates `SatisfactoryDevModManager-cli.exe` when it's next to the app (the update to this version is still done by the version you have, so replace the command line tool by hand once). It's never downloaded otherwise.

### Changed
- In the Modpacks window, "Goes on" is now **Install on** (Games and servers / Players' games only / Servers only). A side worked out from the mod's files is marked "auto"; one you picked shows a button to go back to automatic.
- Renaming a modpack takes effect with Enter or the new **Rename** button, without closing the window. A name another modpack already has gets a number added.
- The option to remove other mods when applying a modpack now says what it does: "Also remove mods that aren't in this modpack (only ones SDMM installed)".
- The list is sorted by the name it shows.

### Fixed
- Searching didn't find mods by the name shown in the list when that differs from the mod reference (the name from SMR). It now also searches that name and the authors.

## 0.3.0 (2026-11-09)

### Added
- **Command line tool:** `SatisfactoryDevModManager-cli.exe` lists your games, servers and dev mods, installs, updates and removes dev builds, updates everything with a newer build, matches a game with a server, and applies modpacks, using the app's settings. Confirmations can be answered with `--yes` for scripts, and exit codes report what happened. See the README's "Command line" section.

### Fixed
- When a newer build of an installed mod is available, it's now selected in the version list, so the button says "Update to …" straight away instead of needing a different version picked first.
- The My game / Server switch and the game and server lists stay usable while SDMM is reading a server or checking for new builds. Picking another one stops the read in progress, so a slow server no longer locks you out until it finishes.
- **Sync with server** now lists every mod on either side, including ones installed by SMM, the host or by hand and ones already in sync, with what will change at the top.
- **Match** showed its "installed, restart the server" message after the first part finished while the rest was still running. It now shows the step it's on and one message when everything is done. Applying a modpack to a server works the same way.
- The server banner no longer shows the login name in the server's address, so screenshots don't share it.

## 0.2.2 (2026-11-08)

### Fixed
- The grey placeholder text in the search box and the token and key boxes started to the left of where typing starts. It now lines up with the cursor. Text boxes keep their size.

## 0.2.1 (2026-11-08)

### Fixed
- A launch option still being typed was lost if Settings was closed with Enter, Esc or the window's X; it's now kept.
- `crash.log` was created on every start (with a startup line) even without a crash. It's now only written when there's a crash, and each entry includes the SDMM version and Windows build.
- Reading a hosted server that's running showed the "server is probably running" prompt again on every refresh. When you're only looking, it's now asked once per server per session; changes still always ask.
- VirusTotal checks now keep to the free key's limit of 4 a minute across installs done one after another, instead of starting fresh for each.
- When one dependency is needed by several mods with different version ranges, the banner now lists each mod's own range.
- A few messages still named windows and buttons that have since been renamed ("Sources", "Check GitHub"); they now match.

### Changed
- Cached SMR logos not used for 30 days are deleted, so the cache doesn't keep growing; they're downloaded again when needed.
- Updated System.Security.Cryptography.ProtectedData (which encrypts saved tokens, keys and passwords) to 10.0.14.

## 0.2.0 (2026-11-08)

### Added
- **Crash log:** unexpected errors are always saved to `crash.log` next to the settings file (under 1 MB), and the error message says where it is.
- **Detailed log (off by default):** turn it on under Settings → Storage to record everything SDMM does to your PC and servers, its web requests and errors in full, in `sdmm.log` (under 5 MB, oldest lines dropped first). Logs never contain tokens, keys or passwords.
- **Optional VirusTotal check:** under Settings → Security, with your own free VirusTotal API key, SDMM checks each mod file the first time it's installed and asks before installing one that antivirus engines flag. Off by default; it looks files up by fingerprint only, unless you also allow uploading files VirusTotal hasn't seen.
- **Launch options per game:** Settings → Games & servers has a Launch options column where you can set the switches **Play** passes to each game, for example `-DX12` or `-log`. Steam's own launch options don't apply when SDMM starts a game, because it runs that install's exe directly.
