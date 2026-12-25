# TigerACT

<p align="center">
  <img src="assets/icon.png" alt="TigerACT" width="128" height="128" />
</p>

A native ImGui combat meter, ACT log recorder, and extension host for Dalamud API 15 (Windows x64), with a Simplified Chinese interface.

## Install

1. Open **Dalamud Settings → Experimental → Custom Plugin Repositories** and add:
   ```text
   https://raw.githubusercontent.com/zhui-zi/DalamudPlugins/main/pluginmaster.json
   ```
2. Disable other in-game ACT parsers (such as IINACT).
3. Search for **TigerACT** in the Plugin Installer, install it, and run `/tigeract`.

### Requirements

- **Windows x64** and **Dalamud API 15**
- **x64 .NET 10 Desktop Runtime** (for ACT extensions and FF Logs upload)
- **Microsoft Edge WebView2** (for Cactbot and custom web overlays)
- Access to GitHub and NuGet on first use to download pinned parser and extension assets

## Features

- **Native Meter**: ImGui overlay with damage, damage taken, healing, skill breakdowns, privacy blur, compact mode, and click-through lock.
- **Logs & Replay**: Records standard ACT Network logs, tracks fight history and progression, and replays logs or single-log ZIP archives.
- **Cactbot & Web Overlays**: Built-in Cactbot (Raidboss timeline/alerts and extra modules) plus custom WebView2 HTML overlays and built-in OverlayPlugin templates.
- **ACT Extensions**: On-demand out-of-process host supporting Triggernometry, PostNamazu, Simulant, SilverDasher, and manually imported third-party `IActPluginV1` `.dll`/`.zip` plugins.
- **TTS & Audio**: Windows speech synthesis and configurable audio output routing.
- **FF Logs**: Built-in CN/Global uploader supporting manual fight selection and live logging (reports default to private).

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
./build.ps1 -DalamudPath 'C:\path\to\Hooks\dev' -Test
```

## License

Licensed under [GNU AGPL-3.0](LICENSE). Third-party components retain their respective licenses.
