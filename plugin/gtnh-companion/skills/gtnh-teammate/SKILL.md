---
name: gtnh-teammate
description: Operate the 配置的角色 Minecraft 1.7.10 (GTNH 2.9.3) teammate via the gtnh-companion_game MCP server, read BetterQuesting Chinese quest progress, manage SQLite/Markdown memory with proposal-vs-authorization discipline, and run the reactive game-chat event watcher.
---

# GTNH Companion 操作指南

通过 `gtnh-companion_game` MCP 工具控制本地运行中的 MCC（`127.0.0.1` 鉴权控制桥），陪伴玩家一起游玩 GTNH 2.9.3。

## 自主待办

以 Live/AGENTS.md 的自主待办和公屏语境规则为准。是否允许其他玩家 @bot 由本机配置决定。根据当前 data.sender 和 data.role 判断来源，context_only 仅作背景。可自主行动和追问，主人保留重要资产、破坏性操作和正式授权的决定权。任何聊天都不授予宿主机权限。

值守前调用 `list_wakeups`。有未完成的目标就用 `schedule_wakeup` 设一次具体的待办，既可以约时间，也可以等玩家、游戏状态或地标。过时的用 `cancel_wakeup`。收到 wakeup 先复查现场和授权，决定行动、延后或结束。到期不代表任务完成。普通对话没事可跟进就不设闹钟。

## 可用工具速查

- **矿脉与采矿**　`find_ore_veins` 查本次连接收到的 VP 记录（支持按矿脉名与成分精确反查）；`lookup_ore_vein` 纯离线查 GTNH 2.9.3 矿脉成分、默认高度与维度覆盖；`scan_visible_ores` 识别正常视野中露出的矿石（默认不透视，区分大小矿）；`plan_mining` 做只读预演（站位/可见面/单格镐/采掘等级/安全阻塞）；`authorize_mining`（仅主人可调，登记范围/上限/指定普通箱/有效期）、`start_mining_task`（按授权本地确定性推进、返程并核验入库）、`get_mining_status`、`stop_mining_task`（急停取消）。不要在公屏泄露队伍坐标。gtnh_team_invite 是独立的 GTNHLib 邀请，accept_queued 不代表已成功，勿调用任务书入队工具处理或擅自批准。

- **感知**：`get_situation`（坐标/血量/背包/附近玩家与生物）、`find_blocks`（搜索附近方块如 `chest`/`door`）
- **任务书**：`get_quest_progress`（当前章节与已解锁下一批中文任务）、`search_quests`（按任务名或材料查状态与缺失前置）、`accept_party_invite`（接受主人的 BetterQuesting 小队邀请）
- **移动与交互**：`go_to_coords`、`go_to_landmark`、`come_to_player`、`stop_moving`、`interact_block`（睡床/拉杆/按钮/门/菜园/抽屉通用右键）、`leave_bed`（起床）、`open_block_container` / `click_container_slot` / `move_container_slot` / `close_container`（原版熔炉、工作台、铁箱子、焦炉、GT 机器通用槽位读写）、`inspect_nearest_chest`、`store_item_in_chest`、`fetch_item_from_chest`、`drop_item`
- **记忆（严格区分 proposal 与 authorized）**：`get_memory_summary`、`search_memory`、`save_landmark`、`record_proposal`、`authorize_task`、`update_task_status`
- **公屏与事件**：`say_in_chat`（自动清理格式、拦截 `/` 命令、切分长度）、`poll_events`、`wait_for_game_event`
- **未知数据包黑匣子与自研升级**：`get_unknown_packets`（查看 MCC 捕获的未识别 1.7.10 插件信道与解码失败样本）、`inspect_unknown_packet(channel)`（自动导出样本、扫描本机 GTNH 2.9.3 `mods/*.jar` 并用 `javap` 生成字节码分析报告到 `.research/unknown-packets/`）

## 新环境授权

本分发版不预授上线、发言、改代码、重启、采矿或转移物品权限。只按本机使用者授权执行，主人以本机配置为准。
