# FocusRGB Steam plugin

This official [FocusRGB](https://github.com/FocusRGB/FocusRGB) discovery plugin reads the current
Windows user's local Steam library metadata and app manifests. It returns installed games and the
file names of executables found below each game's installation directory through the FocusRGB 1.8
`catalog/list(game)` contract.

The plugin does not start Steam, launch games, inspect running processes or memory, collect
telemetry, or control lighting. Local installation paths never leave the plugin. Its manifest
therefore declares only `filesystem.read`.

Catalog requests share one background scan with a three-second response budget, below the host's
five-second timeout. The scan continues to completion after the caller stops waiting. Slow scans
return cached or partial games with `catalog-scan-incomplete` and no fresh timestamp. The last
complete catalog is saved atomically as `catalog-cache.json` in `FOCUSRGB_PLUGIN_DATA_DIRECTORY`
and restored on cold startup, merged with fresh results until a full scan reconciles removals.
Unreadable library metadata retains cached games rather than declaring them uninstalled.
Cancellation stops waiting immediately, and plugin shutdown cancels the shared scan. A blocked
filesystem call cannot be forcibly interrupted, but it never spawns duplicate scans or holds up
a catalog response beyond its budget.

## Configure Steam

Configure the plugin from FocusRGB's Plugins tab. `steamRoot` overrides automatic detection;
`extraLibraryFolders` is a JSON array of additional library roots. Both default to empty, leaving
automatic detection and `libraryfolders.vdf` unchanged. Each path must be absolute, local,
accessible and contain `steamapps`; UNC/network and relative paths are rejected. Duplicates are
removed case-insensitively. A scan still reads at most 64 combined libraries and 4096 manifests,
with the three-second response budget and persisted cache described above.

In **Discovery**, enable **Hide unavailable games** (`hideUnavailableGames`) to omit games
with missing installation folders or no recognized Windows executable. It defaults to off,
including for older settings. The cache always keeps the full catalog.

**Status** shows the detected or configured Steam path and the last complete scan's distinct
library count and game total before filtering. Counts show "Not scanned yet" until a scan
finishes. Reopen Configure to see background updates. These values come from `defaults.json`
and are omitted when saving settings.

Settings live in `settings.json` under `FOCUSRGB_PLUGIN_DATA_DIRECTORY`, outside the package.
Saving in the host restarts the plugin; invalid settings disable discovery with a Configure
message rather than crashing or reading arbitrary paths. The Configure layout requires a protocol 1.8 host.

## Build and test

`FocusRgb.PluginSdk` 1.8.0 restores from nuget.org without repository credentials:

```powershell
dotnet restore FocusRGB-Plugin-Steam.slnx
dotnet build FocusRGB-Plugin-Steam.slnx -c Release --no-restore --disable-build-servers
$env:MSBUILDDISABLENODEREUSE = "1"
dotnet test --solution FocusRGB-Plugin-Steam.slnx -c Release --no-build
dotnet build-server shutdown
```

Tests use synthetic Steam library and app-manifest data. Do not commit data copied from a user's
Steam installation.

## Releases and discovery

The repository must use the `focusrgb-plugin` GitHub topic for official discovery. Each stable
release publishes one installable zip, the identical root `focusrgb-plugin.json`, and
`SHA256SUMS` covering both assets. Packaging changes run the same path as a dry run in pull
requests; tags and releases are owner-only.

Assisted-by: OpenAI Codex
