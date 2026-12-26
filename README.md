# GTNH Companion

A headless AI teammate for GregTech: New Horizons 2.9.3 on Minecraft 1.7.10. This repository includes a modified Minecraft Console Client, a local Python agent, and a stdio MCP server. Experimental. Only use automation where permitted.

希望有个从石器时代一起玩到星门的队友。它能记得昨天看过的箱子、通过队伍标记查矿、在你点名时听懂前几句话，也能把「明天去海边」留作下次再讨论的事。

**普通 Minecraft 玩家**可以直接看 [MCC Companion Brain](https://github.com/colorfulLCAT3/MCC-Companion-Brain)。这里使用专为 1.7.10 Forge 扩展的 MCC 和本地桥，两个项目的连接方式不同。

## 仓库里有什么

| 目录 | 负责的部分 |
| --- | --- |
| [brain](brain) | Python 标准库实现的模型适配、记忆、条件唤醒、工具、MCP 服务和采矿任务 |
| [MCC](MCC) | 修改版 MCC 核心源码与测试，含 FML、注册映射、世界、实体、背包、移动、容器和本机控制桥 |
| [tools](tools) | 构建、测试和从本地整合包生成中文索引的脚本 |
| [Live](Live) · [plugin](plugin) | Windows 启动、事件等待、Antigravity 技能与配置生成 |

### 先跑离线测试

Windows + PowerShell 7，Python 3.11+（开发用 3.14），.NET 10 SDK。首次构建需还原 NuGet 包。仓库已含 ConsoleInteractive 源码，无需从子模块下载。以下命令在仓库根目录运行。

```powershell
$env:TEMP=$env:TMP=$env:TMPDIR=(New-Item -ItemType Directory -Force .research/tmp).FullName
python -B -m unittest discover -s brain -p 'test_*.py'
python -B -m unittest discover -s tools -p 'test_*.py'
pwsh -File .\tools\mcc-stage0.ps1 -Test
python -B -X utf8 setup.py --player MyCompanion --owner MyPlayer
```

把最后两个名字换成你的测试角色和游戏名。setup.py 在本机生成 data/local/brain.env，输出 Codex 注册命令及配置片段、生成 Antigravity 插件配置，并在临时目录验证 MCP 工具发现与记忆读取。它不会进服或改全局设置。已有配置时重新生成路径只需 `python -B setup.py`。

### 连接游戏

启动脚本使用独立的离线角色，仅适用于你有权限使用相应身份、允许离线登录及自动化的测试环境。它不提供正版账号登录向导。默认连接本机控制桥的只有本地进程。自行替换以下示例地址和端口。

```powershell
pwsh -File .\Live\start-mcc.ps1 -ServerHost localhost -Port 25565
```

第一次默认只读。检查区块、背包、血量和事件，再决定是否允许行为。用 /quit 正常退出。获准操作时给启动命令追加 `-EnableActions`。更改 C# 后先退出 MCC，执行 `pwsh -File .\tools\mcc-stage0.ps1 -Rebuild` 再启动。

- **Codex 和其他 MCP 客户端**使用 setup.py 生成的 codex-mcp.toml 或输出的注册命令，二选一。标准输入输出入口为 start_mcp.py。先试 search_memory 和 get_situation。MCP 模式无需额外填写 LLM 密钥。Antigravity 使用生成后的 plugin/gtnh-companion 目录，Live/watch-events.ps1 每次等待一个值得关注的事件批次，需要宿主再次调用。
- **独立模型**可参考 [brain/brain.env.example](brain/brain.env.example) 设置模型和密钥，在 MCC 已在线时运行 `python -B -m brain.run_brain`。不要让多个模型同时控制同一角色。独立模型会接收游戏上下文，使用前确认服务器和参与者允许。
- **数据隔离**。本仓库不带登录信息、服务器配置、玩家记录、真实记忆、令牌、整合包或静态导出。使用新的服务器时另建工作目录，避免共享旧的任务、记忆和授权。不要提交 data/、.research/、日志、抓包、运行配置或插件生成文件。

### 中文物品、配方线索与矿脉

基本协议和 MCP 工具可在没有目录时启动。下列索引需要本机 GTNH 实例，矿脉生成器还需 JDK 21 的 javap。先按[物品识别](docs/物品识别.md)从 NEI 导出 itempanel.csv。完整客户端只在制作资料时需要使用。

```powershell
$game = 'D:\Minecraft\GTNH 2.9.3'
$items = 'data/local/gtnh-2.9.3-zh_CN.catalog.json'
python -B tools/build_item_catalog.py --input "$game/dumps/itempanel.csv" --output $items --game-dir $game --expand-gt-prefixes
python -B tools/build_quest_catalog.py --game-dir $game --item-catalog $items --output data/local/gtnh-2.9.3-zh_CN.quests.json
python -B tools/build_vp_labels.py --game-dir $game
python -B tools/build_ore_vein_catalog.py --game-dir $game
```

### 工程现状与风险

- 以 GTNH 2.9.3 为开发基线。曾在允许测试的环境验证进服、地形、移动、拾取、普通箱子、任务书和队伍历史矿脉同步。其他整合包版本或服务器插件可能改变封包。公开版本仅做离线检查。
- 自动采矿与冶炼炉控制仍在实验。长距离分段返程可能中断，计划不等于实际到达或入库。先看 [采矿与认矿](docs/采矿与认矿.md)、[共享矿脉](docs/共享矿脉.md) 和 [自主待办](docs/自主待办与唤醒.md)。不要把配置高度和已探明矿点混为一谈。
- 只信任本机操作端。公屏、物品文字、历史记录和模型输出都可能误导行为。离线服的名字无法证明身份。不要向公网暴露桥或将聊天转成系统命令。对真实资产和建筑操作要独立核实授权、目标、范围与止损条件。透视默认关闭，遵守服务器规则。
- 欢迎提交能离线复现问题的合成样本和测试，尤其是寻路、容器回包、采收核对。请先删除服务器、玩家、坐标、聊天与密钥信息。

## 来源与许可

- 本项目原创 Python 代码采用 [MIT](LICENSE-Python)。
- [MCC 核心源码](MCC)基于 [MCCTeam/Minecraft-Console-Client 0ae127b](https://github.com/MCCTeam/Minecraft-Console-Client/tree/0ae127bd2fd4f7e4b651cad6895726b40feb0db6)，保留 [CDDL 1.0](MCC/LICENSE.md)。本地修改聚焦 Forge 1.7.10 协议、控制桥、客户端动作与测试。此处为核心构建快照，未包含上游 GUI、完整文档站和发布流程。
- [ConsoleInteractive](https://github.com/breadbyte/ConsoleInteractive/tree/ff6d2129e9f1e0fc6c7032741bdc42a2f0fa263e) 保留 [Apache-2.0](MCC/ConsoleInteractive/LICENSE)。依赖和第三方资料保留各自许可。本项目不代表 GTNH、MCC 或 Mojang 官方。
