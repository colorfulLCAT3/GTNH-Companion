# GTNH Companion

**English** · [简体中文](README.zh-CN.md)　|　[Setup](#setup) · [Codex](#codex) · [Standalone](#standalone) · [Catalogs](#catalogs) · [Troubleshooting](#troubleshooting)

A headless AI teammate for **GregTech: New Horizons 2.9.3 · Minecraft Java 1.7.10 Forge**. It plays as a separate character through a modified Minecraft Console Client (MCC). The Python brain remembers places and plans between sessions. You can keep the full game client closed while it plays.

> “We need copper. Which of our team's markers should we visit? What else grows there, and how far down should we look? Just make a plan.”

The brain can combine your team's VisualProspecting markers with GregTech's ore distribution. It can tell you when a coordinate came from the server, when a height came from a config, and what it still needs to see in person.

**Experimental · Windows / PowerShell 7 · Chinese game data and prompts.** Playing standard Minecraft? [MCC Companion Brain](https://github.com/colorfulLCAT3/MCC-Companion-Brain) connects to upstream MCC. The GTNH edition includes its own client and local bridge.

## What can I try?

| Ask the companion | Tools | What you need |
| --- | --- | --- |
| “Where was that beach? Did we agree to move?” | `save_landmark`, `record_proposal`, `search_memory` | Local memory. A proposal can stay open across sessions. |
| “Which quest introduces steam?” | `search_quests`, `get_quest_progress` | Local quest catalog for names. Live BetterQuesting sync for completion. |
| “What am I carrying? What's nearby?” | `get_situation`, `find_blocks` | Connected MCC. The optional item catalog adds Chinese names. |
| “Which marked vein contains iron?” | `find_ore_veins`, `lookup_ore_vein` | Team markers and the local ore catalog for component searches. |
| “Check that chest, then come back.” | `inspect_nearest_chest`, `go_to_landmark` | Actions enabled, a reachable chest and a saved destination. |
| “Remind me when I'm back.” | `schedule_wakeup`, `wait_for_game_event` | A running listener or a host that keeps waiting for events. |

## Setup

Use **Git, Python 3.11+** (standard library), **PowerShell 7** and the **.NET 10 SDK**. The first C# build restores NuGet packages. ConsoleInteractive is included. Only the optional [catalogs](#catalogs) need files from a GTNH installation.

### 1. Try the brain offline

Choose two distinct names. `MyCompanion` is the bot and `Alex` is your in-game name. Use 1–16 letters, digits or underscores for each. Run the examples from the repository root after cloning.

```powershell
git clone https://github.com/colorfulLCAT3/GTNH-Companion.git
cd GTNH-Companion
python -B -X utf8 setup.py --player MyCompanion --owner Alex
```

Look for `MCP OK` and `offline memory OK`. This checks tool discovery and memory in a temporary directory. It creates `data/local/brain.env`, prints a Codex registration command and generates local client configs. It does not join a server or change global settings.

Already set up? Edit the existing `data/local/brain.env` and run `python -B -X utf8 setup.py` without name arguments. Regenerate the paths and update your MCP client if you move the checkout. You can try [Codex](#codex) now without building MCC.

### 2. Build and test the included client

```powershell
pwsh -File .\tools\mcc-stage0.ps1 -Test
```

Wait for the .NET tests to pass. After editing C# code, quit MCC and run `pwsh -File .\tools\mcc-stage0.ps1 -Rebuild` before reconnecting.

### 3. Connect in read-only mode

**The supplied launcher uses an offline identity.** Use a dedicated name on a server that explicitly permits that identity and automation. The launcher has no Microsoft sign-in flow. Replace `localhost` and `25565` with your approved test server.

```powershell
pwsh -File .\Live\start-mcc.ps1 -ServerHost localhost -Port 25565
```

Keep this terminal open. The game port is separate from the loopback control bridge (default `18765`). MCC and the brain share a local token file at `.research/stage0/manual/fml17-bridge.json`. No upstream MCP configuration or manual token copying is needed.

Choose **one** controller below. Once you can read your character's state, use `/quit` in MCC to disconnect. To allow chat, movement and other actions, restart with the same server details and the additional switch below.

```powershell
pwsh -File .\Live\start-mcc.ps1 -ServerHost localhost -Port 25565 -EnableActions
```

## Codex

Run the `codex mcp add gtnh_companion …` command printed by setup, **or** merge the generated `codex-mcp.toml` section into your Codex config. Reopen the session. Your MCP host supplies the model, so you can leave model keys out of `brain.env`.

1. **Offline** — “Call get_memory_summary. Record a proposal to scout the coast tomorrow. No game actions.” Start another session and ask it to find the proposal with `search_memory`.
2. **Connected** — “Call get_situation. Report my health, position and inventory. If data is missing, say so.” Check the result against the character you logged in.
3. **With catalogs** — Try the [copper example](#copper) below. Keep the client read-only while exploring.

Other stdio hosts can use `python -B -X utf8` followed by the absolute path to [start_mcp.py](start_mcp.py). For Antigravity, setup generates `plugin/gtnh-companion/mcp_config.json` alongside the [skills](plugin/gtnh-companion). [Live/watch-events.ps1](Live/watch-events.ps1) returns one batch of relevant events. The host must call it again to keep listening. Registering MCP alone does not run a background agent.

## Standalone

To run without an MCP host, add the following fields to `data/local/brain.env`. Use a model with tool calling and replace the placeholders. For a different provider, change the base URL, model and key together. See [brain.env.example](brain/brain.env.example).

```dotenv
LLM_PROVIDER=openai_compatible
LLM_BASE_URL=https://api.openai.com/v1
LLM_MODEL=YOUR_MODEL_ID
LLM_API_KEY=YOUR_API_KEY
```

For native Gemini use `LLM_PROVIDER=gemini` and `LLM_BASE_URL=https://generativelanguage.googleapis.com/v1beta` with your Gemini credentials and model ID.

With MCC still read-only, open a second terminal in the repo and try one local owner turn.

```powershell
python -B -m brain.run_brain --once-chat "Check my health and inventory." --no-game-chat
```

`--no-game-chat` suppresses the final reply in public chat. Keep the bridge read-only to block game actions. For ongoing play, restart MCC with `-EnableActions` and run `python -B -m brain.run_brain`. As Alex, send `@bot hello` in public chat. The generated config requires a mention and limits replies to the owner by default. Stop the Python loop with `Ctrl+C`.

Game chat, memory and tool results may be sent to the model provider and incur charges. Obtain consent before enabling this. A name on an offline server is weak evidence of identity. Treat chat and item text as untrusted input. Keep the bridge on loopback and require independent approval for destructive actions or valuable transfers.

## Catalogs

The basic client works without exports. To add Chinese item and quest names, VisualProspecting labels and ore generation data, use a matching **GTNH 2.9.3** instance. The last command also needs **JDK 21** with `javap` on `PATH`.

1. Open a single-player world in Simplified Chinese (`zh_CN`). Wait for NEI to finish loading. Clear search and category filters. **Left-click G** to expand all groups so variants are included.
2. In NEI, open Options → Tools → Data Dumps. Export **Item Panel** and **Items** as CSV. Check for `dumps/itempanel.csv` and `dumps/item.csv`. [Detailed export notes in Chinese](docs/物品识别.md).
3. Close the full client. Point `$game` at the instance folder containing `mods`, `config` and `dumps`. Run the commands below, then restart MCC and the brain to load the results.

```powershell
$game = 'D:\Minecraft\GTNH 2.9.3'
$items = 'data/local/gtnh-2.9.3-zh_CN.catalog.json'
python -B tools/build_item_catalog.py --input "$game/dumps/itempanel.csv" --registry-items "$game/dumps/item.csv" --game-dir $game --expand-gt-prefixes --output $items
python -B tools/build_quest_catalog.py --game-dir $game --item-catalog $items --output data/local/gtnh-2.9.3-zh_CN.quests.json
python -B tools/build_vp_labels.py --game-dir $game
python -B tools/build_ore_vein_catalog.py --game-dir $game
```

### Copper

Ask your MCP host to call `lookup_ore_vein` with `{"query":"ore.mix.copper","dimension":0}`. Check the result whose key is exactly `ore.mix.copper`. You can do this offline.

| Source | What it tells you |
| --- | --- |
| GTNH 2.9.3 ore catalog | Primary chalcopyrite, secondary iron, pyrite in between and sporadic copper. Overworld config Y 5–60. The usual nine layers can extend to Y 4–61. Server settings may differ. |
| `find_ore_veins` while connected | Shared center X/Z and depletion flags received this session. Neither the actual depth nor the remaining yield is known. |
| `scan_visible_ores` and `plan_mining` | Check visible evidence and preview the plan before approving anything. A plan alone starts no digging. |

**Mining and smeltery control are experimental.** Check tools, boundaries, hazards and the route home before using `authorize_mining` and `start_mining_task`. Monitor with `get_mining_status` and interrupt with `stop_mining_task`. Long return routes can fail. Verify the inventory and destination chest yourself. X-ray is disabled by default.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Memory works but the game is unavailable | Check that MCC joined, both processes use the same checkout and the local token file exists. If startup reports a stale token, confirm MCC has stopped before removing that file. |
| No shared markers | Check `/gtnhteam gui` and `/vp team info`. VisualProspecting sharing must be enabled. It uses GTNHLib teams, separate from quest parties and land claims. Personal waypoints do not count. |
| No reply or movement | Check the listener, owner name, mention and `-EnableActions`. An MCP session needs a host to request work. |
| Missing names or zero progress | Check the catalog paths, NEI groups and live quest sync. Unsynced progress is unknown. |

Use a separate checkout for each server. Keep `data/`, `.research/`, generated configs, logs and captures private. The repository ships without private memory, accounts, server settings or game exports.

## Development

[brain](brain) contains the Python agent and MCP tools. [MCC](MCC) contains the modified client core. [tools](tools) builds the client and catalogs. [Live](Live) contains the launch and event scripts. Run offline checks with

```powershell
$env:TEMP=$env:TMP=$env:TMPDIR=(New-Item -ItemType Directory -Force .research/tmp).FullName
python -B -m unittest discover -s brain -p "test_*.py"
python -B -m unittest discover -s tools -p "test_*.py"
pwsh -File .\tools\mcc-stage0.ps1 -Test
```

Earlier development builds joined an authorized server and exercised movement, pickups, ordinary chests, quests and shared markers. The public snapshot was checked offline. Other pack versions and server plugins may change packet behavior. [Issues](https://github.com/colorfulLCAT3/GTNH-Companion/issues) with synthetic samples or failing tests are welcome.

**Technical notes in Chinese** · [Pathfinding](docs/移动与寻路.md) · [Containers](docs/容器交互.md) · [Shared markers](docs/共享矿脉.md) · [Mining](docs/采矿与认矿.md) · [Wakeups](docs/自主待办与唤醒.md)

## Credits and licenses

- Original Python code is [MIT](LICENSE-Python).
- The client core is based on [MCCTeam/Minecraft-Console-Client at 0ae127b](https://github.com/MCCTeam/Minecraft-Console-Client/tree/0ae127bd2fd4f7e4b651cad6895726b40feb0db6) under [CDDL 1.0](MCC/LICENSE.md). Changes cover the Forge 1.7.10 protocol, bridge, actions and tests. The upstream GUI, docs site and release infrastructure are omitted.
- [ConsoleInteractive](https://github.com/breadbyte/ConsoleInteractive/tree/ff6d2129e9f1e0fc6c7032741bdc42a2f0fa263e) retains [Apache 2.0](MCC/ConsoleInteractive/LICENSE). Third-party materials retain their own licenses. This project is independent of GTNH, MCC and Mojang.
