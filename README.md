# TigerACT

<p align="center">
  <img src="assets/icon.png" alt="TigerACT" width="128" height="128" />
</p>

A native ImGui combat meter, ACT log recorder, and extension host for Dalamud API 15 (Windows x64), with a Simplified Chinese interface.

The main window, meter, and overlay controls follow the active Dalamud theme. Job colors, meter opacity, Raidboss alerts, and web content retain their own styling.

## Install

1. Open **Dalamud Settings → Experimental → Custom Plugin Repositories** and add:
   ```text
   https://raw.githubusercontent.com/zhui-zi/DalamudPlugins/main/pluginmaster.json
   ```
2. Disable other in-game ACT parsers (such as IINACT). If external ACT loaded Deucalion, close external ACT and restart the game before using standard capture. Automatic mode uses fallback capture while Deucalion is loaded. Fallback logs cannot be uploaded to FF Logs.
3. Search for **TigerACT** in the Plugin Installer, install it, and run `/tigeract`.

### Requirements

- **Windows x64** and **Dalamud API 15**
- **x64 .NET 10 Desktop Runtime** (for ACT extensions, FF Logs upload and MCP)
- **Microsoft Edge WebView2** (for Cactbot and custom web overlays)
- Access to GitHub and NuGet on first use to download pinned parser and extension assets

## Features

- **Native Meter**: ImGui overlay with damage, damage taken, healing, skill breakdowns, random NPC aliases for screenshots, compact mode, and click-through lock.
- **Logs & Replay**: Records ACT Network logs, tracks progression, and replays logs or single-log ZIP archives. Missing or damaged history indexes rebuild from valid fight snapshots. New records wait in `.pending` files while storage is unavailable.
- **Cactbot & Web Overlays**: Built-in Cactbot (Raidboss timeline/alerts and extra modules) plus custom WebView2 overlays and OverlayPlugin templates. Web capture supports 15, 30 (default), or 60 FPS in Settings.
- **ACT Extensions**: On-demand out-of-process host supporting Triggernometry, PostNamazu, Simulant, SilverDasher, and manually imported third-party `IActPluginV1` `.dll`/`.zip` plugins. Failed managed updates restore the previous approved version when a backup exists. Sending replay lines to triggers restarts the host when replay ends.
- **TTS & Audio**: Windows speech synthesis and configurable audio output routing.
- **FF Logs**: CN/Global uploads are private by default. Confirm the fight, log file, and visibility before uploading from history. Live logging retries interrupted steps within the current report and keeps confirmed segments. Optional DPS percentile estimates in the meter and history use separate API credentials stored in the local plugin configuration.

### Read-only MCP

Open **Basic Settings → AI Integration (MCP)** to copy the Codex command or Antigravity configuration for this profile.
Refresh the client configuration after moving the plugin or changing the log directory.
For manual setup, point a local stdio client at `mcp\TigerACT.Mcp.exe` in the extracted plugin folder.
Keep the entire `mcp` folder together. For Codex, run:

```powershell
codex mcp add tigeract -- 'C:\Plugins\TigerACT\mcp\TigerACT.Mcp.exe'
```

For Antigravity, merge this entry into `mcp_config.json` and adjust the path:

```json
{
  "mcpServers": {
    "tigeract": { "command": "C:\\Plugins\\TigerACT\\mcp\\TigerACT.Mcp.exe", "args": [] }
  }
}
```

- `get_status` reports live connectivity and local data availability. `get_current_encounter` requires the plugin running under the same Windows user and profile.
- `list_encounters` returns individual pulls, newest first. Pass an `encounter_id` to `get_encounter`, `get_death_recap` or `get_action_summary`. Filter the last two by `player` using `self` or a returned alias. Older pulls may retain totals only.
- `get_progression` groups common wipe points on the selected page. A cast near the first death is a timing clue.
- `query_log` filters combat events by `start_time` and `end_time` (ISO 8601 with an offset, up to one hour), optional actor alias and skill name. Check `scan_truncated` and `has_more` before drawing conclusions.

Saved data works offline. The server prefers the XIVLauncherCN profile, then XIVLauncher.
Use startup arguments `--profile <absolute TigerACT profile directory>` and
`--log-directory <absolute Network log directory>` for custom local paths.
Names use stable aliases unless started with `--show-names`. The client can send returned data to its model provider.
Tools cannot execute game commands, upload reports, change settings or return raw log lines.

### SilverDasher distribution

SilverDasher is closed source. Its author directly authorized this TigerACT distribution. The authorization does not transfer to forks or third parties. The plugin is outside TigerACT's AGPL license. Only users of this distribution may use its cache for installation and updates.

Developers and automated agents must not redistribute SilverDasher, mirror or hotlink the cache, extract distribution credentials, or use the service for builds, tests or other projects. Obtain separate permission from the author and arrange your own distribution. Use local fixtures for tests.

## Commands

| Command | Action |
| --- | --- |
| `/tigeract` | Toggle the main window |
| `/tigeract meter` | Toggle the combat meter overlay |
| `/tigeract history` | View fight history, progression, and log replay |
| `/tigeract logs` | Open the ACT log folder |
| `/tigeract fflogs` | Open FF Logs upload and live logging |
| `/tigeract cactbot` | Configure Cactbot modules and layout |
| `/tigeract overlays` | Manage custom ACT web/HTML overlays |
| `/tigeract tts` | Configure speech and audio output |
| `/tigeract plugins` | Manage and configure ACT extensions |
| `/tigeract clear` | Return to live data and reset the current encounter |

## Build

Requires PowerShell 7.3+, the .NET 10 SDK, and Dalamud API 15 development files.

```powershell
./build.ps1
./build.ps1 -TestGroup unit
./build.ps1 -Coverage
./build.ps1 -DalamudPath 'C:\path\to\Hooks\dev' -Test
```

`-Test` runs xUnit and the release integration checks. `-Coverage` writes the unit test report to `artifacts/coverage/coverage.cobertura.xml`.

## License

Licensed under [GNU AGPL-3.0](LICENSE). Third-party components retain their respective licenses.
