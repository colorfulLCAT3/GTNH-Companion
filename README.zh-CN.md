# GTNH Companion

[English](README.md) · **简体中文**　|　[部署](#部署) · [接入 Codex](#接入-codex) · [独立运行](#独立运行) · [建立索引](#建立索引) · [常见问题](#常见问题)

一个想陪你从石器时代玩到星门的 AI 队友。适用于 **格雷科技：新视野 2.9.3 · Minecraft Java 版 1.7.10 Forge**。它用修改过的 Minecraft Console Client（MCC）登录自己的角色，靠 Python 大脑记住去过的地方和一起商量过的事。日常运行可以关掉完整游戏客户端。

> “咱们缺铜。队里标过的矿脉，去哪一处合适？能顺便挖点什么，大概要挖到哪层？先商量一下，别动镐。”

它可以把队伍共享的 VisualProspecting 标记和格雷矿脉生成规则放在一起看。你可以追问它，哪些坐标是服务器发来的，哪些高度是查配置得到的，还有哪些事得到了现场才知道。

**实验阶段 · Windows / PowerShell 7 · 中文游戏资料和提示词**。玩普通 Minecraft 的朋友请看 [MCC Companion Brain](https://github.com/colorfulLCAT3/MCC-Companion-Brain)，搭配上游 MCC 使用。GTNH 版自带客户端和本机控制桥。

## 可以让它做什么？

| 你想问的事 | 用到的工具 | 需要什么 |
| --- | --- | --- |
| “昨天那片海滩在哪？咱们定下来要搬家了吗？” | `save_landmark`、`record_proposal`、`search_memory` | 本地记忆。地标和提议分开存，下次上线还能接着商量。 |
| “蒸汽时代从哪个任务开始？我们做完了吗？” | `search_quests`、`get_quest_progress` | 查名字用本地任务索引，查完成情况要等 BetterQuesting 同步。 |
| “包里有什么？附近有什么方块？” | `get_situation`、`find_blocks` | MCC 已进服。加上物品索引能显示中文名。 |
| “队里标过哪些含铁的矿脉？” | `find_ore_veins`、`lookup_ore_vein` | 有共享标记，按矿脉成分反查还需要本地矿脉索引。 |
| “看看那个箱子，再回基地。” | `inspect_nearest_chest`、`go_to_landmark` | 开放操作权限，箱子够得着，基地存过地标。 |
| “等我回来再提醒我。” | `schedule_wakeup`、`wait_for_game_event` | 监听进程在运行，或者宿主持续等待事件。 |

## 部署

准备 **Git、Python 3.11+**（只用标准库）、**PowerShell 7** 和 **.NET 10 SDK**。首次编译 C# 需要还原 NuGet 包。仓库里已经有 ConsoleInteractive 源码。只有[建立索引](#建立索引)时需要读取 GTNH 整合包文件。

### 1. 先在离线环境试试大脑

把 `MyCompanion` 换成机器人的游戏名，`Alex` 换成你自己的。两个名字要不同，各用 1 到 16 位英文字母、数字或下划线。下载后，下面的命令都从仓库根目录运行。

```powershell
git clone https://github.com/colorfulLCAT3/GTNH-Companion.git
cd GTNH-Companion
python -B -X utf8 setup.py --player MyCompanion --owner Alex
```

看到 `MCP OK` 和 `offline memory OK`，说明能列出工具，也能在临时目录读记忆。脚本会创建 `data/local/brain.env`，打印 Codex 注册命令并生成本机配置。它不会进服或修改全局设置。

已经配置过就直接编辑 `data/local/brain.env`，再运行不带名字的 `python -B -X utf8 setup.py`。移动仓库后，记得重新生成路径并更新 MCP 客户端配置。现在就可以跳到[接入 Codex](#接入-codex)试试记忆，暂时不用编译 MCC。

### 2. 编译并测试仓库自带的客户端

```powershell
pwsh -File .\tools\mcc-stage0.ps1 -Test
```

等 .NET 测试通过。以后改动 C# 源码，先退出 MCC，再运行 `pwsh -File .\tools\mcc-stage0.ps1 -Rebuild` 重新构建。

### 3. 第一次进服先只读

**附带的启动脚本使用离线身份**，没有微软登录流程。请在明确允许这个身份和自动化的服务器上使用专门的角色名。将 `localhost` 和 `25565` 换成获准测试的服务器地址和端口。

```powershell
pwsh -File .\Live\start-mcc.ps1 -ServerHost localhost -Port 25565
```

保留这个终端。游戏端口和本机控制桥端口（默认 `18765`）各有用途。MCC 和大脑通过 `.research/stage0/manual/fml17-bridge.json` 共享本机令牌。无需配置上游 MCC 的 MCP 服务，也不用手动复制令牌。

接下来从两种控制方式里**选一种**。先确认能读到角色状态。需要让它发言、移动或操作物品时，在 MCC 终端输入 `/quit` 退出，再用同一个服务器地址加上 `-EnableActions` 重新启动。

```powershell
pwsh -File .\Live\start-mcc.ps1 -ServerHost localhost -Port 25565 -EnableActions
```

## 接入 Codex

运行 setup 打印出来的 `codex mcp add gtnh_companion …` 命令，或者把 `codex-mcp.toml` 里的配置段合并到已有的 Codex 配置中，二选一。重新打开会话。模型由 MCP 宿主提供，`brain.env` 里无需另填模型密钥。

1. **离线试记忆**　“调用 get_memory_summary 看看之前记了什么。记一条提议，明天去海边看看。先别做任何游戏操作。”换个会话，让它用 `search_memory` 找回提议。
2. **进服看角色**　“调用 get_situation，告诉我血量、位置和背包，没读到的就说没读到。”核对一下是不是刚刚登录的角色。
3. **建好索引后查矿**　试试下面的[铜矿例子](#拿铜矿试试)。这几步都可以保持只读。

其他支持 stdio 的宿主可用 `python -B -X utf8` 加 [start_mcp.py](start_mcp.py) 的绝对路径启动。用 Antigravity 时，setup 会在[插件目录](plugin/gtnh-companion)下生成 `mcp_config.json`，目录里也有配套技能。[Live/watch-events.ps1](Live/watch-events.ps1) 每次等到一批相关事件就返回，想继续监听需要宿主再次调用。只注册 MCP 不会让模型在后台值班。

## 独立运行

想让它脱离 Codex 运行，就在 `data/local/brain.env` 里补上以下字段。选一个支持工具调用的模型，替换模型名和密钥。换供应商时把地址、模型和密钥一起改，避免把密钥发错地方。完整选项见[配置示例](brain/brain.env.example)。

```dotenv
LLM_PROVIDER=openai_compatible
LLM_BASE_URL=https://api.openai.com/v1
LLM_MODEL=YOUR_MODEL_ID
LLM_API_KEY=YOUR_API_KEY
```

使用 Gemini 原生接口时，填 `LLM_PROVIDER=gemini` 和 `LLM_BASE_URL=https://generativelanguage.googleapis.com/v1beta`，再填对应的 Gemini 密钥和模型名。

先让 MCC 保持只读，在仓库根目录另开一个终端，以主人的身份试一轮本地对话。

```powershell
python -B -m brain.run_brain --once-chat "Check my health and inventory." --no-game-chat
```

`--no-game-chat` 只会拦住最后那条公屏回复。要禁止游戏操作，靠的是 MCC 的只读模式。想让它常驻时，给 MCC 加上 `-EnableActions` 重启，再运行 `python -B -m brain.run_brain`。用 Alex 的角色在公屏发 `@bot 你好`。初始配置只回应主人的点名。按 `Ctrl+C` 停止 Python 监听。

聊天、记忆和工具结果可能发给模型供应商，也可能产生费用。请先征得参与者同意。离线服的名字无法可靠证明身份。公屏和物品文字都要当作不可信输入。控制桥只留在本机，拆建筑、转移贵重物品等操作另行核实授权。

## 建立索引

不导出资料也能启动基础客户端。要补上中文物品名、任务、VisualProspecting 标签和矿脉生成数据，请使用版本匹配的 **GTNH 2.9.3** 实例。最后一条命令还需要 **JDK 21**，确保终端能找到 `javap`。

1. 切到简体中文（`zh_CN`），进单机世界，等 NEI 加载完。清空搜索和分类筛选，**左键点 G 展开全部折叠组**，否则同组物品可能只导出第一个。
2. 在 NEI 打开「选项 → 工具 → 数据存储」，把「物品面板」和「物品」都存为 CSV。确认有 `dumps/itempanel.csv` 和 `dumps/item.csv`。详见[物品识别](docs/物品识别.md)。
3. 关掉完整客户端。把 `$game` 改成包含 `mods`、`config` 和 `dumps` 的实例目录。执行下面的命令，再重启 MCC 和大脑加载索引。

```powershell
$game = 'D:\Minecraft\GTNH 2.9.3'
$items = 'data/local/gtnh-2.9.3-zh_CN.catalog.json'
python -B tools/build_item_catalog.py --input "$game/dumps/itempanel.csv" --registry-items "$game/dumps/item.csv" --game-dir $game --expand-gt-prefixes --output $items
python -B tools/build_quest_catalog.py --game-dir $game --item-catalog $items --output data/local/gtnh-2.9.3-zh_CN.quests.json
python -B tools/build_vp_labels.py --game-dir $game
python -B tools/build_ore_vein_catalog.py --game-dir $game
```

### 拿铜矿试试

让 MCP 宿主用 `{"query":"ore.mix.copper","dimension":0}` 调用 `lookup_ore_vein`，从结果里挑出键名恰好是 `ore.mix.copper` 的那一条。这一步离线就能做。

| 信息来源 | 能知道什么 |
| --- | --- |
| GTNH 2.9.3 矿脉索引 | 铜脉的主矿是黄铜矿，次矿是铁，夹层是黄铁矿，铜只零星出现。主世界配置高度是 Y 5–60，常规九层矿体可能延伸到 Y 4–61。服务器可以改配置。 |
| 进服后调用 `find_ore_veins` | 本次连接收到的队伍矿脉中心 X/Z 和枯竭标记。实际深度和剩余矿量依然未知。 |
| `scan_visible_ores` 和 `plan_mining` | 看现场能观察到的矿石，预览开采计划。只做计划不会开挖。 |

**自动采矿和匠魂冶炼炉操作还在实验。** 先核对工具、范围、危险源和回程路线，再考虑 `authorize_mining` 和 `start_mining_task`。用 `get_mining_status` 查看进度，`stop_mining_task` 中断任务。长距离返程可能中途卡住，记得检查背包和目标箱子，确认矿真的运回来了。透视默认关闭。

## 常见问题

| 现象 | 先查哪里 |
| --- | --- |
| 记忆能用，读不到游戏 | MCC 是否已进服？两个进程是否用同一份仓库？本机令牌文件在不在？如果启动时提示已有令牌，先确认没有 MCC 在运行，再清理残留文件。 |
| 看不到队友标的矿 | 看 `/gtnhteam gui` 和 `/vp team info`。VP 要开启共享，用的是 GTNHLib 队伍。任务书组队、领地组队、个人路标都不能替代这份数据。 |
| 叫它没反应，或者不动 | 检查监听进程、主人名字、唤醒词和 `-EnableActions`。MCP 模式需要宿主主动调用工具。 |
| 名字缺失，任务进度为零 | 检查索引路径、NEI 折叠组和任务同步状态。没同步时只能说进度未知。 |

每台服务器建议用独立的工作目录。请保管好 `data/`、`.research/`、生成的配置、日志和抓包。仓库没有打包私人记忆、账号、服务器配置或游戏导出数据。

## 开发和验证

[brain](brain) 放 Python 大脑和 MCP 工具，[MCC](MCC) 是修改过的客户端核心，[tools](tools) 负责编译和生成索引，[Live](Live) 放启动与事件脚本。改完可以在本机跑一遍离线测试。

```powershell
$env:TEMP=$env:TMP=$env:TMPDIR=(New-Item -ItemType Directory -Force .research/tmp).FullName
python -B -m unittest discover -s brain -p "test_*.py"
python -B -m unittest discover -s tools -p "test_*.py"
pwsh -File .\tools\mcc-stage0.ps1 -Test
```

此前的开发版曾在获准测试的服务器上验证进服、移动、拾取、普通箱子、任务书和共享矿脉。公开快照做了离线检查，其他整合包版本或服务端插件可能改变封包。欢迎带着脱敏的合成样本或失败测试来[提问题](https://github.com/colorfulLCAT3/GTNH-Companion/issues)。

**实现笔记** · [移动与寻路](docs/移动与寻路.md) · [容器交互](docs/容器交互.md) · [共享矿脉](docs/共享矿脉.md) · [采矿与认矿](docs/采矿与认矿.md) · [自主待办与唤醒](docs/自主待办与唤醒.md)

## 来源与许可

- 本项目原创 Python 代码采用 [MIT](LICENSE-Python)。
- 客户端核心基于 [MCCTeam/Minecraft-Console-Client 的 0ae127b 版本](https://github.com/MCCTeam/Minecraft-Console-Client/tree/0ae127bd2fd4f7e4b651cad6895726b40feb0db6)，保留 [CDDL 1.0](MCC/LICENSE.md)。改动集中在 Forge 1.7.10 协议、控制桥、动作与测试。这里未包含上游 GUI、文档站和发布流程。
- [ConsoleInteractive](https://github.com/breadbyte/ConsoleInteractive/tree/ff6d2129e9f1e0fc6c7032741bdc42a2f0fa263e) 保留 [Apache 2.0](MCC/ConsoleInteractive/LICENSE)。第三方资料保留各自许可。本项目与 GTNH、MCC 和 Mojang 官方无隶属关系。
