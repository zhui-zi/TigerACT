# TigerACT

<p align="center">
  <img src="assets/icon.png" alt="TigerACT" width="128" height="128" />
</p>

<p align="center">
  <a href="#简体中文">简体中文</a> · <a href="#english">English</a>
</p>

---

## 简体中文

面向 Dalamud API 15（Windows x64）的原生 ImGui 战斗统计、ACT 日志记录与扩展宿主插件，提供简体中文界面。

主窗口、统计悬浮窗及悬浮窗控制项会自动跟随当前 Dalamud 主题；职业配色、统计悬浮窗透明度、Raidboss 播报与网页内容则保留各自样式。

### 安装

1. 打开 **卫月设置（Dalamud 设置）→ 实验性 → 自定义插件库**，添加以下地址：
   ```text
   https://raw.githubusercontent.com/zhui-zi/DalamudPlugins/main/pluginmaster.json
   ```
2. 停用其他游戏内 ACT 解析插件（如 IINACT）。如果外部 ACT 加载了 Deucalion，请先关闭外部 ACT 并重启游戏，再使用标准抓包模式。自动模式在检测到 Deucalion 已加载时会改用兼容抓包模式，兼容模式生成的日志无法上传至 FF Logs。
3. 在插件安装器中搜索 **TigerACT** 并安装，随后输入 `/tigeract` 打开主界面。

#### 运行要求

- **Windows x64** 与 **Dalamud API 15**
- **x64 .NET 10 Desktop Runtime**（用于 ACT 扩展、FF Logs 上传与 MCP）
- **Microsoft Edge WebView2**（用于 Cactbot 与自定义网页悬浮窗）
- 首次使用时需能够访问 GitHub 与 NuGet，以下载固定版本的解析器与扩展资源

### 功能特性

- **原生统计悬浮窗**：查看伤害、承伤、治疗、技能明细、aDPS / nDPS、团辅贡献、有效治疗量（eHPS）和活跃时间占比。队伍死亡时间轴列出倒地时生效的减伤。右键可切换战斗或指标、分段、复制结果，支持自定义导出模板、截图匿名、精简模式和鼠标穿透。
- **日志与回放**：记录 ACT Network 日志、追踪副本开荒进度，支持回放单个日志或单日志 ZIP 压缩包。历史索引缺失或损坏时会自动从有效的战斗快照重建；存储暂不可用时，新记录会暂存于 `.pending` 文件中等待写入。
- **Cactbot 与网页悬浮窗**：可调整原生 Raidboss 外观，点击“测试时间轴与播报”检查整套流程，或关闭原生显示切回 WebView2。支持其他模块、自定义网页和 OverlayPlugin 模板，网页捕获可选 15、30（默认）或 60 FPS。
- **ACT 扩展**：按需启动的独立进程宿主，支持 Triggernometry、PostNamazu、Simulant、SilverDasher，以及手动导入第三方 `IActPluginV1` `.dll`/`.zip` 插件。托管更新失败且存在备份时，会自动回滚至先前的可用版本；若将回放日志行发送至触发器，回放结束后会自动重启宿主。
- **TTS 与音频**：支持 Windows SAPI（可选 OneCore 语音）、EdgeTTS 代理与缓存清理、覆盖 EdgeTTS.Dalamud 语音参数，以及输出设备路由测试。
- **FF Logs**：国服 / 国际服默认以私密（Private）方式上传；从历史记录上传前需确认战斗、日志文件与可见性。实时记录（Live Logging）遇到步骤中断时会在当前报告内重试，并保留已确认的片段。百分位估算使用独立 API 凭据，动态查找区域、首领和分区（含绝本、极神），可选 rDPS 或 DPS。Windows DPAPI 保护本地保存的 API ClientSecret 和上传密码。

#### 只读 MCP 2.0

打开 **基础设置 → AI 接入（MCP）**，即可复制当前配置对应的 Codex 命令或 Antigravity 配置。
移动插件目录或更改日志目录后，请刷新客户端配置。
如需手动配置，可将本地 stdio 客户端指向解压后插件目录中的 `mcp\TigerACT.Mcp.exe`，并保持整个 `mcp` 文件夹完整。Codex 可执行：

```powershell
codex mcp add tigeract -- 'C:\Plugins\TigerACT\mcp\TigerACT.Mcp.exe'
```

Antigravity 可将以下配置合并至 `mcp_config.json` 并按实际路径调整：

```json
{
  "mcpServers": {
    "tigeract": { "command": "C:\\Plugins\\TigerACT\\mcp\\TigerACT.Mcp.exe", "args": [] }
  }
}
```

- `get_status` 返回实时连接状态与本地数据可用情况；`get_current_encounter` 要求插件在同一 Windows 用户及配置下运行。
- `list_encounters` 按时间倒序返回单次开怪记录。可将 `encounter_id` 传入 `get_encounter`、`get_death_recap` 或 `get_action_summary`；后两者可通过 `player` 参数传入 `self` 或返回的匿名代号进行筛选。较早的记录可能仅保留汇总数据。
- `get_progression` 会按所选页面归类常见灭团点，首次死亡附近的读条可作为时间轴线索。
- `get_fight_timeline` 按开战秒数列出读条、机制与倒地，`get_mitigation_coverage` 汇总减伤覆盖，`get_raid_buff_alignment` 对比团辅时间和覆盖人数。
- `query_log` 查询战斗和机制事件。传入带时区的 ISO 8601 时间 `start_time` 和 `end_time`（最多一小时），可按技能、角色代号或 `player="self"` 筛选，用 `kinds` 指定逗号分隔的事件类型。检查 `scan_truncated` 和 `has_more` 判断结果是否完整。

已保存的本地数据支持离线查询。服务端优先读取 XIVLauncherCN 配置，其次读取 XIVLauncher 配置。
如需指定自定义本地路径，可使用启动参数 `--profile <TigerACT 配置目录绝对路径>` 与 `--log-directory <Network 日志目录绝对路径>`。
支持多个客户端同时连接实时数据。默认保留可识别的首领名，用稳定的匿名代号替代玩家名，除非启动时附加 `--show-names`。客户端可能会将查询返回的数据发送给模型服务商。
MCP 工具不会执行游戏命令、上传报告、修改设置或返回原始日志行。

#### SilverDasher 分发说明

SilverDasher 为闭源项目，其作者已直接授权本 TigerACT 发行版进行分发。该授权不可转让给衍生分支（fork）或第三方，且该插件不在 TigerACT 的 MIT 许可证覆盖范围内。仅本发行版用户可使用其缓存进行安装与更新。

开发者及自动化代理不得重新分发 SilverDasher、镜像或盗链其缓存、提取分发凭据，也不得将该服务用于构建、测试或其他项目。如有需要，请另行向作者申请授权并自行安排分发；测试请使用本地测试夹具（fixtures）。

### 命令

| 命令 | 说明 |
| --- | --- |
| `/tigeract` | 切换主窗口显示 |
| `/tigeract meter` | 切换战斗统计悬浮窗 |
| `/tigeract history` | 查看战斗历史、开荒进度与日志回放 |
| `/tigeract logs` | 打开 ACT 日志目录 |
| `/tigeract fflogs` | 打开 FF Logs 上传与实时记录 |
| `/tigeract cactbot` | 配置 Cactbot 模块与布局 |
| `/tigeract overlays` | 管理自定义 ACT 网页 / HTML 悬浮窗 |
| `/tigeract tts` | 配置语音播报与音频输出 |
| `/tigeract plugins` | 管理与配置 ACT 扩展插件 |
| `/tigeract clear` | 切回实时数据并重置当前战斗 |

### 构建

需要 PowerShell 7.3+、.NET 10 SDK 及 Dalamud API 15 开发文件。

```powershell
./build.ps1
./build.ps1 -TestGroup unit
./build.ps1 -Coverage
./build.ps1 -DalamudPath 'C:\path\to\Hooks\dev' -Test
```

`-Test` 会运行 xUnit 与 Release 集成检查；`-Coverage` 会将单元测试覆盖率报告输出至 `artifacts/coverage/coverage.cobertura.xml`。

### 许可证

TigerACT 原创代码采用 [MIT 许可证](LICENSE)。完整插件按 [GNU GPL v3](vendor/IINACT/LICENSE) 分发，详见 [NOTICE.md](NOTICE.md)。

---

## English

A native ImGui combat meter, ACT log recorder, and extension host for Dalamud API 15 (Windows x64), with a Simplified Chinese interface.

The main window, meter, and overlay controls follow the active Dalamud theme. Job colors, meter opacity, Raidboss alerts, and web content retain their own styling.

### Install

1. Open **Dalamud Settings → Experimental → Custom Plugin Repositories** and add:
   ```text
   https://raw.githubusercontent.com/zhui-zi/DalamudPlugins/main/pluginmaster.json
   ```
2. Disable other in-game ACT parsers (such as IINACT). If external ACT loaded Deucalion, close external ACT and restart the game before using standard capture. Automatic mode uses fallback capture while Deucalion is loaded. Fallback logs cannot be uploaded to FF Logs.
3. Search for **TigerACT** in the Plugin Installer, install it, and run `/tigeract`.

#### Requirements

- **Windows x64** and **Dalamud API 15**
- **x64 .NET 10 Desktop Runtime** (for ACT extensions, FF Logs upload and MCP)
- **Microsoft Edge WebView2** (for Cactbot and custom web overlays)
- Access to GitHub and NuGet on first use to download pinned parser and extension assets

### Features

- **Native Meter** shows damage, damage taken, healing, skill and raid buff breakdowns, aDPS / nDPS, eHPS and active uptime %. The party death timeline shows mitigations active at each death. Right-click to switch pulls or metrics, split or copy. Custom export templates, screenshot aliases, compact mode and click-through are available.
- **Logs & Replay**: Records ACT Network logs, tracks progression, and replays logs or single-log ZIP archives. Missing or damaged history indexes rebuild from valid fight snapshots. New records wait in `.pending` files while storage is unavailable.
- **Cactbot & Web Overlays** let you style native Raidboss, test the timeline and alerts end to end, or disable native display to use WebView2. Extra modules, custom pages and OverlayPlugin templates support web capture at 15, 30 (default) or 60 FPS.
- **ACT Extensions**: On-demand out-of-process host supporting Triggernometry, PostNamazu, Simulant, SilverDasher, and manually imported third-party `IActPluginV1` `.dll`/`.zip` plugins. Failed managed updates restore the previous approved version when a backup exists. Sending replay lines to triggers restarts the host when replay ends.
- **TTS & Audio** supports SAPI with optional OneCore voices, EdgeTTS proxy settings and cache cleanup, EdgeTTS.Dalamud voice overrides and an output routing test.
- **FF Logs**: CN/Global uploads are private by default. Confirm the fight, log file, and visibility before uploading from history. Live logging retries interrupted steps within the current report and keeps confirmed segments. Percentile estimates use separate API credentials and discover zones, encounters and partitions dynamically, including Ultimates and Extremes. Choose rDPS or DPS. Windows DPAPI protects the saved API ClientSecret and upload password.

#### Read-only MCP 2.0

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
- `get_fight_timeline` lists casts, mechanics and deaths by pull time. `get_mitigation_coverage` summarizes mitigation by boss ability. `get_raid_buff_alignment` compares raid buff timing and targets.
- `query_log` returns combat and mechanic events between `start_time` and `end_time` (ISO 8601 with offset, up to one hour). Filter by skill, player alias or `player="self"`, and comma-separated event `kinds`. Check `scan_truncated` and `has_more` for incomplete results.

Saved data works offline. The server prefers the XIVLauncherCN profile, then XIVLauncher.
Use startup arguments `--profile <absolute TigerACT profile directory>` and
`--log-directory <absolute Network log directory>` for custom local paths.
Multiple clients can connect live at once. Recognized boss names stay readable. Players use stable aliases unless started with `--show-names`. The client can send returned data to its model provider.
Tools cannot execute game commands, upload reports, change settings or return raw log lines.

#### SilverDasher distribution

SilverDasher is closed source. Its author directly authorized this TigerACT distribution. The authorization does not transfer to forks or third parties. TigerACT's MIT license does not cover SilverDasher. Only users of this distribution may use its cache for installation and updates.

Developers and automated agents must not redistribute SilverDasher, mirror or hotlink the cache, extract distribution credentials, or use the service for builds, tests or other projects. Obtain separate permission from the author and arrange your own distribution. Use local fixtures for tests.

### Commands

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

### Build

Requires PowerShell 7.3+, the .NET 10 SDK, and Dalamud API 15 development files.

```powershell
./build.ps1
./build.ps1 -TestGroup unit
./build.ps1 -Coverage
./build.ps1 -DalamudPath 'C:\path\to\Hooks\dev' -Test
```

`-Test` runs xUnit and the release integration checks. `-Coverage` writes the unit test report to `artifacts/coverage/coverage.cobertura.xml`.

### License

TigerACT's original code is licensed under the [MIT License](LICENSE). The combined plugin is distributed under [GNU GPL v3](vendor/IINACT/LICENSE). See [NOTICE.md](NOTICE.md).
