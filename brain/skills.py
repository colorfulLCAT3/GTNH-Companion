"""Deterministic, safety-bounded game skills exposed as LLM tools."""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
import math
import time
from typing import Any

from brain.bridge_client import BridgeClient, BridgeError
from brain.container_ops import (
    click_and_wait_container,
    move_container_slot_verified,
    shift_put_player_slot_verified,
)
from brain.llm import ToolSpec
from brain.memory import MemoryStore
from brain import mining, veins, wakeups
from brain.ore_catalog import OreVeinCatalog
from brain.quests import QuestCatalog

# Autonomous turns can travel, inspect, ask, remember and schedule. Never upgrade a proposal,
# issue mining authorizations, start destructive mining, or transfer property on the strength
# of an untrusted chat message or a timer.
OWNER_TOOLS = frozenset({
    "authorize_task", "update_task_status", "drop_item", "fetch_item_from_chest",
    "store_item_in_chest", "click_container_slot", "move_container_slot",
    "accept_party_invite", "inspect_unknown_packet", "get_unknown_packets",
    "authorize_mining", "start_mining_task",
})


def split_chat_chunks(text: str, max_chars: int = 88, max_chunks: int = 3) -> list[str]:
    """Sanitize and split text into safe Minecraft 1.7.10 chat chunks (never starting with /)."""
    cleaned = " ".join(text.replace("\r", " ").replace("\n", " ").split()).strip()
    if not cleaned:
        return []
    # Strip markdown code fences or leading slash to prevent accidental server commands.
    cleaned = cleaned.replace("`", "")
    while cleaned.startswith("/"):
        cleaned = cleaned[1:].lstrip()
    if not cleaned:
        return []

    chunks: list[str] = []
    rest = cleaned
    while rest and len(chunks) < max_chunks:
        if len(rest) <= max_chars:
            chunks.append(rest)
            break
        cut = max_chars
        for sep in ("。", "！", "？", "；", "，", " "):
            idx = rest.rfind(sep, 20, max_chars)
            if idx > 0:
                cut = idx + (0 if sep == " " else 1)
                break
        part = rest[:cut].strip()
        while part.startswith("/"):
            part = part[1:].lstrip()
        if part:
            chunks.append(part)
        rest = rest[cut:].strip()
    return chunks


def _match_item_query(item: dict[str, Any], query: str) -> bool:
    q = query.strip().lower()
    if not q:
        return False
    for field in ("display_name", "label", "registry_name"):
        val = str(item.get(field) or "").lower()
        if q in val:
            return True
    return False


class SkillExecutor:
    """Executes deterministic compound skills over BridgeClient + MemoryStore."""

    def __init__(
        self,
        bridge: BridgeClient,
        memory: MemoryStore,
        quest_catalog: QuestCatalog | None = None,
        ore_catalog: OreVeinCatalog | None = None,
        mining_manager: mining.MiningTaskManager | None = None,
        owner_players: tuple[str, ...] = (),
        allow_xray_config: bool = False,
        sleep_fn=time.sleep,
    ):
        self.bridge = bridge
        self.memory = memory
        self.quest_catalog = quest_catalog
        self.ore_catalog = ore_catalog
        self.owner_players = owner_players
        self.allow_xray_config = allow_xray_config
        self.mining_manager = mining_manager
        self._sleep = sleep_fn

    def _get_ore_catalog(self) -> OreVeinCatalog | None:
        if self.ore_catalog is not None:
            return self.ore_catalog
        cat, _ = veins.vein_catalog()
        return cat

    def _get_mining_manager(self) -> mining.MiningTaskManager:
        if self.mining_manager is None:
            self.mining_manager = mining.MiningTaskManager(
                memory=self.memory,
                ore_catalog=self._get_ore_catalog(),
                owner_players=self.owner_players,
                allow_xray_config=self.allow_xray_config,
                sleep_fn=self._sleep,
            )
        return self.mining_manager

    def tool_specs(self) -> list[ToolSpec]:
        return [
            *wakeups.specs(),
            veins.SPEC,
            veins.LOOKUP_SPEC,
            *mining.mining_tool_specs(),
            ToolSpec(
                name="get_situation",
                description="读取自己当前坐标、血量、背包物品、当前打开的箱子和附近玩家/生物。",
                parameters={"type": "object", "properties": {}, "required": []},
            ),
            ToolSpec(
                name="find_blocks",
                description="在已加载区块中搜索附近方块（例如 chest、door、log、furnace、crafting_table）。",
                parameters={
                    "type": "object",
                    "properties": {
                        "query": {"type": "string", "description": "方块注册名关键词，如 chest 或 door"},
                        "radius": {"type": "integer", "description": "搜索半径（1-32，默认24）"},
                    },
                    "required": ["query"],
                },
            ),
            ToolSpec(
                name="go_to_coords",
                description="安全走到指定坐标（支持远距离多段寻路和自动开木门）。若途中掉血会立即停下。",
                parameters={
                    "type": "object",
                    "properties": {
                        "x": {"type": "integer"},
                        "y": {"type": "integer"},
                        "z": {"type": "integer"},
                        "wait_sec": {"type": "integer", "description": "最多等待秒数（默认15，0表示只发起行走不等待）"},
                    },
                    "required": ["x", "y", "z"],
                },
            ),
            ToolSpec(
                name="go_to_landmark",
                description="走到记忆里已保存的地标名称（如 Home、海边）。",
                parameters={
                    "type": "object",
                    "properties": {
                        "name": {"type": "string", "description": "地标名称"},
                        "wait_sec": {"type": "integer", "description": "最多等待秒数（默认15）"},
                    },
                    "required": ["name"],
                },
            ),
            ToolSpec(
                name="come_to_player",
                description="找到附近指定玩家并走到他身边。",
                parameters={
                    "type": "object",
                    "properties": {
                        "player_name": {"type": "string", "description": "玩家名"},
                        "wait_sec": {"type": "integer", "description": "最多等待秒数（默认15）"},
                    },
                    "required": ["player_name"],
                },
            ),
            ToolSpec(
                name="stop_moving",
                description="立刻停止当前移动和挖掘。",
                parameters={"type": "object", "properties": {}, "required": []},
            ),
            ToolSpec(
                name="inspect_nearest_chest",
                description="走到附近最近的箱子（会自动开木门）、打开查看里面的中文物品清单、记入记忆并关闭箱子。",
                parameters={
                    "type": "object",
                    "properties": {
                        "radius": {"type": "integer", "description": "搜索箱子半径（默认24）"},
                    },
                    "required": [],
                },
            ),
            ToolSpec(
                name="store_item_in_chest",
                description="把背包里匹配名称的物品存入附近最近的箱子（自动走过去开门、开箱、存取、关箱）。",
                parameters={
                    "type": "object",
                    "properties": {
                        "item_query": {"type": "string", "description": "物品中文名或注册名关键词，如 沙砾 或 桃花心木"},
                        "radius": {"type": "integer", "description": "搜索箱子半径（默认24）"},
                    },
                    "required": ["item_query"],
                },
            ),
            ToolSpec(
                name="fetch_item_from_chest",
                description="从附近最近的箱子里取出匹配名称的物品到自己背包（自动走过去开门、开箱、取出、关箱）。",
                parameters={
                    "type": "object",
                    "properties": {
                        "item_query": {"type": "string", "description": "物品中文名或注册名关键词，如 小刀 或 黏土粉"},
                        "radius": {"type": "integer", "description": "搜索箱子半径（默认24）"},
                    },
                    "required": ["item_query"],
                },
            ),
            ToolSpec(
                name="drop_item",
                description="从快捷栏（36-44槽）把指定物品丢在地上交给队友。",
                parameters={
                    "type": "object",
                    "properties": {
                        "item_query": {"type": "string", "description": "物品中文名或注册名关键词"},
                    },
                    "required": ["item_query"],
                },
            ),
            ToolSpec(
                name="interact_block",
                description="通用方块右键交互（自动走近并开门后发 C08 右键）：可用于睡床设重生点/跳夜、拉拉杆、按按钮、开关门、右键收菜园或抽屉、手持物品放浇铸台。",
                parameters={
                    "type": "object",
                    "properties": {
                        "x": {"type": "integer"},
                        "y": {"type": "integer"},
                        "z": {"type": "integer"},
                        "approach": {"type": "boolean", "description": "距离超过 3.8 格时是否先自动走近（默认 true）"},
                        "slot": {"type": "integer", "description": "可选快捷栏窗口槽号 36-44（右键前切换手持物品并随 C08 发送）"},
                    },
                    "required": ["x", "y", "z"],
                },
            ),
            ToolSpec(
                name="get_smeltery_fluids",
                description="读取已缓存的 MC 1.7.10 S35UpdateTileEntity 流体列表（如匠魂冶炼炉内全部熔融金属 FluidName/Amount）。留空坐标列出全部已缓存含液体方块实体。",
                parameters={
                    "type": "object",
                    "properties": {
                        "x": {"type": "integer"},
                        "y": {"type": "integer"},
                        "z": {"type": "integer"},
                    },
                },
            ),
            ToolSpec(
                name="select_smeltery_fluid",
                description="向 TConstruct 通道发送 SmelteryPacket (disc=13) 切换匠魂冶炼炉最底层液体顺序。",
                parameters={
                    "type": "object",
                    "properties": {
                        "x": {"type": "integer"},
                        "y": {"type": "integer"},
                        "z": {"type": "integer"},
                        "fluid_id": {"type": "integer", "description": "Forge 流体数值 ID"},
                        "shift": {"type": "boolean", "description": "是否按 Shift 移动（默认 false 置底）"},
                    },
                    "required": ["x", "y", "z", "fluid_id"],
                },
            ),
            ToolSpec(
                name="leave_bed",
                description="离开当前正在睡的床（发 1.7.10 C0B 下床包）。",
                parameters={"type": "object", "properties": {}, "required": []},
            ),
            ToolSpec(
                name="eat_food",
                description="切到快捷栏指定槽位（36..44）并长按右键吃食物/使用物品（发 1.7.10 C08 对空右键包并等待 hold_ms 后发 C07 松开），返回前后饱食度与血量。",
                parameters={
                    "type": "object",
                    "properties": {
                        "slot": {"type": "integer", "description": "快捷栏绝对槽号（36..44）"},
                        "hold_ms": {"type": "integer", "description": "长按毫秒数（100..4000，默认 1750）"},
                    },
                    "required": ["slot"],
                },
            ),
            ToolSpec(
                name="respawn",
                description="发送重生数据包（1.7.10 C16 ClientStatus action=0）从死亡画面复活。",
                parameters={"type": "object", "properties": {}, "required": []},
            ),
            ToolSpec(
                name="attack_entity",
                description="对指定实体 ID 发送一次 MC 1.7.10 挥手并攻击（C02PacketUseEntity action=1）。",
                parameters={
                    "type": "object",
                    "properties": {
                        "entity_id": {"type": "integer", "description": "目标实体 ID（来自 get_situation nearby_entities）"},
                    },
                    "required": ["entity_id"],
                },
            ),
            ToolSpec(
                name="open_block_container",
                description="通用打开任意坐标的容器或机器（原版熔炉、工作台、铁箱子、焦炉、GT 蒸汽/电力机器等），返回窗口 ID、机器槽位、玩家映射槽位和 S31 进度属性。用完请记得调用 close_container。",
                parameters={
                    "type": "object",
                    "properties": {
                        "x": {"type": "integer"},
                        "y": {"type": "integer"},
                        "z": {"type": "integer"},
                        "approach": {"type": "boolean", "description": "距离较远时是否先自动走近并开门（默认 true）"},
                    },
                    "required": ["x", "y", "z"],
                },
            ),
            ToolSpec(
                name="click_container_slot",
                description="对当前已打开的容器/熔炉/机器执行一次精确槽位点击（mode=0 左/右键拿放，mode=1 Shift 快捷转移），返回服务端刷新后的窗口状态。",
                parameters={
                    "type": "object",
                    "properties": {
                        "slot": {"type": "integer", "description": "窗口内绝对槽号（机器槽为 0..container_slots-1，玩家背包槽见 open_block_container 返回的 player_slots）"},
                        "button": {"type": "integer", "description": "0=左键整组，1=右键拿一半或放1个（默认 0）"},
                        "mode": {"type": "integer", "description": "0=普通点击，1=Shift快速转移（默认 0）"},
                    },
                    "required": ["slot"],
                },
            ),
            ToolSpec(
                name="move_container_slot",
                description="在当前打开的熔炉/工作台/机器/箱子里，把物品从 from_slot 精确搬运到 to_slot（例如把背包矿石放到熔炉 0 号槽、煤炭放到 1 号槽、或工作台逐格摆配方）。",
                parameters={
                    "type": "object",
                    "properties": {
                        "from_slot": {"type": "integer", "description": "来源窗口槽号"},
                        "to_slot": {"type": "integer", "description": "目标窗口槽号"},
                        "one_only": {"type": "boolean", "description": "是否只放 1 个物品并把剩余放回原槽（默认 false 整组搬运）"},
                    },
                    "required": ["from_slot", "to_slot"],
                },
            ),
            ToolSpec(
                name="close_container",
                description="关闭当前打开的容器/熔炉/机器窗口。",
                parameters={"type": "object", "properties": {}, "required": []},
            ),
            ToolSpec(
                name="save_landmark",
                description="把当前位置或指定坐标记为持久化地标（例如 Home、海岸候选点）。",
                parameters={
                    "type": "object",
                    "properties": {
                        "name": {"type": "string", "description": "地标名"},
                        "note": {"type": "string", "description": "简短备注"},
                        "x": {"type": "integer"},
                        "y": {"type": "integer"},
                        "z": {"type": "integer"},
                    },
                    "required": ["name"],
                },
            ),
            ToolSpec(
                name="record_proposal",
                description="把玩家提出但尚未正式授权立即执行的未来想法/约定记为 proposal（提议），绝不擅自当成已授权任务。",
                parameters={
                    "type": "object",
                    "properties": {
                        "title": {"type": "string", "description": "简短标题，如 明天把基地搬到海边"},
                        "detail": {"type": "string", "description": "补充细节或还缺什么条件"},
                    },
                    "required": ["title"],
                },
            ),
            ToolSpec(
                name="authorize_task",
                description="当主人明确确认/批准某项行动时，将已有提议升级为 authorized 或新建已授权任务。",
                parameters={
                    "type": "object",
                    "properties": {
                        "task_id": {"type": "integer", "description": "已有提议的 ID（可选，不填则新建）"},
                        "title": {"type": "string", "description": "新建任务标题（未填 task_id 时必填）"},
                        "detail": {"type": "string", "description": "补充说明"},
                    },
                    "required": [],
                },
            ),
            ToolSpec(
                name="update_task_status",
                description="更新任务状态为 in_progress、done 或 cancelled。",
                parameters={
                    "type": "object",
                    "properties": {
                        "task_id": {"type": "integer"},
                        "status": {"type": "string", "enum": ["in_progress", "done", "cancelled"]},
                        "note": {"type": "string"},
                    },
                    "required": ["task_id", "status"],
                },
            ),
            ToolSpec(
                name="search_memory",
                description="检索记忆中的地标、以前盘点过的箱子物品和当前约定/任务。",
                parameters={
                    "type": "object",
                    "properties": {
                        "query": {"type": "string", "description": "物品或地标关键词（可留空查全部摘要）"},
                    },
                    "required": [],
                },
            ),
            ToolSpec(
                name="get_quest_progress",
                description="查看 BetterQuesting 任务书的实时进度：小队信息、各章节完成数，以及当前已解锁可做的下一批中文任务和所需材料。",
                parameters={
                    "type": "object",
                    "properties": {
                        "chapter_query": {"type": "string", "description": "可选章节关键词，如 由此开始 或 蒸汽"},
                        "limit": {"type": "integer", "description": "最多返回多少个已解锁任务（默认12）"},
                    },
                    "required": [],
                },
            ),
            ToolSpec(
                name="search_quests",
                description="在 GTNH 2.9.3 中文任务书中按任务名或材料名检索，返回完成状态、所需物品、缺失的前置任务和简短说明。",
                parameters={
                    "type": "object",
                    "properties": {
                        "query": {"type": "string", "description": "任务名或物品关键词，如 燧石 或 蒸汽高炉"},
                        "limit": {"type": "integer", "description": "最多返回条数（默认6）"},
                    },
                    "required": ["query"],
                },
            ),
            ToolSpec(
                name="accept_party_invite",
                description="接受主人发来的 BetterQuesting 小队邀请，加入后即可实时共享小队任务进度。",
                parameters={
                    "type": "object",
                    "properties": {
                        "party_id": {"type": "integer", "description": "可选小队 ID；留空则接受第一个待处理邀请"},
                    },
                    "required": [],
                },
            ),
        ]

    def execute(self, name: str, args: dict[str, Any], actor: str, is_owner: bool) -> dict[str, Any]:
        try:
            if not is_owner and name in OWNER_TOOLS:
                return {"ok": False, "error": "only_owner_can_authorize" if name == "authorize_task" else "owner_required"}
            if name in wakeups.TOOLS:
                result = self.memory.wakeups.call(name, args)
                if name != "list_wakeups":
                    self.memory.export_markdown()
                return result
            if name == "get_situation":
                return self._get_situation()
            if name == "find_ore_veins":
                return veins.search(self.bridge, args, catalog=self.ore_catalog)
            if name == "lookup_ore_vein":
                return veins.lookup_knowledge(args, catalog=self.ore_catalog)
            if name == "scan_visible_ores":
                xray_arg = None if args.get("allow_xray") is None else bool(args.get("allow_xray"))
                return mining.scan_visible_ores(
                    self.bridge,
                    self._get_ore_catalog(),
                    radius=int(args.get("radius", 8)),
                    query=str(args.get("query", "")),
                    allow_xray_config=self.allow_xray_config,
                    allow_xray_request=xray_arg,
                    limit=int(args.get("limit", 12)),
                )
            if name == "plan_mining":
                xray_arg = None if args.get("allow_xray") is None else bool(args.get("allow_xray"))
                dig_arg = None if args.get("allow_dig_obstacles") is None else bool(args.get("allow_dig_obstacles"))
                return mining.plan_mining_dry_run(
                    self.bridge,
                    self.memory,
                    self._get_ore_catalog(),
                    owner_players=self.owner_players,
                    radius=int(args.get("radius", 8)),
                    target_materials=list(args.get("target_materials") or []),
                    auth_id=int(args["auth_id"]) if args.get("auth_id") is not None else None,
                    allow_xray_config=self.allow_xray_config,
                    allow_xray_request=xray_arg,
                    allow_dig_obstacles=dig_arg,
                )
            if name == "authorize_mining":
                if not is_owner:
                    return {"ok": False, "error": "only_owner_can_authorize_mining"}
                return self._authorize_mining(args, actor)
            if name == "start_mining_task":
                if not is_owner:
                    return {"ok": False, "error": "only_owner_can_start_mining"}
                return self._get_mining_manager().start_run(
                    self.bridge,
                    auth_id=int(args["auth_id"]),
                    vein_key=str(args.get("vein_key") or ""),
                    wait_sec=int(args.get("wait_sec", 0)),
                )
            if name == "get_mining_status":
                rid = int(args["run_id"]) if args.get("run_id") is not None else None
                return self._get_mining_manager().get_status(run_id=rid)
            if name == "stop_mining_task":
                return self._get_mining_manager().stop_active_run(
                    bridge=self.bridge,
                    reason=str(args.get("reason") or f"stop_by_{actor}"),
                )
            if name == "find_blocks":
                return self.bridge.find_blocks(str(args.get("query", "")), radius=int(args.get("radius", 24)))
            if name == "go_to_coords":
                return self._go_to_coords(int(args["x"]), int(args["y"]), int(args["z"]), wait_sec=int(args.get("wait_sec", 15)))
            if name == "go_to_landmark":
                return self._go_to_landmark(str(args.get("name", "")), wait_sec=int(args.get("wait_sec", 15)))
            if name == "come_to_player":
                return self._come_to_player(str(args.get("player_name") or actor), wait_sec=int(args.get("wait_sec", 15)))
            if name == "stop_moving":
                if self.mining_manager is not None:
                    self.mining_manager.stop_active_run(bridge=self.bridge, reason=f"stop_moving_by_{actor}")
                else:
                    self.bridge.move_stop()
                    self.bridge.block_stop()
                return {"ok": True, "stopped": True}
            if name == "inspect_nearest_chest":
                return self._inspect_nearest_chest(radius=int(args.get("radius", 24)))
            if name == "store_item_in_chest":
                return self._store_item_in_chest(str(args.get("item_query", "")), radius=int(args.get("radius", 24)))
            if name == "fetch_item_from_chest":
                return self._fetch_item_from_chest(str(args.get("item_query", "")), radius=int(args.get("radius", 24)))
            if name == "drop_item":
                return self._drop_item(str(args.get("item_query", "")))
            if name == "interact_block":
                slot_arg = int(args["slot"]) if args.get("slot") is not None else None
                return self._interact_block(
                    int(args["x"]),
                    int(args["y"]),
                    int(args["z"]),
                    approach=bool(args.get("approach", True)),
                    slot=slot_arg,
                )
            if name == "get_smeltery_fluids":
                x = int(args["x"]) if args.get("x") is not None else None
                y = int(args["y"]) if args.get("y") is not None else None
                z = int(args["z"]) if args.get("z") is not None else None
                return self.bridge.get_world_tile(x, y, z)
            if name == "select_smeltery_fluid":
                return self.bridge.smeltery_select_fluid(
                    int(args["x"]),
                    int(args["y"]),
                    int(args["z"]),
                    int(args["fluid_id"]),
                    shift=bool(args.get("shift", False)),
                )
            if name == "leave_bed":
                return self.bridge.leave_bed()
            if name == "eat_food":
                slot = int(args["slot"])
                hold_ms = int(args.get("hold_ms", 1750))
                before = self.bridge.get_state()
                res = self.bridge.use_item(slot, hold_ms=hold_ms)
                after = self.bridge.get_state()
                return {
                    **res,
                    "food_before": before.get("food"),
                    "food_after": after.get("food"),
                    "health_before": before.get("health"),
                    "health_after": after.get("health"),
                }
            if name == "respawn":
                return self.bridge.respawn()
            if name == "attack_entity":
                return self.bridge.attack_entity(int(args["entity_id"]))
            if name == "open_block_container":
                return self._open_block_container(
                    int(args["x"]),
                    int(args["y"]),
                    int(args["z"]),
                    approach=bool(args.get("approach", True)),
                )
            if name == "click_container_slot":
                return self._click_container_slot(
                    int(args["slot"]),
                    button=int(args.get("button", 0)),
                    mode=int(args.get("mode", 0)),
                )
            if name == "move_container_slot":
                return self._move_container_slot(
                    int(args["from_slot"]),
                    int(args["to_slot"]),
                    one_only=bool(args.get("one_only", False)),
                )
            if name == "close_container":
                return self.bridge.chest_close()
            if name == "save_landmark":
                return self._save_landmark(args)
            if name == "record_proposal":
                task = self.memory.add_task(
                    title=str(args.get("title", "")),
                    detail=str(args.get("detail", "")),
                    status="proposal",
                    proposed_by=actor,
                )
                return {"ok": True, "task": task}
            if name == "authorize_task":
                if not is_owner:
                    return {"ok": False, "error": "only_owner_can_authorize"}
                return self._authorize_task(args, actor)
            if name == "update_task_status":
                if not is_owner and str(args.get("status")) != "in_progress":
                    return {"ok": False, "error": "only_owner_can_change_task_status"}
                updated = self.memory.update_task_status(
                    int(args["task_id"]),
                    str(args["status"]),
                    detail_append=str(args.get("note", "")) or None,
                )
                return {"ok": updated is not None, "task": updated}
            if name == "search_memory":
                q = str(args.get("query", "")).strip()
                return {
                    "ok": True,
                    "landmarks": self.memory.list_landmarks(),
                    "chests": self.memory.search_chests(q),
                    "tasks": self.memory.list_tasks(include_closed=False),
                    "mine_sites": self.memory.list_mine_sites(),
                    "mining_authorizations": self.memory.list_mining_authorizations(active_only=True),
                }
            if name == "get_quest_progress":
                return self._get_quest_progress(
                    chapter_query=str(args.get("chapter_query", "")),
                    limit=int(args.get("limit", 12)),
                )
            if name == "search_quests":
                return self._search_quests(
                    query=str(args.get("query", "")),
                    limit=int(args.get("limit", 6)),
                )
            if name == "accept_party_invite":
                if not is_owner:
                    return {"ok": False, "error": "only_owner_can_accept_party_invite"}
                pid = int(args["party_id"]) if args.get("party_id") is not None else None
                return self.bridge.accept_quest_invite(party_id=pid)
            return {"ok": False, "error": f"unknown_tool:{name}"}
        except (BridgeError, KeyError, ValueError, TypeError, OverflowError) as exc:
            return {"ok": False, "error": str(exc)}

    def _get_situation(self) -> dict[str, Any]:
        state = self.bridge.get_state()
        bag = self.bridge.get_bag()
        entities = self.bridge.get_entities(radius=24.0)
        container = self.bridge.get_container()
        return {
            "ok": True,
            "position": state.get("position"),
            "health": state.get("health"),
            "day_tick": state.get("day_tick"),
            "online_players": state.get("online_players", []),
            "container": container if container.get("is_open") else None,
            "food": state.get("food"),
            "movement": state.get("movement"),
            "bag_items": [
                {"slot": it["slot"], "label": it["label"], "registry_name": it["registry_name"], "count": it["count"]}
                for it in bag.get("items", [])
            ],
            "container_open": container.get("is_open", False),
            "nearby_entities": entities.get("entities", [])[:12],
        }

    def _wait_for_movement(self, wait_sec: int) -> dict[str, Any]:
        if wait_sec <= 0:
            return {"status": "Moving", "waited": False}
        start_state = self.bridge.get_state()
        start_hp = float(start_state.get("health") or 20.0)
        deadline = time.monotonic() + min(wait_sec, 30)
        while time.monotonic() < deadline:
            self._sleep(0.35)
            st = self.bridge.get_state()
            hp = float(st.get("health") or 20.0)
            if hp < start_hp - 0.5:
                self.bridge.move_stop()
                return {"status": "AbortedDamage", "health": hp, "position": st.get("position")}
            mv = st.get("movement") or {}
            status = str(mv.get("status") or "Idle")
            if status != "Moving":
                return {"status": status, "movement": mv, "position": st.get("position")}
        st = self.bridge.get_state()
        return {"status": "StillMoving", "movement": st.get("movement"), "position": st.get("position")}

    def _go_to_coords(self, x: int, y: int, z: int, wait_sec: int = 15) -> dict[str, Any]:
        res = self.bridge.move_go(x, y, z)
        if not res.get("ok"):
            return res
        outcome = self._wait_for_movement(wait_sec)
        return {"ok": True, "started": res, "outcome": outcome}

    def _go_to_landmark(self, name: str, wait_sec: int = 15) -> dict[str, Any]:
        lm = self.memory.get_landmark(name)
        if not lm:
            return {"ok": False, "error": "landmark_not_found", "known": [x["name"] for x in self.memory.list_landmarks()]}
        return self._go_to_coords(lm["x"], lm["y"], lm["z"], wait_sec=wait_sec)

    def _come_to_player(self, player_name: str, wait_sec: int = 15) -> dict[str, Any]:
        ents = self.bridge.get_entities(radius=64.0, kind="player").get("entities", [])
        target = None
        for e in ents:
            if str(e.get("name", "")).lower() == player_name.lower():
                target = e
                break
        if not target:
            return {"ok": False, "error": "player_not_in_range", "seen_players": [e.get("name") for e in ents]}
        tx, ty, tz = int(math.floor(target["x"])), int(math.floor(target["y"])), int(math.floor(target["z"]))
        res = self.bridge.move_approach(tx, ty, tz, radius=2)
        if not res.get("ok"):
            res = self.bridge.move_go(tx, ty, tz)
        if not res.get("ok"):
            return res
        outcome = self._wait_for_movement(wait_sec)
        return {"ok": True, "player": target["name"], "target": {"x": tx, "y": ty, "z": tz}, "outcome": outcome}

    def _approach_and_open_nearest_chest(self, radius: int = 24) -> tuple[dict[str, Any] | None, dict[str, Any]]:
        found = self.bridge.find_blocks("chest", radius=radius, limit=4)
        blocks = found.get("blocks", []) if found.get("ok") else []
        if not blocks:
            return None, {"ok": False, "error": "no_chest_nearby", "radius": radius}
        chest = blocks[0]
        if float(chest.get("distance", 99.0)) > 3.8:
            mv = self.bridge.move_approach(chest["x"], chest["y"], chest["z"], radius=2)
            if not mv.get("ok"):
                return None, {"ok": False, "error": f"approach_failed:{mv.get('error')}", "chest": chest}
            outcome = self._wait_for_movement(20)
            if outcome.get("status") not in ("Completed", "Idle"):
                return None, {"ok": False, "error": f"walk_incomplete:{outcome.get('status')}", "chest": chest}

        opened = self.bridge.chest_open(chest["x"], chest["y"], chest["z"])
        if not opened.get("ok"):
            return None, {"ok": False, "error": f"open_failed:{opened.get('error')}", "chest": chest}

        for _ in range(15):
            self._sleep(0.2)
            cont = self.bridge.get_container()
            if cont.get("is_open") and cont.get("revision", 0) > 0:
                return chest, cont
        return None, {"ok": False, "error": "chest_open_timeout", "chest": chest}

    def _record_chest_memory(self, chest: dict[str, Any], cont: dict[str, Any]) -> None:
        st = self.bridge.get_state()
        dim = int((st.get("position") or {}).get("dimension", 0))
        self.memory.save_chest_snapshot(
            dimension=dim,
            x=int(chest["x"]),
            y=int(chest["y"]),
            z=int(chest["z"]),
            title=str(cont.get("title") or chest.get("name") or "箱子"),
            items=cont.get("items", []),
        )

    def _inspect_nearest_chest(self, radius: int = 24) -> dict[str, Any]:
        chest, cont = self._approach_and_open_nearest_chest(radius=radius)
        if chest is None:
            return cont
        try:
            self._record_chest_memory(chest, cont)
            return {
                "ok": True,
                "chest": {"x": chest["x"], "y": chest["y"], "z": chest["z"], "title": cont.get("title")},
                "items": [
                    {"slot": it["slot"], "label": it["label"], "count": it["count"]}
                    for it in cont.get("items", [])
                ],
            }
        finally:
            self.bridge.chest_close()

    def _store_item_in_chest(self, item_query: str, radius: int = 24) -> dict[str, Any]:
        bag = self.bridge.get_bag()
        matches = [it for it in bag.get("items", []) if 9 <= int(it["slot"]) <= 44 and _match_item_query(it, item_query)]
        if not matches:
            return {"ok": False, "error": "item_not_in_bag", "query": item_query}

        chest, cont = self._approach_and_open_nearest_chest(radius=radius)
        if chest is None:
            return cont
        try:
            target_item = matches[0]
            put_res = shift_put_player_slot_verified(self.bridge, int(target_item["slot"]), sleep_fn=self._sleep)
            if not put_res.get("ok"):
                return put_res
            updated = put_res.get("container") or cont
            self._record_chest_memory(chest, updated)
            return {
                "ok": True,
                "stored": target_item["label"],
                "count": put_res.get("deposited", target_item["count"]),
                "from_slot": target_item["slot"],
                "chest": {"x": chest["x"], "y": chest["y"], "z": chest["z"]},
            }
        finally:
            self.bridge.chest_close()

    def _fetch_item_from_chest(self, item_query: str, radius: int = 24) -> dict[str, Any]:
        chest, cont = self._approach_and_open_nearest_chest(radius=radius)
        if chest is None:
            return cont
        try:
            matches = [it for it in cont.get("items", []) if _match_item_query(it, item_query)]
            if not matches:
                self._record_chest_memory(chest, cont)
                return {
                    "ok": False,
                    "error": "item_not_in_chest",
                    "query": item_query,
                    "available": [it["label"] for it in cont.get("items", [])[:15]],
                }
            target = matches[0]
            prev_rev = int(cont.get("revision", 0))
            res = self.bridge.chest_take(int(target["slot"]))
            if not res.get("ok"):
                return res
            updated = cont
            for _ in range(15):
                self._sleep(0.2)
                cur = self.bridge.get_container()
                if int(cur.get("revision", 0)) > prev_rev:
                    updated = cur
                    break
            self._record_chest_memory(chest, updated)
            return {
                "ok": True,
                "fetched": target["label"],
                "count": target["count"],
                "from_container_slot": target["slot"],
                "chest": {"x": chest["x"], "y": chest["y"], "z": chest["z"]},
            }
        finally:
            self.bridge.chest_close()

    def _drop_item(self, item_query: str) -> dict[str, Any]:
        bag = self.bridge.get_bag()
        matches = [it for it in bag.get("items", []) if 36 <= int(it["slot"]) <= 44 and _match_item_query(it, item_query)]
        if not matches:
            return {"ok": False, "error": "item_not_in_hotbar", "query": item_query}
        target = matches[0]
        res = self.bridge.bag_drop(int(target["slot"]), drop_all=True)
        return {"ok": bool(res.get("ok")), "dropped": target["label"], "count": target["count"], "slot": target["slot"]}

    def _ensure_within_reach(self, x: int, y: int, z: int, approach: bool) -> dict[str, Any] | None:
        if not approach:
            return None
        st = self.bridge.get_state()
        pos = st.get("position") or {}
        if "x" in pos and "eye_y" in pos and "z" in pos:
            dx = (x + 0.5) - float(pos["x"])
            dy = (y + 0.5) - float(pos["eye_y"])
            dz = (z + 0.5) - float(pos["z"])
            if math.sqrt(dx * dx + dy * dy + dz * dz) <= 3.8:
                return None
        mv = self.bridge.move_approach(x, y, z, radius=2)
        if not mv.get("ok"):
            return {"ok": False, "error": f"approach_failed:{mv.get('error')}", "target": {"x": x, "y": y, "z": z}}
        outcome = self._wait_for_movement(20)
        if outcome.get("status") not in ("Completed", "Idle"):
            return {"ok": False, "error": f"walk_incomplete:{outcome.get('status')}", "target": {"x": x, "y": y, "z": z}}
        return None

    def _interact_block(self, x: int, y: int, z: int, approach: bool = True, slot: int | None = None) -> dict[str, Any]:
        err = self._ensure_within_reach(x, y, z, approach)
        if err is not None:
            return err
        return self.bridge.block_use(x, y, z, slot=slot)

    def _open_block_container(self, x: int, y: int, z: int, approach: bool = True) -> dict[str, Any]:
        err = self._ensure_within_reach(x, y, z, approach)
        if err is not None:
            return err
        prev = self.bridge.get_container()
        prev_rev = int(prev.get("revision", 0)) if prev.get("is_open") else 0
        used = self.bridge.block_use(x, y, z)
        if not used.get("ok"):
            return used
        for _ in range(15):
            self._sleep(0.2)
            cont = self.bridge.get_container()
            if cont.get("is_open") and int(cont.get("revision", 0)) > prev_rev and int(cont.get("total_slots", 0)) > 0:
                return cont
        return {"ok": False, "error": "container_open_timeout", "target": {"x": x, "y": y, "z": z}}

    def _click_and_wait_container(self, slot: int, button: int = 0, mode: int = 0) -> dict[str, Any]:
        return click_and_wait_container(self.bridge, slot, button=button, mode=mode, sleep_fn=self._sleep)

    def _click_container_slot(self, slot: int, button: int = 0, mode: int = 0) -> dict[str, Any]:
        return self._click_and_wait_container(slot, button=button, mode=mode)

    def _move_container_slot(self, from_slot: int, to_slot: int, one_only: bool = False) -> dict[str, Any]:
        return move_container_slot_verified(self.bridge, from_slot, to_slot, one_only=one_only, sleep_fn=self._sleep)

    def _authorize_mining(self, args: dict[str, Any], actor: str) -> dict[str, Any]:
        owner_set = {p.lower() for p in self.owner_players}
        if actor.strip().lower() not in owner_set:
            return {"ok": False, "error": "only_owner_can_authorize_mining"}
        min_x, max_x = int(args["min_x"]), int(args["max_x"])
        min_y, max_y = int(args["min_y"]), int(args["max_y"])
        min_z, max_z = int(args["min_z"]), int(args["max_z"])
        if min_x > max_x:
            min_x, max_x = max_x, min_x
        if min_y > max_y:
            min_y, max_y = max_y, min_y
        if min_z > max_z:
            min_z, max_z = max_z, min_z
        max_blocks = max(1, min(512, int(args.get("max_blocks", 8))))
        max_harvest = max(1, min(1024, int(args.get("max_harvest", 32))))
        time_limit_sec = max(15, min(3600, int(args.get("time_limit_sec", 180))))
        valid_minutes = max(5, min(1440, int(args.get("valid_minutes", 60))))
        expires_at = (datetime.now(timezone.utc) + timedelta(minutes=valid_minutes)).strftime("%Y-%m-%dT%H:%M:%SZ")

        chest_arg = args.get("deposit_chest")
        deposit_chest = None
        if isinstance(chest_arg, dict):
            deposit_chest = {
                "dimension": int(chest_arg.get("dimension", args["dimension"])),
                "x": int(chest_arg["x"]),
                "y": int(chest_arg["y"]),
                "z": int(chest_arg["z"]),
            }

        allow_dig_obstacles = bool(args.get("allow_dig_obstacles", False))
        allowed_actions = (
            ["mine_exposed_ores", "dig_obstacles", "return_home", "deposit_to_chest"]
            if allow_dig_obstacles
            else None
        )

        auth = self.memory.create_mining_authorization(
            authorized_by=actor,
            dimension=int(args["dimension"]),
            zone_name=str(args.get("zone_name") or "").strip(),
            bounds={"min_x": min_x, "max_x": max_x, "min_y": min_y, "max_y": max_y, "min_z": min_z, "max_z": max_z},
            max_blocks=max_blocks,
            max_harvest=max_harvest,
            time_limit_sec=time_limit_sec,
            expires_at=expires_at,
            target_materials=[str(m) for m in (args.get("target_materials") or []) if str(m).strip()],
            deposit_chest=deposit_chest,
            allowed_actions=allowed_actions,
            task_id=int(args["task_id"]) if args.get("task_id") is not None else None,
        )
        return {"ok": True, "authorization": auth}

    def _save_landmark(self, args: dict[str, Any]) -> dict[str, Any]:
        st = self.bridge.get_state()
        pos = st.get("position") or {}
        dim = int(pos.get("dimension", 0))
        x = int(args["x"]) if "x" in args and args["x"] is not None else int(math.floor(float(pos.get("x", 0))))
        y = int(args["y"]) if "y" in args and args["y"] is not None else int(math.floor(float(pos.get("feet_y", 64))))
        z = int(args["z"]) if "z" in args and args["z"] is not None else int(math.floor(float(pos.get("z", 0))))
        lm = self.memory.save_landmark(str(args["name"]), dim, x, y, z, note=str(args.get("note", "")))
        return {"ok": True, "landmark": lm}

    def _authorize_task(self, args: dict[str, Any], actor: str) -> dict[str, Any]:
        if args.get("task_id") is not None:
            updated = self.memory.update_task_status(
                int(args["task_id"]),
                "authorized",
                authorized_by=actor,
                detail_append=str(args.get("detail", "")) or None,
            )
            return {"ok": updated is not None, "task": updated}
        title = str(args.get("title", "")).strip()
        if not title:
            return {"ok": False, "error": "missing_task_id_or_title"}
        task = self.memory.add_task(
            title=title,
            detail=str(args.get("detail", "")),
            status="authorized",
            proposed_by=actor,
            authorized_by=actor,
        )
        return {"ok": True, "task": task}

    def _get_quest_progress(self, chapter_query: str = "", limit: int = 12) -> dict[str, Any]:
        live = self.bridge.get_quests()
        if self.quest_catalog is None:
            return {
                "ok": True,
                "catalog_loaded": False,
                "synced": live.get("synced", False),
                "party": live.get("party"),
                "pending_invites": live.get("pending_invites", []),
                "completed_total": live.get("completed_count", 0),
                "note": "未加载离线中文任务图谱（data/local/gtnh-2.9.3-zh_CN.quests.json），仅返回原始统计。",
            }
        return self.quest_catalog.summarize_progress(live, chapter_query=chapter_query, limit=limit)

    def _search_quests(self, query: str, limit: int = 6) -> dict[str, Any]:
        if self.quest_catalog is None:
            return {"ok": False, "error": "quest_catalog_not_loaded"}
        live = self.bridge.get_quests()
        return self.quest_catalog.search_quests(query, live, limit=limit)
