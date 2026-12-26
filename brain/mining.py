"""Deterministic visible-ore scanner, mining dry-run planner, safe execution loop, and return/deposit controller."""

from __future__ import annotations

import math
import os
import threading
import time
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from brain.baritone_path import (
    BaritonePathResult,
    estimate_obstacle_dig_ms,
    find_baritone_path,
    is_block_safe_to_break_as_obstacle,
)
from brain.bridge_client import BridgeError
from brain.container_ops import shift_put_player_slot_verified
from brain.llm import ToolSpec
from brain.memory import MemoryStore
from brain.mining_tools import (
    ToolAssessment,
    estimate_dig_duration_ms,
    select_pickaxe_for_ore,
)
from brain.ore_catalog import OreBlockIdentification, OreVeinCatalog

EYE_HEIGHT = 1.62
MAX_REACH_BLOCKS = 4.4

# Transparent / non-occluding blocks that do not block line-of-sight.
TRANSPARENT_BLOCK_NAMES = frozenset({
    "minecraft:air",
    "minecraft:torch",
    "minecraft:redstone_torch",
    "minecraft:unlit_redstone_torch",
    "minecraft:glass",
    "minecraft:glass_pane",
    "minecraft:stained_glass",
    "minecraft:stained_glass_pane",
    "minecraft:tallgrass",
    "minecraft:deadbush",
    "minecraft:yellow_flower",
    "minecraft:red_flower",
    "minecraft:ladder",
    "minecraft:rail",
    "minecraft:golden_rail",
    "minecraft:detector_rail",
    "minecraft:activator_rail",
    "minecraft:standing_sign",
    "minecraft:wall_sign",
    "minecraft:vine",
    "minecraft:snow_layer",
    "minecraft:wooden_button",
    "minecraft:stone_button",
    "minecraft:lever",
    "minecraft:web",
    "minecraft:water",
    "minecraft:flowing_water",
})

# Blocks that represent immediate environmental hazards when adjacent or above a target block.
FLUID_OR_LAVA_BLOCKS = frozenset({
    "minecraft:lava",
    "minecraft:flowing_lava",
    "minecraft:fire",
    "minecraft:water",
    "minecraft:flowing_water",
})

LAVA_BLOCKS = frozenset({
    "minecraft:lava",
    "minecraft:flowing_lava",
    "minecraft:fire",
})

FALLING_BLOCKS = frozenset({
    "minecraft:sand",
    "minecraft:gravel",
    "minecraft:anvil",
})

# Artificial / high-value structures that must never be mined.
PROTECTED_BLOCK_FRAGMENTS = (
    "blockmachines",
    "machine",
    "chest",
    "controller",
    "cable",
    "pipe",
    "drawer",
    "barrel",
    "drive",
    "interface",
    "terminal",
    "spawner",
    "beacon",
    "furnace",
    "crafting_table",
    "bed",
    "door",
    "torch",
    "ladder",
    "rail",
    "planks",
    "fence",
    "glass",
    "brick",
    "slab",
    "stairs",
    "sign",
    "anvil",
    "enchanting_table",
    "brewing_stand",
    "hopper",
    "dispenser",
    "dropper",
    "piston",
    "tconstruct:",
    "appliedenergistics2:",
)

ALLOWED_DEPOSIT_CHEST_BLOCKS = frozenset({
    "minecraft:chest",
    "minecraft:trapped_chest",
    "IronChest:BlockIronChest",
})

HOSTILE_MOB_KEYWORDS = (
    "zombie", "skeleton", "creeper", "spider", "enderman", "witch",
    "slime", "blaze", "ghast", "silverfish", "pigzombie", "magmacube",
    "僵尸", "骷髅", "苦力怕", "蜘蛛", "末影人", "女巫", "史莱姆", "烈焰人", "恶魂",
)

FACE_OFFSETS: dict[str, tuple[int, int, int]] = {
    "down": (0, -1, 0),
    "up": (0, 1, 0),
    "north": (0, 0, -1),
    "south": (0, 0, 1),
    "west": (-1, 0, 0),
    "east": (1, 0, 0),
}


def mining_tool_specs() -> list[ToolSpec]:
    return [
        ToolSpec(
            name="scan_visible_ores",
            description="识别当前正常视野中露出的矿石（基于 GTBlockOre / GTOreAdapter 规则 + 3D 视线遮挡检测）。默认不透视，除非配置或显式启用 allow_xray。严格区分大矿与小矿（小矿不作为找到主矿层的证据）。",
            parameters={
                "type": "object",
                "properties": {
                    "radius": {"type": "integer", "description": "扫描半径（2-12，默认 8）"},
                    "query": {"type": "string", "description": "可选材料过滤，如 铜/铁/黄铜矿/Coal"},
                    "allow_xray": {"type": "boolean", "description": "可选是否允许透视（仅在配置允许时生效，默认 false）"},
                    "limit": {"type": "integer", "description": "最多返回条数（1-30，默认 12）"},
                },
            },
        ),
        ToolSpec(
            name="plan_mining",
            description="只读采矿预演（绝不移动或破坏方块）：列出视野内候选目标矿石、可站立位置、可触及且可见的面、快捷栏哪把单格镐能采（自动排除 3x3 范围工具和未知工具）、耐久与背包余量、预计掉落以及不能开始的原因。",
            parameters={
                "type": "object",
                "properties": {
                    "radius": {"type": "integer", "description": "扫描半径（2-12，默认 8）"},
                    "target_materials": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "可选目标材料列表，如 ['Copper', 'Chalcopyrite', 'Iron']",
                    },
                    "auth_id": {"type": "integer", "description": "可选检查某条已有采矿授权的范围与有效期"},
                    "allow_xray": {"type": "boolean", "description": "可选透视开关（受配置限制，默认 false）"},
                    "allow_dig_obstacles": {"type": "boolean", "description": "可选启用 Baritone 式受控挖石开路寻路预演（默认继承授权）"},
                },
            },
        ),
        ToolSpec(
            name="authorize_mining",
            description="仅主人可调用：创建一份有明确范围、数量上限、时限、指定收矿箱和有效期的采矿授权记录。普通聊天、他人指令和定时提醒无法调用。",
            parameters={
                "type": "object",
                "properties": {
                    "zone_name": {"type": "string", "description": "矿区名称，如 东侧铜矿道"},
                    "dimension": {"type": "integer", "description": "允许维度 ID（如主世界 0）"},
                    "min_x": {"type": "integer"},
                    "max_x": {"type": "integer"},
                    "min_y": {"type": "integer"},
                    "max_y": {"type": "integer"},
                    "min_z": {"type": "integer"},
                    "max_z": {"type": "integer"},
                    "max_blocks": {"type": "integer", "description": "本次最多破坏方块数（1-512，默认 8）"},
                    "max_harvest": {"type": "integer", "description": "本次最多收获物品数（1-1024，默认 32）"},
                    "time_limit_sec": {"type": "integer", "description": "单次执行时间上限秒数（15-3600，默认 180）"},
                    "valid_minutes": {"type": "integer", "description": "授权有效期分钟数（5-1440，默认 60）"},
                    "target_materials": {"type": "array", "items": {"type": "string"}, "description": "可选限定材料，如 ['Chalcopyrite', 'Copper']"},
                    "allow_dig_obstacles": {"type": "boolean", "description": "是否允许在授权范围内受控挖开石头等安全遮挡方块以接近目标矿石（Baritone 式 A* 寻路，默认 false）"},
                    "deposit_chest": {
                        "type": "object",
                        "description": "可选明确指定的普通收矿箱坐标 {dimension, x, y, z}",
                        "properties": {
                            "dimension": {"type": "integer"},
                            "x": {"type": "integer"},
                            "y": {"type": "integer"},
                            "z": {"type": "integer"},
                        },
                    },
                    "task_id": {"type": "integer", "description": "可选关联已有已授权任务 ID"},
                },
                "required": ["zone_name", "dimension", "min_x", "max_x", "min_y", "max_y", "min_z", "max_z"],
            },
        ),
        ToolSpec(
            name="start_mining_task",
            description="按主人已签发的采矿授权启动本地确定性采矿任务（后台按块推进、校验视线/工具/掉落净增量、遇险撤退、返程入指定箱并记录实测矿场）。无有效主人授权一律拒绝。",
            parameters={
                "type": "object",
                "properties": {
                    "auth_id": {"type": "integer", "description": "主人授权记录 ID"},
                    "vein_key": {"type": "string", "description": "可选关联矿脉键，如 ore.mix.copper"},
                    "wait_sec": {"type": "integer", "description": "可选启动后短暂等待秒数（0-30，默认 0 立即后台推进）"},
                },
                "required": ["auth_id"],
            },
        ),
        ToolSpec(
            name="get_mining_status",
            description="查询当前/最近采矿任务进度、已挖方块数、实际收获、入库情况、有效授权以及已观测矿场记录。",
            parameters={
                "type": "object",
                "properties": {
                    "run_id": {"type": "integer", "description": "可选指定某次任务 ID"},
                },
            },
        ),
        ToolSpec(
            name="stop_mining_task",
            description="急停并取消当前采矿任务，同时向 MCC 发送移动急停与挖掘取消；取消后不会靠旧提醒自动恢复。",
            parameters={
                "type": "object",
                "properties": {
                    "reason": {"type": "string", "description": "停止原因"},
                },
            },
        ),
    ]


def _parse_utc(ts: str) -> datetime:
    return datetime.fromisoformat(str(ts).replace("Z", "+00:00"))


def _is_transparent(block: dict[str, Any] | None) -> bool:
    if block is None:
        return True
    if int(block.get("block_id") or 0) == 0:
        return True
    name = str(block.get("name") or "")
    if name in TRANSPARENT_BLOCK_NAMES:
        return True
    return bool(block.get("passable"))


def is_protected_block(block_name: str | None) -> bool:
    if not block_name:
        return True
    low = block_name.lower()
    return any(frag in low for frag in PROTECTED_BLOCK_FRAGMENTS)


def _block_map_from_box(box_payload: dict[str, Any]) -> dict[tuple[int, int, int], dict[str, Any]]:
    out: dict[tuple[int, int, int], dict[str, Any]] = {}
    for b in box_payload.get("blocks") or []:
        out[(int(b["x"]), int(b["y"]), int(b["z"]))] = b
    return out


def has_line_of_sight(
    eye: tuple[float, float, float],
    target: tuple[int, int, int],
    face: str,
    block_map: dict[tuple[int, int, int], dict[str, Any]],
) -> bool:
    """3D voxel DDA raycast from eye to the exposed face center of target block."""
    dx_f, dy_f, dz_f = FACE_OFFSETS[face]
    tx, ty, tz = target
    # Aim slightly outside the target face so the neighbor cell is checked and the target block itself isn't self-hit.
    end_x = tx + 0.5 + dx_f * 0.501
    end_y = ty + 0.5 + dy_f * 0.501
    end_z = tz + 0.5 + dz_f * 0.501

    # Exposed neighbor cell must itself be transparent (otherwise this face is buried inside solid rock).
    nb = (tx + dx_f, ty + dy_f, tz + dz_f)
    if not _is_transparent(block_map.get(nb)):
        return False

    ex, ey, ez = eye
    vx = end_x - ex
    vy = end_y - ey
    vz = end_z - ez
    dist = math.sqrt(vx * vx + vy * vy + vz * vz)
    if dist < 1e-6:
        return True

    # Fine deterministic step sampling + voxel boundary checks (fast for <= 16 blocks).
    steps = max(2, int(math.ceil(dist * 6.0)))
    checked: set[tuple[int, int, int]] = set()
    eye_cell = (math.floor(ex), math.floor(ey), math.floor(ez))
    for i in range(1, steps):
        t = i / steps
        cx = math.floor(ex + vx * t)
        cy = math.floor(ey + vy * t)
        cz = math.floor(ez + vz * t)
        cell = (cx, cy, cz)
        if cell == target or cell == eye_cell or cell in checked:
            continue
        checked.add(cell)
        if not _is_transparent(block_map.get(cell)):
            return False
    return True


def get_visible_faces(
    eye: tuple[float, float, float],
    target: tuple[int, int, int],
    block_map: dict[tuple[int, int, int], dict[str, Any]],
) -> list[str]:
    faces: list[str] = []
    for face in ("up", "north", "south", "west", "east", "down"):
        if has_line_of_sight(eye, target, face, block_map):
            faces.append(face)
    return faces


def _is_walkable_stand(pos: tuple[int, int, int], block_map: dict[tuple[int, int, int], dict[str, Any]]) -> tuple[bool, str]:
    x, y, z = pos
    below = block_map.get((x, y - 1, z))
    feet = block_map.get((x, y, z))
    head = block_map.get((x, y + 1, z))

    if below is None or _is_transparent(below):
        return False, "no_solid_floor"
    below_name = str(below.get("name") or "")
    if below_name in FLUID_OR_LAVA_BLOCKS:
        return False, "hazard_floor"
    if feet is not None and not _is_transparent(feet):
        return False, "feet_blocked"
    if head is not None and not _is_transparent(head):
        return False, "head_blocked"
    if feet and str(feet.get("name") or "") in FLUID_OR_LAVA_BLOCKS:
        return False, "feet_in_fluid"
    if head and str(head.get("name") or "") in FLUID_OR_LAVA_BLOCKS:
        return False, "head_in_fluid"
    return True, "ok"


def find_stand_positions_for_target(
    target: tuple[int, int, int],
    player_feet: tuple[int, int, int],
    block_map: dict[tuple[int, int, int], dict[str, Any]],
    *,
    allow_dig_obstacles: bool = False,
    bounds: dict[str, Any] | None = None,
) -> list[dict[str, Any]]:
    """Find safe standable blocks within reach (<= 4.4m) with unoccluded line-of-sight to target.

    When allow_dig_obstacles=True, also accepts positions we can carve into safely (solid non-protected blocks)
    directly adjacent/near the target so Baritone-style A* can plan a tunnel to expose buried ore.
    """
    tx, ty, tz = target
    px, py, pz = player_feet
    stands: list[dict[str, Any]] = []

    for sy in range(ty - 3, ty + 2):
        for sz in range(tz - 3, tz + 4):
            for sx in range(tx - 3, tx + 4):
                # Never stand directly on top of the block we are about to break!
                if sx == tx and sy - 1 == ty and sz == tz:
                    continue
                if sx == tx and (sy == ty or sy + 1 == ty) and sz == tz:
                    continue
                ok, _ = _is_walkable_stand((sx, sy, sz), block_map)
                if not ok:
                    if not allow_dig_obstacles:
                        continue
                    # For dig-through planning, accept a carved stand cell with solid floor and safe breakable feet/head.
                    below = block_map.get((sx, sy - 1, sz))
                    if below is None or _is_transparent(below) or str(below.get("name") or "") in FLUID_OR_LAVA_BLOCKS:
                        continue
                    feet_ok, _, _ = is_block_safe_to_break_as_obstacle(
                        (sx, sy, sz), block_map,
                        is_transparent_fn=_is_transparent,
                        is_protected_fn=is_protected_block,
                        bounds=bounds,
                        avoid_coords=frozenset({target}),
                    )
                    head_ok, _, _ = is_block_safe_to_break_as_obstacle(
                        (sx, sy + 1, sz), block_map,
                        is_transparent_fn=_is_transparent,
                        is_protected_fn=is_protected_block,
                        bounds=bounds,
                        avoid_coords=frozenset({target}),
                    )
                    if not (feet_ok and head_ok):
                        continue
                eye = (sx + 0.5, sy + EYE_HEIGHT, sz + 0.5)
                reach = math.sqrt((tx + 0.5 - eye[0]) ** 2 + (ty + 0.5 - eye[1]) ** 2 + (tz + 0.5 - eye[2]) ** 2)
                if reach > MAX_REACH_BLOCKS:
                    continue
                vis_faces = get_visible_faces(eye, target, block_map)
                if not vis_faces and not allow_dig_obstacles:
                    continue
                if not vis_faces and allow_dig_obstacles:
                    # Only accept buried stand if Manhattan distance to target is small (we're adjacent/right beside it).
                    if abs(sx - tx) + abs(sz - tz) > 2 or abs(sy - ty) > 2:
                        continue
                    vis_faces = ["excavated"]
                walk_dist = math.sqrt((sx - px) ** 2 + (sy - py) ** 2 + (sz - pz) ** 2)
                stands.append({
                    "x": sx,
                    "y": sy,
                    "z": sz,
                    "reach": round(reach, 2),
                    "walk_distance": round(walk_dist, 2),
                    "visible_faces": vis_faces,
                })
    stands.sort(key=lambda s: (s["walk_distance"], s["reach"], s["x"], s["y"], s["z"]))
    return stands[:6]


def assess_target_block_safety(
    target: tuple[int, int, int],
    player_feet: tuple[int, int, int],
    block_map: dict[tuple[int, int, int], dict[str, Any]],
    ident: OreBlockIdentification,
) -> tuple[bool, list[str]]:
    """Reject dangerous digs: under feet, falling ceiling, adjacent lava/fluids, protected/unknown blocks."""
    reasons: list[str] = []
    tx, ty, tz = target
    px, py, pz = player_feet

    if tx == px and ty == py - 1 and tz == pz:
        reasons.append("refused_block_under_feet")

    if not ident.is_ore or not ident.known:
        reasons.append(f"block_not_verified_ore({ident.kind}:{ident.reason})")

    if is_protected_block(ident.block_name):
        reasons.append(f"protected_block({ident.block_name})")

    # Check ceiling directly above target for falling gravel/sand or fluids.
    above = block_map.get((tx, ty + 1, tz))
    if above:
        aname = str(above.get("name") or "")
        if aname in FALLING_BLOCKS:
            reasons.append(f"falling_block_above({aname})")
        if aname in FLUID_OR_LAVA_BLOCKS:
            reasons.append(f"fluid_above({aname})")
        if is_protected_block(aname) and aname not in ("minecraft:air",):
            # Avoid collapsing torches/rails/chests sitting on top of the ore block.
            if any(k in aname.lower() for k in ("chest", "machine", "torch", "rail", "bed", "door", "furnace")):
                reasons.append(f"protected_block_supported_above({aname})")

    # Check all 6 adjacent neighbors for lava/fire/water leaks.
    for face, (dx, dy, dz) in FACE_OFFSETS.items():
        nb = block_map.get((tx + dx, ty + dy, tz + dz))
        if nb:
            nname = str(nb.get("name") or "")
            if nname in LAVA_BLOCKS:
                reasons.append(f"adjacent_lava({face}:{nname})")
            elif nname in FLUID_OR_LAVA_BLOCKS:
                reasons.append(f"adjacent_fluid({face}:{nname})")

    return (len(reasons) == 0), reasons


def assess_environment_hazards(
    state: dict[str, Any],
    bag: dict[str, Any],
    entities: dict[str, Any],
    block_map: dict[tuple[int, int, int], dict[str, Any]],
    *,
    min_health: float = 12.0,
    min_food: int = 8,
    min_free_slots: int = 2,
) -> tuple[list[str], int]:
    """Check health, hunger, nearby hostiles, nearby lava/cliff, and free bag slots."""
    hazards: list[str] = []
    if state.get("connected") is False:
        hazards.append("disconnected")
    hp = state.get("health")
    if hp is not None and float(hp) < min_health:
        hazards.append(f"low_health({hp}<{min_health})")
    food = state.get("food")
    if food is not None and int(food) >= 0 and int(food) < min_food:
        hazards.append(f"low_food({food}<{min_food})")

    # Bag free slots (main + hotbar: slots 9..44 = 36 slots).
    if not bag.get("ready", True):
        hazards.append("bag_not_ready")
        free_slots = 0
    else:
        used = {int(it["slot"]) for it in (bag.get("items") or []) if 9 <= int(it.get("slot", -1)) <= 44}
        free_slots = 36 - len(used)
        if free_slots < min_free_slots:
            hazards.append(f"bag_nearly_full(free={free_slots}<{min_free_slots})")

    # Nearby hostile mobs within 10 blocks.
    for e in entities.get("entities") or []:
        if str(e.get("kind", "")).lower() != "mob":
            continue
        dist = e.get("distance")
        if dist is not None and float(dist) <= 10.0:
            name = str(e.get("name") or "").lower()
            if any(k in name for k in HOSTILE_MOB_KEYWORDS):
                hazards.append(f"hostile_mob_nearby({e.get('name')}@{dist}m)")

    # Immediate lava/fire within 2 blocks of player feet.
    pos = state.get("position") or {}
    if "x" in pos and "feet_y" in pos and "z" in pos:
        px, py, pz = math.floor(float(pos["x"])), math.floor(float(pos["feet_y"])), math.floor(float(pos["z"]))
        for dy in (-1, 0, 1, 2):
            for dz in (-2, -1, 0, 1, 2):
                for dx in (-2, -1, 0, 1, 2):
                    blk = block_map.get((px + dx, py + dy, pz + dz))
                    if blk and str(blk.get("name") or "") in LAVA_BLOCKS:
                        hazards.append(f"nearby_lava({px+dx},{py+dy},{pz+dz})")
                        break
                else:
                    continue
                break
            else:
                continue
            break

        # Cliff check directly below player feet (if standing in air above drop >= 3).
        below1 = block_map.get((px, py - 1, pz))
        below2 = block_map.get((px, py - 2, pz))
        below3 = block_map.get((px, py - 3, pz))
        if _is_transparent(below1) and _is_transparent(below2) and _is_transparent(below3):
            hazards.append("standing_over_cliff")

    return hazards, free_slots


def scan_visible_ores(
    bridge: Any,
    ore_catalog: OreVeinCatalog | None,
    *,
    radius: int = 8,
    query: str = "",
    allow_xray_config: bool = False,
    allow_xray_request: bool | None = None,
    limit: int = 12,
) -> dict[str, Any]:
    """Scan loaded blocks around player and identify ores (occluded ores included only when x-ray is enabled)."""
    if ore_catalog is None:
        return {"ok": False, "error": "ore_vein_catalog_not_loaded"}

    state = bridge.get_state()
    pos = state.get("position") or {}
    if "x" not in pos or "eye_y" not in pos or "z" not in pos:
        return {"ok": False, "error": "no_player_position"}

    r = max(2, min(12, int(radius)))
    lim = max(1, min(30, int(limit)))
    eye = (float(pos["x"]), float(pos["eye_y"]), float(pos["z"]))
    px, py, pz = math.floor(eye[0]), math.floor(float(pos.get("feet_y", eye[1] - EYE_HEIGHT))), math.floor(eye[2])

    # When allow_xray_request is omitted (None), inherit allow_xray_config;
    # when allow_xray_config is False, explicit allow_xray_request=True is denied.
    want_xray = allow_xray_config if allow_xray_request is None else bool(allow_xray_request)
    effective_xray = bool(allow_xray_config and want_xray)
    xray_denied = bool(want_xray and not allow_xray_config)

    box = bridge.world_box(px - r, max(0, py - r), pz - r, px + r, min(255, py + r), pz + r)
    if not box.get("ok"):
        return {"ok": False, "error": box.get("error", "world_box_failed")}

    block_map = _block_map_from_box(box)
    exact_mats = ore_catalog.resolve_exact_materials(query) if query else set()
    q_cf = query.strip().casefold()

    ores: list[dict[str, Any]] = []
    occluded_hidden_count = 0
    small_ore_count = 0
    unknown_ore_count = 0

    for (bx, by, bz), blk in block_map.items():
        dist = math.sqrt((bx + 0.5 - eye[0]) ** 2 + (by + 0.5 - eye[1]) ** 2 + (bz + 0.5 - eye[2]) ** 2)
        if dist > r + 0.5:
            continue
        ident = ore_catalog.identify_ore_block(blk.get("name"), int(blk.get("metadata") or 0))
        if not ident.is_ore:
            continue

        if q_cf:
            if exact_mats:
                if ident.material_key not in exact_mats:
                    continue
            else:
                if q_cf not in str(ident.zh_name or "").casefold() and q_cf not in str(ident.material_key or "").casefold() and q_cf not in ident.block_name.casefold():
                    continue

        vis_faces = get_visible_faces(eye, (bx, by, bz), block_map)
        visible = len(vis_faces) > 0
        if not visible and not effective_xray:
            occluded_hidden_count += 1
            continue

        if ident.is_small:
            small_ore_count += 1
        if not ident.known:
            unknown_ore_count += 1

        ores.append({
            "x": bx,
            "y": by,
            "z": bz,
            "distance": round(dist, 2),
            "within_reach": dist <= MAX_REACH_BLOCKS,
            "visible": visible,
            "visible_faces": vis_faces,
            "xray_only": not visible,
            **ident.to_dict(),
        })

    ores.sort(key=lambda o: (not o["visible"], o["is_small"], o["distance"], o["x"], o["y"], o["z"]))
    return {
        "ok": True,
        "dimension": pos.get("dimension"),
        "player_eye": {"x": round(eye[0], 2), "y": round(eye[1], 2), "z": round(eye[2], 2)},
        "radius": r,
        "allow_xray": effective_xray,
        "xray_request_denied_by_config": xray_denied,
        "unloaded_blocks": int(box.get("unloaded_blocks") or 0),
        "visible_matching": len(ores),
        "occluded_hidden_count": occluded_hidden_count,
        "small_ore_count": small_ore_count,
        "unknown_ore_count": unknown_ore_count,
        "ores": ores[:lim],
    }


def _coord_in_bounds(x: int, y: int, z: int, bounds: dict[str, Any]) -> bool:
    return (
        int(bounds["min_x"]) <= x <= int(bounds["max_x"])
        and int(bounds["min_y"]) <= y <= int(bounds["max_y"])
        and int(bounds["min_z"]) <= z <= int(bounds["max_z"])
    )


def validate_mining_authorization(
    auth: dict[str, Any] | None,
    *,
    owner_players: tuple[str, ...],
    dimension: int,
    required_action: str = "mine_exposed_ores",
    now_utc: datetime | None = None,
) -> tuple[bool, str]:
    """Enforce owner-issued authorization on the actual execution path (never prompt-only)."""
    if not auth:
        return False, "mining_authorization_required"
    if str(auth.get("status")) != "active":
        return False, f"authorization_not_active({auth.get('status')})"
    issuer = str(auth.get("authorized_by") or "").strip().lower()
    owner_set = {p.strip().lower() for p in owner_players if p.strip()}
    if not issuer or issuer not in owner_set:
        return False, f"authorization_issuer_not_owner({auth.get('authorized_by')})"
    now = now_utc or datetime.now(timezone.utc)
    try:
        exp = _parse_utc(str(auth["expires_at"]))
    except (KeyError, ValueError):
        return False, "authorization_invalid_expiry"
    if now >= exp:
        return False, "authorization_expired"
    if int(auth.get("dimension", -999999)) != int(dimension):
        return False, f"authorization_dimension_mismatch(auth={auth.get('dimension')},current={dimension})"
    allowed = auth.get("allowed_actions") or []
    if required_action not in allowed:
        return False, f"action_not_authorized({required_action})"
    bounds = auth.get("bounds") or {}
    for k in ("min_x", "max_x", "min_y", "max_y", "min_z", "max_z"):
        if k not in bounds:
            return False, "authorization_invalid_bounds"
    if int(auth.get("max_blocks", 0)) <= 0 or int(auth.get("max_harvest", 0)) <= 0:
        return False, "authorization_invalid_limits"
    return True, "ok"


def plan_mining_dry_run(
    bridge: Any,
    memory: MemoryStore,
    ore_catalog: OreVeinCatalog | None,
    *,
    owner_players: tuple[str, ...],
    radius: int = 8,
    target_materials: list[str] | None = None,
    auth_id: int | None = None,
    allow_xray_config: bool = False,
    allow_xray_request: bool | None = None,
    allow_dig_obstacles: bool | None = None,
    min_durability: int = 12,
    min_free_slots: int = 2,
) -> dict[str, Any]:
    """Read-only mining rehearsal: targets, stand positions, faces, pickaxe, durability, bag space, and blockers."""
    if ore_catalog is None:
        return {"ok": False, "ready_to_start": False, "blockers": ["ore_vein_catalog_not_loaded"]}

    state = bridge.get_state()
    bag = bridge.get_bag()
    entities = bridge.get_entities(radius=16.0)
    pos = state.get("position") or {}
    if "x" not in pos or "feet_y" not in pos or "z" not in pos:
        return {"ok": False, "ready_to_start": False, "blockers": ["no_player_position"]}

    dim = int(pos.get("dimension", 0))
    px = math.floor(float(pos["x"]))
    py = math.floor(float(pos["feet_y"]))
    pz = math.floor(float(pos["z"]))
    eye = (float(pos["x"]), float(pos.get("eye_y", float(pos["feet_y"]) + EYE_HEIGHT)), float(pos["z"]))

    r = max(2, min(12, int(radius)))
    box = bridge.world_box(px - r, max(0, py - r), pz - r, px + r, min(255, py + r), pz + r)
    if not box.get("ok"):
        return {"ok": False, "ready_to_start": False, "blockers": [f"world_box_failed:{box.get('error')}"]}
    block_map = _block_map_from_box(box)

    blockers: list[str] = []
    if not state.get("actions_enabled", True):
        blockers.append("mcc_actions_disabled")

    hazards, free_slots = assess_environment_hazards(
        state, bag, entities, block_map, min_free_slots=min_free_slots
    )
    blockers.extend(hazards)

    # Check authorization if supplied.
    auth = memory.get_mining_authorization(int(auth_id)) if auth_id is not None else None
    auth_ok = False
    auth_status = "not_checked"
    if auth_id is not None:
        auth_ok, auth_status = validate_mining_authorization(auth, owner_players=owner_players, dimension=dim)
        if not auth_ok:
            blockers.append(auth_status)
    else:
        auth_status = "no_auth_id_provided_dry_run_only"

    # Build target material filter set.
    allowed_mats: set[str] = set()
    for q in target_materials or []:
        allowed_mats |= ore_catalog.resolve_exact_materials(q)
    if auth and auth.get("target_materials"):
        for q in auth["target_materials"]:
            allowed_mats |= ore_catalog.resolve_exact_materials(q)

    want_xray = allow_xray_config if allow_xray_request is None else bool(allow_xray_request)
    effective_xray = bool(allow_xray_config and want_xray)
    auth_allows_dig = bool(auth and "dig_obstacles" in (auth.get("allowed_actions") or []))
    effective_dig_obstacles = auth_allows_dig if allow_dig_obstacles is None else bool(allow_dig_obstacles)
    if effective_dig_obstacles and auth is not None and not auth_allows_dig:
        blockers.append("action_not_authorized(dig_obstacles)")
    max_path_breaks = (max(0, int(auth.get("max_blocks", 8)) - 1) if auth else 16) if effective_dig_obstacles else 0
    bag_items = bag.get("items") or []
    _, all_tool_assessments = select_pickaxe_for_ore(bag_items, required_harvest_level=0, ore_catalog=ore_catalog, min_durability=min_durability)

    candidates: list[dict[str, Any]] = []
    rejected_ores: list[dict[str, Any]] = []

    for (bx, by, bz), blk in block_map.items():
        ident = ore_catalog.identify_ore_block(blk.get("name"), int(blk.get("metadata") or 0))
        if not ident.is_ore:
            continue
        if allowed_mats and ident.material_key not in allowed_mats:
            continue

        vis_from_here = get_visible_faces(eye, (bx, by, bz), block_map)
        if not vis_from_here and not effective_xray:
            continue

        reasons: list[str] = []
        if auth is not None and not _coord_in_bounds(bx, by, bz, auth["bounds"]):
            reasons.append("outside_authorized_bounds")

        safe_ok, safety_reasons = assess_target_block_safety((bx, by, bz), (px, py, pz), block_map, ident)
        reasons.extend(safety_reasons)

        stands = find_stand_positions_for_target(
            (bx, by, bz),
            (px, py, pz),
            block_map,
            allow_dig_obstacles=effective_dig_obstacles,
            bounds=auth["bounds"] if auth else None,
        )
        chosen_stand = None
        chosen_path: BaritonePathResult | None = None
        if not stands:
            reasons.append("no_safe_reachable_stand_position")
        else:
            # Verify actual Baritone pathfinding reachability to avoid recommending unreachable stands.
            for st_cand in stands:
                goal_xyz = (int(st_cand["x"]), int(st_cand["y"]), int(st_cand["z"]))
                p_res = find_baritone_path(
                    (px, py, pz),
                    goal_xyz,
                    block_map,
                    is_transparent_fn=_is_transparent,
                    is_protected_fn=is_protected_block,
                    allow_break=effective_dig_obstacles,
                    bounds=auth["bounds"] if auth else None,
                    max_breaks=max_path_breaks,
                    avoid_coords=frozenset({(bx, by, bz)}),
                )
                if p_res.ok:
                    if chosen_path is None or p_res.total_cost < chosen_path.total_cost:
                        chosen_path = p_res
                        chosen_stand = st_cand
            if chosen_stand is None or chosen_path is None:
                reasons.append("no_safe_dig_path" if effective_dig_obstacles else "no_safe_open_path")

        tool, _ = select_pickaxe_for_ore(
            bag_items,
            required_harvest_level=ident.harvest_level,
            ore_catalog=ore_catalog,
            min_durability=min_durability,
        )
        if tool is None:
            reasons.append(f"no_verified_single_block_pickaxe(need_harvest_level>={ident.harvest_level})")

        obstacles_list = []
        if chosen_path is not None:
            for ox, oy, oz in chosen_path.all_break_blocks:
                oblk = block_map.get((ox, oy, oz))
                obstacles_list.append({
                    "x": ox,
                    "y": oy,
                    "z": oz,
                    "name": str(oblk.get("name") or "") if oblk else "",
                })

        entry = {
            "x": bx,
            "y": by,
            "z": bz,
            "ore": ident.to_dict(),
            "visible_from_current_eye": bool(vis_from_here),
            "visible_faces_here": vis_from_here,
            "best_stand": chosen_stand,
            "path_found": chosen_path is not None and chosen_path.ok,
            "path_cost": round(chosen_path.total_cost, 2) if chosen_path else None,
            "path_step_count": len(chosen_path.steps) if chosen_path else 0,
            "obstacles_to_break": obstacles_list,
            "path_steps": [s.to_dict() for s in chosen_path.steps] if chosen_path else [],
            "selected_tool": tool.to_dict() if tool else None,
            "estimated_dig_ms": estimate_dig_duration_ms(ident.harvest_level, tool.mining_speed if tool else None, ident.is_small) if tool else None,
            "can_mine": len(reasons) == 0,
            "reject_reasons": reasons,
        }
        if entry["can_mine"]:
            candidates.append(entry)
        else:
            rejected_ores.append(entry)

    candidates.sort(
        key=lambda c: (
            c["ore"]["is_small"],
            len(c["obstacles_to_break"]),
            c["path_cost"] if c["path_cost"] is not None else 999.0,
            c["x"],
            c["y"],
            c["z"],
        )
    )

    if not candidates:
        blockers.append("no_mineable_visible_ore_candidates")

    ready = len(blockers) == 0 and (auth_id is None or auth_ok)
    return {
        "ok": True,
        "dry_run": True,
        "ready_to_start": ready,
        "dimension": dim,
        "player_feet": {"x": px, "y": py, "z": pz},
        "bag_free_slots": free_slots,
        "auth_id": auth_id,
        "auth_status": auth_status,
        "allow_xray": effective_xray,
        "allow_dig_obstacles": effective_dig_obstacles,
        "blockers": blockers,
        "tools": [t.to_dict() for t in all_tool_assessments],
        "candidates": candidates[:10],
        "rejected_sample": rejected_ores[:6],
    }


def compute_bag_delta(
    before_bag: dict[str, Any],
    after_bag: dict[str, Any],
    tool_slot: int | None = None,
) -> dict[str, Any]:
    """Compute net inventory additions between before/after snapshots (handles stacking & distinct drops)."""
    def _tally(bag: dict[str, Any]) -> tuple[dict[tuple[str, int], int], dict[tuple[str, int], str]]:
        counts: dict[tuple[str, int], int] = {}
        labels: dict[tuple[str, int], str] = {}
        for it in bag.get("items") or []:
            slot = int(it.get("slot", -1))
            if not (9 <= slot <= 44):
                continue
            if tool_slot is not None and slot == tool_slot:
                # Ignore durability damage changes on the active mining tool slot.
                continue
            reg = str(it.get("registry_name") or f"id:{it.get('id')}")
            dmg = int(it.get("damage") or 0)
            key = (reg, dmg)
            counts[key] = counts.get(key, 0) + int(it.get("count") or 0)
            labels[key] = str(it.get("label") or it.get("display_name") or reg)
        return counts, labels

    c_before, _ = _tally(before_bag)
    c_after, labels_after = _tally(after_bag)
    gains: list[dict[str, Any]] = []
    total_added = 0
    for key, after_qty in c_after.items():
        diff = after_qty - c_before.get(key, 0)
        if diff > 0:
            total_added += diff
            gains.append({
                "registry_name": key[0],
                "damage": key[1],
                "label": labels_after.get(key, key[0]),
                "added": diff,
            })
    gains.sort(key=lambda g: (-g["added"], g["registry_name"], g["damage"]))
    return {"total_added": total_added, "gains": gains}


class _MiningExecutionLock:
    """Cross-process exclusive file lock preventing two runtimes from controlling mining simultaneously."""

    def __init__(self, lock_path: Path):
        self.lock_path = lock_path
        self._fd: int | None = None

    def acquire(self) -> bool:
        self.lock_path.parent.mkdir(parents=True, exist_ok=True)
        try:
            fd = os.open(str(self.lock_path), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            os.write(fd, f"pid={os.getpid()} ts={time.time():.3f}\n".encode("utf-8"))
            self._fd = fd
            return True
        except FileExistsError:
            # Check if stale (> 30 min old with dead PID).
            try:
                content = self.lock_path.read_text(encoding="utf-8", errors="replace")
                age = time.time() - self.lock_path.stat().st_mtime
                pid = None
                for part in content.split():
                    if part.startswith("pid="):
                        pid = int(part[4:])
                if pid is not None and pid != os.getpid() and age > 1800:
                    self.lock_path.unlink(missing_ok=True)
                    return self.acquire()
            except OSError:
                pass
            return False
        except OSError:
            return False

    def release(self) -> None:
        if self._fd is not None:
            try:
                os.close(self._fd)
            except OSError:
                pass
            self._fd = None
        try:
            self.lock_path.unlink(missing_ok=True)
        except OSError:
            pass


class MiningTaskManager:
    """Deterministic local mining runner with authorization gates, safety stops, return, and verified chest deposit."""

    def __init__(
        self,
        memory: MemoryStore,
        ore_catalog: OreVeinCatalog | None,
        owner_players: tuple[str, ...],
        allow_xray_config: bool = False,
        sleep_fn=time.sleep,
        min_durability: int = 12,
        min_free_slots: int = 2,
    ):
        self.memory = memory
        self.ore_catalog = ore_catalog
        self.owner_players = owner_players
        self.allow_xray_config = allow_xray_config
        self._sleep = sleep_fn
        self.min_durability = min_durability
        self.min_free_slots = min_free_slots

        self._lock = threading.Lock()
        self._active_thread: threading.Thread | None = None
        self._active_run_id: int | None = None
        self._active_bridge: Any = None
        self._stop_event = threading.Event()
        self._stop_reason = ""
        self._file_lock = _MiningExecutionLock(self.memory.directory / "mining.lock")

        # On startup/restart, never blindly resume any previously running mining task.
        self.memory.mark_stale_running_mining_runs("restarted_needs_recheck")

    def is_running(self) -> bool:
        with self._lock:
            return self._active_thread is not None and self._active_thread.is_alive()

    def stop_active_run(self, bridge: Any | None = None, reason: str = "emergency_stop") -> dict[str, Any]:
        """Highest-priority emergency stop: cancels movement, digging, and active mining loop."""
        with self._lock:
            self._stop_reason = reason
            self._stop_event.set()
            b = bridge or self._active_bridge
            run_id = self._active_run_id
            t = self._active_thread

        if b is not None:
            try:
                b.move_stop()
            except Exception:
                pass
            try:
                b.block_stop()
            except Exception:
                pass

        if t is not None and t.is_alive() and threading.current_thread() is not t:
            t.join(timeout=2.5)

        if run_id is not None:
            self.memory.update_mining_run(
                run_id,
                status="cancelled",
                phase="cancelled",
                last_reason=reason,
                ended_at=datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            )
        return {"ok": True, "stopped": True, "run_id": run_id, "reason": reason}

    def start_run(
        self,
        bridge: Any,
        *,
        auth_id: int,
        vein_key: str = "",
        server_key: str = "default",
        wait_sec: int = 0,
        run_sync: bool = False,
    ) -> dict[str, Any]:
        """Validate owner authorization and launch deterministic mining loop."""
        if self.ore_catalog is None:
            return {"ok": False, "error": "ore_vein_catalog_not_loaded"}

        state = bridge.get_state()
        if not state.get("connected", True):
            return {"ok": False, "error": "bridge_disconnected"}
        if not state.get("actions_enabled", True):
            return {"ok": False, "error": "mcc_actions_disabled"}
        pos = state.get("position") or {}
        if "x" not in pos or "feet_y" not in pos or "z" not in pos:
            return {"ok": False, "error": "no_player_position"}
        dim = int(pos.get("dimension", 0))

        auth = self.memory.get_mining_authorization(int(auth_id))
        auth_ok, auth_err = validate_mining_authorization(auth, owner_players=self.owner_players, dimension=dim)
        if not auth_ok or auth is None:
            return {"ok": False, "error": auth_err}

        with self._lock:
            if self._active_thread is not None and self._active_thread.is_alive():
                return {"ok": False, "error": "mining_task_already_running", "run_id": self._active_run_id}
            if not self._file_lock.acquire():
                return {"ok": False, "error": "another_runtime_holds_mining_lock"}
            self._stop_event.clear()
            self._stop_reason = ""
            run = self.memory.create_mining_run(int(auth_id), server_key=server_key, dimension=dim)
            run_id = int(run["id"])
            self._active_run_id = run_id
            self._active_bridge = bridge

        if run_sync:
            self._execute_run(bridge, run_id, auth, vein_key=vein_key, server_key=server_key)
            return {"ok": True, "run": self.memory.get_mining_run(run_id)}

        t = threading.Thread(
            target=self._execute_run,
            args=(bridge, run_id, auth),
            kwargs={"vein_key": vein_key, "server_key": server_key},
            name=f"gtnh-mining-{run_id}",
            daemon=True,
        )
        with self._lock:
            self._active_thread = t
        t.start()

        if wait_sec > 0:
            t.join(timeout=min(30, int(wait_sec)))

        return {
            "ok": True,
            "run_id": run_id,
            "running": t.is_alive(),
            "run": self.memory.get_mining_run(run_id),
        }

    def get_status(self, run_id: int | None = None) -> dict[str, Any]:
        run = self.memory.get_mining_run(int(run_id)) if run_id is not None else None
        if run is None:
            runs = self.memory.list_mining_runs(limit=1)
            run = runs[0] if runs else None
        return {
            "ok": True,
            "running": self.is_running(),
            "active_run_id": self._active_run_id if self.is_running() else None,
            "run": run,
            "active_authorizations": self.memory.list_mining_authorizations(active_only=True),
            "mine_sites": self.memory.list_mine_sites(),
        }

    def _wait_move_safe(self, bridge: Any, expected_dim: int, max_sec: float = 15.0) -> tuple[bool, str]:
        st0 = bridge.get_state()
        start_hp = float(st0.get("health") or 20.0)
        p0 = st0.get("position") or {}
        last_xy = (float(p0.get("x") or 0.0), float(p0.get("z") or 0.0))
        stalled_since_hops: int | None = None
        deadline = time.monotonic() + max_sec
        while time.monotonic() < deadline:
            if self._stop_event.is_set():
                try:
                    bridge.move_stop()
                except Exception:
                    pass
                return False, f"cancelled:{self._stop_reason or 'stop'}"
            self._sleep(0.2)
            st = bridge.get_state()
            if st.get("connected") is False:
                return False, "disconnected"
            pos = st.get("position") or {}
            if pos.get("dimension") is not None and int(pos["dimension"]) != expected_dim:
                return False, "dimension_changed"
            hp = float(st.get("health") or 20.0)
            if hp < start_hp - 0.5:
                try:
                    bridge.move_stop()
                except Exception:
                    pass
                return False, f"aborted_damage(hp={hp})"
            mv = st.get("movement") or {}
            status = str(mv.get("status") or "Idle")
            if status != "Moving":
                return (status in ("Completed", "Idle")), status
            cur_xy = (float(pos.get("x") or last_xy[0]), float(pos.get("z") or last_xy[1]))
            moved_h = math.hypot(cur_xy[0] - last_xy[0], cur_xy[1] - last_xy[1])
            hops = int(mv.get("hops_completed") or 0)
            if moved_h >= 0.35:
                last_xy = cur_xy
                stalled_since_hops = None
            elif hops >= 4:
                if stalled_since_hops is None:
                    stalled_since_hops = hops
                elif hops - stalled_since_hops >= 3:
                    try:
                        bridge.move_stop()
                    except Exception:
                        pass
                    return False, f"move_stalled_hopping(hops={hops})"
        try:
            bridge.move_stop()
        except Exception:
            pass
        return False, "move_timeout"

    def _collect_nearby_drops(
        self,
        bridge: Any,
        expected_dim: int,
        center: tuple[float, float, float],
        *,
        max_dist: float = 6.5,
        max_items: int = 3,
        move_timeout: float = 4.5,
    ) -> int:
        """Walk directly onto nearby dropped item entities (exact tile first) to confirm pickup."""
        cx, cy, cz = center
        try:
            ents = bridge.get_entities(radius=max(8.0, max_dist + 2.0), kind="item").get("entities") or []
        except Exception:
            return 0
        candidates: list[tuple[float, dict[str, Any]]] = []
        for e in ents:
            try:
                d = math.sqrt((float(e["x"]) - cx) ** 2 + (float(e["y"]) - cy) ** 2 + (float(e["z"]) - cz) ** 2)
            except Exception:
                continue
            if d <= max_dist:
                candidates.append((d, e))
        candidates.sort(key=lambda pair: pair[0])

        visited_tiles: set[tuple[int, int, int]] = set()
        attempted = 0
        for _, drop in candidates:
            if attempted >= max_items or self._stop_event.is_set():
                break
            dx, dy, dz = int(math.floor(float(drop["x"]))), int(math.floor(float(drop["y"]))), int(math.floor(float(drop["z"])))
            tile = (dx, dy, dz)
            if tile in visited_tiles:
                continue
            visited_tiles.add(tile)
            attempted += 1
            mv = bridge.move_go(dx, dy, dz)
            if not mv.get("ok"):
                mv = bridge.move_approach(dx, dy, dz, radius=0)
            if mv.get("ok"):
                self._wait_move_safe(bridge, expected_dim, max_sec=move_timeout)
                self._sleep(0.25)
        return attempted

    def _mine_single_block(
        self,
        bridge: Any,
        target: tuple[int, int, int],
        tool: ToolAssessment,
        ident: OreBlockIdentification,
        expected_dim: int,
    ) -> dict[str, Any]:
        """Execute one deterministic block break with 4 separated checks: start, finish, block_changed, pickup."""
        tx, ty, tz = target
        dig_ms = estimate_dig_duration_ms(ident.harvest_level, tool.mining_speed, ident.is_small)
        bag_before = bridge.get_bag()

        # 1. Start (NEVER force=True)
        res = bridge.block_break(tx, ty, tz, duration_ms=dig_ms, slot=tool.slot, force=False)
        if not res.get("ok"):
            return {"ok": False, "stage": "start", "error": res.get("error", "block_break_rejected")}

        # 2. Finish digging (poll block_action state with safety checks)
        st0 = bridge.get_state()
        start_hp = float(st0.get("health") or 20.0)
        deadline = time.monotonic() + max(3.0, (dig_ms / 1000.0) + 3.0)
        finish_state = "TimedOut"
        while time.monotonic() < deadline:
            if self._stop_event.is_set():
                try:
                    bridge.block_stop()
                except Exception:
                    pass
                return {"ok": False, "stage": "cancelled", "error": f"cancelled:{self._stop_reason or 'stop'}"}
            self._sleep(0.2)
            st = bridge.get_state()
            if st.get("connected") is False:
                return {"ok": False, "stage": "disconnected", "error": "disconnected"}
            pos = st.get("position") or {}
            if pos.get("dimension") is not None and int(pos["dimension"]) != expected_dim:
                return {"ok": False, "stage": "dimension_changed", "error": "dimension_changed"}
            hp = float(st.get("health") or 20.0)
            if hp < start_hp - 0.5:
                try:
                    bridge.block_stop()
                except Exception:
                    pass
                return {"ok": False, "stage": "damage", "error": f"aborted_damage(hp={hp})"}

            ba = st.get("block_action") or {}
            bstate = str(ba.get("state") or "Idle")
            if bstate in ("Confirmed", "Cancelled", "TimedOut", "Failed", "Idle"):
                finish_state = bstate
                break

        # 3. Verify actual block state via world/at (never blindly retry on timeout!)
        after_blk = bridge.block_at(tx, ty, tz)
        if not after_blk.get("ok") or not after_blk.get("loaded"):
            return {"ok": False, "stage": "block_check", "error": "block_unloaded_after_dig"}
        still_present = int(after_blk.get("block_id") or 0) != 0
        if still_present:
            return {
                "ok": False,
                "stage": "block_unchanged",
                "error": f"block_still_present(finish_state={finish_state})",
                "block_changed": False,
            }

        # 4. Separate pickup confirmation: check bag delta, approach nearby dropped item if needed, re-check bag.
        self._sleep(0.35)
        bag_after = bridge.get_bag()
        delta = compute_bag_delta(bag_before, bag_after, tool_slot=tool.slot)

        if delta["total_added"] <= 0 and not self._stop_event.is_set():
            # Walk directly onto dropped item entities near the broken block (wider radius for hillside rolls).
            attempted = self._collect_nearby_drops(
                bridge,
                expected_dim,
                (tx + 0.5, ty + 0.5, tz + 0.5),
                max_dist=6.5,
                max_items=3,
                move_timeout=4.5,
            )
            if attempted > 0:
                self._sleep(0.25)
                bag_after = bridge.get_bag()
                delta = compute_bag_delta(bag_before, bag_after, tool_slot=tool.slot)

        if delta["total_added"] <= 0:
            return {
                "ok": True,
                "block_changed": True,
                "pickup_confirmed": False,
                "delta": delta,
                "reason": "block_broken_no_bag_gain(lost_or_picked_up_by_other_or_wrong_tool)",
            }

        return {
            "ok": True,
            "block_changed": True,
            "pickup_confirmed": True,
            "delta": delta,
            "reason": "mined_and_picked_up",
        }

    def _mine_obstacle_block(
        self,
        bridge: Any,
        target: tuple[int, int, int],
        block_name: str,
        tool: ToolAssessment,
        expected_dim: int,
    ) -> dict[str, Any]:
        """Break a single non-ore obstacle block (stone/dirt/cobble) safely with force=False."""
        tx, ty, tz = target
        dig_ms = estimate_obstacle_dig_ms(block_name, tool.mining_speed)
        res = bridge.block_break(tx, ty, tz, duration_ms=dig_ms, slot=tool.slot, force=False)
        if not res.get("ok"):
            return {"ok": False, "stage": "start", "error": res.get("error", "obstacle_break_rejected")}

        st0 = bridge.get_state()
        start_hp = float(st0.get("health") or 20.0)
        deadline = time.monotonic() + max(3.0, (dig_ms / 1000.0) + 3.0)
        finish_state = "TimedOut"
        while time.monotonic() < deadline:
            if self._stop_event.is_set():
                try:
                    bridge.block_stop()
                except Exception:
                    pass
                return {"ok": False, "stage": "cancelled", "error": f"cancelled:{self._stop_reason or 'stop'}"}
            self._sleep(0.2)
            st = bridge.get_state()
            if st.get("connected") is False:
                return {"ok": False, "stage": "disconnected", "error": "disconnected"}
            pos = st.get("position") or {}
            if pos.get("dimension") is not None and int(pos["dimension"]) != expected_dim:
                return {"ok": False, "stage": "dimension_changed", "error": "dimension_changed"}
            hp = float(st.get("health") or 20.0)
            if hp < start_hp - 0.5:
                try:
                    bridge.block_stop()
                except Exception:
                    pass
                return {"ok": False, "stage": "damage", "error": f"aborted_damage(hp={hp})"}

            ba = st.get("block_action") or {}
            bstate = str(ba.get("state") or "Idle")
            if bstate in ("Confirmed", "Cancelled", "TimedOut", "Failed", "Idle"):
                finish_state = bstate
                break

        after_blk = bridge.block_at(tx, ty, tz)
        if not after_blk.get("ok") or not after_blk.get("loaded"):
            return {"ok": False, "stage": "block_check", "error": "obstacle_unloaded_after_dig"}
        if int(after_blk.get("block_id") or 0) != 0:
            return {
                "ok": False,
                "stage": "block_unchanged",
                "error": f"obstacle_still_present(finish_state={finish_state})",
            }
        return {"ok": True, "block_changed": True, "reason": "obstacle_cleared"}

    def _deposit_harvest_to_designated_chest(
        self,
        bridge: Any,
        chest_spec: dict[str, Any] | None,
        harvest_budget: dict[tuple[str, int], int],
        expected_dim: int,
    ) -> dict[str, Any]:
        """Deposit ONLY newly harvested items into the explicitly authorized & verified normal chest."""
        if not chest_spec:
            return {"ok": False, "deposited": {}, "reason": "no_designated_chest_authorized"}
        if int(chest_spec.get("dimension", expected_dim)) != expected_dim:
            return {"ok": False, "deposited": {}, "reason": "designated_chest_other_dimension"}
        if not harvest_budget or sum(harvest_budget.values()) <= 0:
            return {"ok": True, "deposited": {}, "reason": "nothing_harvested_to_deposit"}

        cx, cy, cz = int(chest_spec["x"]), int(chest_spec["y"]), int(chest_spec["z"])
        st = bridge.get_state()
        pos = st.get("position") or {}
        if "x" in pos and "eye_y" in pos and "z" in pos:
            dist = math.sqrt((cx + 0.5 - float(pos["x"])) ** 2 + (cy + 0.5 - float(pos["eye_y"])) ** 2 + (cz + 0.5 - float(pos["z"])) ** 2)
            if dist > 3.8:
                mv = bridge.move_approach(cx, cy, cz, radius=2)
                if not mv.get("ok"):
                    mv = bridge.move_go(cx, cy, cz)
                if not mv.get("ok"):
                    return {"ok": False, "deposited": {}, "reason": f"cannot_reach_designated_chest:{mv.get('error')}"}
                ok_mv, mv_st = self._wait_move_safe(bridge, expected_dim, max_sec=20.0)
                if not ok_mv:
                    return {"ok": False, "deposited": {}, "reason": f"walk_to_chest_aborted:{mv_st}"}

        # Verify block identity at exact authorized chest coordinates (never auto-pick nearest chest!).
        blk = bridge.block_at(cx, cy, cz)
        if not blk.get("ok") or not blk.get("loaded"):
            return {"ok": False, "deposited": {}, "reason": "designated_chest_chunk_unloaded"}
        bname = str(blk.get("name") or "")
        if bname not in ALLOWED_DEPOSIT_CHEST_BLOCKS:
            return {"ok": False, "deposited": {}, "reason": f"wrong_block_at_designated_chest({bname})"}

        prev_c = bridge.get_container()
        prev_rev = int(prev_c.get("slot_revision", prev_c.get("revision", 0))) if prev_c.get("is_open") else 0
        opened = bridge.chest_open(cx, cy, cz)
        if not opened.get("ok"):
            return {"ok": False, "deposited": {}, "reason": f"chest_open_failed:{opened.get('error')}"}

        open_snap = None
        for _ in range(15):
            self._sleep(0.2)
            cur = bridge.get_container()
            cur_rev = int(cur.get("slot_revision", cur.get("revision", 0)))
            if cur.get("is_open") and cur_rev > prev_rev and int(cur.get("total_slots") or 0) > 0:
                open_snap = cur
                break
        if open_snap is None:
            return {"ok": False, "deposited": {}, "reason": "designated_chest_open_timeout"}

        deposited_counts: dict[str, int] = {}
        remaining_budget = dict(harvest_budget)
        failure_reason = ""
        try:
            # Transfer ONLY items present in remaining_budget (never touch pre-existing valuable tools/items).
            for _ in range(36):
                if self._stop_event.is_set():
                    failure_reason = f"cancelled:{self._stop_reason}"
                    break
                cur = bridge.get_container()
                if not cur.get("is_open"):
                    failure_reason = "container_closed_during_deposit"
                    break
                target_pslot = None
                target_key = None
                for ps in cur.get("player_slots") or []:
                    reg = str(ps.get("registry_name") or f"id:{ps.get('id')}")
                    dmg = int(ps.get("damage") or 0)
                    cnt = int(ps.get("count") or 0)
                    key = (reg, dmg)
                    if remaining_budget.get(key, 0) > 0 and cnt > 0 and cnt <= remaining_budget[key]:
                        target_pslot = int(ps["player_slot"])
                        target_key = key
                        break
                if target_pslot is None or target_key is None:
                    break
                put_res = shift_put_player_slot_verified(bridge, target_pslot, sleep_fn=self._sleep)
                if not put_res.get("ok"):
                    failure_reason = str(put_res.get("error") or "deposit_failed")
                    break
                qty = int(put_res["deposited"])
                remaining_budget[target_key] = max(0, remaining_budget[target_key] - qty)
                lbl = str(put_res.get("label") or target_key[0])
                deposited_counts[lbl] = deposited_counts.get(lbl, 0) + qty
        finally:
            try:
                bridge.chest_close()
            except Exception:
                pass

        unloaded_left = sum(v for v in remaining_budget.values() if v > 0)
        if failure_reason:
            return {"ok": False, "deposited": deposited_counts, "reason": failure_reason, "remaining_unloaded": unloaded_left}
        if unloaded_left > 0:
            return {"ok": False, "deposited": deposited_counts, "reason": "partial_deposit_mixed_stack_kept_in_bag", "remaining_unloaded": unloaded_left}
        return {"ok": True, "deposited": deposited_counts, "reason": "deposited_verified"}

    def _execute_run(
        self,
        bridge: Any,
        run_id: int,
        auth: dict[str, Any],
        *,
        vein_key: str = "",
        server_key: str = "default",
    ) -> None:
        blocks_broken = 0
        blocks_without_pickup = 0
        harvest_total = 0
        harvest_by_label: dict[str, int] = {}
        harvest_budget: dict[tuple[str, int], int] = {}
        waypoints: list[dict[str, int]] = []
        safe_stands_seen: list[dict[str, int]] = []
        hazards_seen: list[dict[str, Any]] = []
        observed_ys: list[int] = []
        deposited: dict[str, int] = {}
        unloaded_reason = ""
        final_status = "completed"
        last_reason = "completed"

        expected_dim = int(auth["dimension"])
        max_blocks = int(auth["max_blocks"])
        max_harvest = int(auth["max_harvest"])
        deadline = time.monotonic() + int(auth["time_limit_sec"])
        entrance: dict[str, int] | None = None

        try:
            st0 = bridge.get_state()
            p0 = st0.get("position") or {}
            entrance = {
                "x": math.floor(float(p0["x"])),
                "y": math.floor(float(p0["feet_y"])),
                "z": math.floor(float(p0["z"])),
            }
            waypoints.append(entrance)
            self.memory.update_mining_run(run_id, phase="mining", waypoints=waypoints)
            skipped_targets: set[tuple[int, int, int]] = set()

            while not self._stop_event.is_set():
                if time.monotonic() >= deadline:
                    last_reason = "time_limit_reached"
                    break
                if blocks_broken >= max_blocks:
                    last_reason = "max_blocks_reached"
                    break
                if harvest_total >= max_harvest:
                    last_reason = "max_harvest_reached"
                    break

                # Re-validate authorization expiry & dimension every step.
                st = bridge.get_state()
                if st.get("connected") is False:
                    final_status = "paused_recheck"
                    last_reason = "disconnected_during_mining"
                    break
                pos = st.get("position") or {}
                cur_dim = int(pos.get("dimension", expected_dim))
                if cur_dim != expected_dim:
                    final_status = "paused_recheck"
                    last_reason = f"dimension_changed({expected_dim}->{cur_dim})"
                    break

                auth_ok, auth_err = validate_mining_authorization(
                    self.memory.get_mining_authorization(int(auth["id"])),
                    owner_players=self.owner_players,
                    dimension=cur_dim,
                )
                if not auth_ok:
                    final_status = "stopped_safety"
                    last_reason = auth_err
                    break

                # Run deterministic dry-run scan for the next safe ore block within authorized bounds.
                can_dig_obstacles = "dig_obstacles" in (auth.get("allowed_actions") or [])
                plan = plan_mining_dry_run(
                    bridge,
                    self.memory,
                    self.ore_catalog,
                    owner_players=self.owner_players,
                    radius=8,
                    auth_id=int(auth["id"]),
                    allow_xray_config=self.allow_xray_config,
                    allow_xray_request=True if can_dig_obstacles else False,
                    allow_dig_obstacles=can_dig_obstacles,
                    min_durability=self.min_durability,
                    min_free_slots=self.min_free_slots,
                )

                env_blockers = [b for b in (plan.get("blockers") or []) if b != "no_mineable_visible_ore_candidates"]
                if env_blockers:
                    hazards_seen.append({"ts": time.time(), "reasons": env_blockers})
                    final_status = "retreated_safety"
                    last_reason = f"safety_retreat:{','.join(env_blockers)}"
                    break

                cands = [
                    c for c in (plan.get("candidates") or [])
                    if (int(c["x"]), int(c["y"]), int(c["z"])) not in skipped_targets
                ]
                if not cands:
                    last_reason = "no_more_safe_visible_ores"
                    break

                chosen = cands[0]
                target = (int(chosen["x"]), int(chosen["y"]), int(chosen["z"]))
                stand = chosen["best_stand"]
                tool_dict = chosen["selected_tool"]
                tool = ToolAssessment(
                    slot=int(tool_dict["slot"]),
                    registry_name=str(tool_dict["registry_name"]),
                    damage=int(tool_dict["damage"]),
                    label=str(tool_dict["label"]),
                    usable=True,
                    tool_class=str(tool_dict["tool_class"]),
                    is_aoe=False,
                    harvest_level=tool_dict["harvest_level"],
                    remaining_durability=tool_dict["remaining_durability"],
                    max_durability=tool_dict["max_durability"],
                    mining_speed=tool_dict["mining_speed"],
                    silk_touch=bool(tool_dict["silk_touch"]),
                    fortune_level=int(tool_dict["fortune_level"]),
                    reason=str(tool_dict["reason"]),
                )
                ore_d = chosen["ore"]
                ident = OreBlockIdentification(
                    is_ore=True,
                    known=True,
                    kind=str(ore_d["kind"]),
                    block_name=str(ore_d["block_name"]),
                    metadata=int(ore_d["metadata"]),
                    material_key=ore_d.get("material_key"),
                    material_id=ore_d.get("material_id"),
                    zh_name=ore_d.get("zh_name"),
                    stone_type=ore_d.get("stone_type"),
                    stone_zh=ore_d.get("stone_zh"),
                    is_small=bool(ore_d.get("is_small")),
                    is_natural=bool(ore_d.get("is_natural")),
                    counts_as_vein_evidence=bool(ore_d.get("counts_as_vein_evidence")),
                    harvest_level=ore_d.get("harvest_level"),
                    harvest_tool=ore_d.get("harvest_tool"),
                )

                # Walk to safe stand if needed (step-by-step with Baritone obstacle clearing when authorized).
                cur_feet = (math.floor(float(pos["x"])), math.floor(float(pos["feet_y"])), math.floor(float(pos["z"])))
                stand_xyz = (int(stand["x"]), int(stand["y"]), int(stand["z"]))
                path_steps = chosen.get("path_steps") or []
                if cur_feet != stand_xyz:
                    if can_dig_obstacles and path_steps:
                        abort_walk = False
                        for pstep in path_steps:
                            if self._stop_event.is_set() or time.monotonic() >= deadline:
                                abort_walk = True
                                last_reason = f"cancelled:{self._stop_reason or 'time_limit'}"
                                break
                            # Break any solid obstacle blocks required for this single step first.
                            for bpos in pstep.get("break_blocks") or []:
                                if blocks_broken >= max_blocks:
                                    abort_walk = True
                                    last_reason = "max_blocks_reached_during_dig_path"
                                    break
                                bx_o, by_o, bz_o = int(bpos["x"]), int(bpos["y"]), int(bpos["z"])
                                if not _coord_in_bounds(bx_o, by_o, bz_o, auth["bounds"]):
                                    abort_walk = True
                                    final_status = "stopped_safety"
                                    last_reason = "obstacle_outside_authorized_bounds"
                                    break
                                oblk_now = bridge.block_at(bx_o, by_o, bz_o)
                                if not oblk_now.get("ok") or not oblk_now.get("loaded"):
                                    abort_walk = True
                                    last_reason = "obstacle_chunk_unloaded"
                                    break
                                if _is_transparent(oblk_now):
                                    continue
                                oname = str(oblk_now.get("name") or "")
                                if is_protected_block(oname):
                                    abort_walk = True
                                    final_status = "stopped_safety"
                                    last_reason = f"obstacle_protected({oname})"
                                    break
                                ob_res = self._mine_obstacle_block(bridge, (bx_o, by_o, bz_o), oname, tool, expected_dim)
                                if not ob_res.get("ok"):
                                    err = str(ob_res.get("error") or "obstacle_break_failed")
                                    if err.startswith(("out_of_reach(", "refused_block_under_feet")):
                                        skipped_targets.add(target)
                                        abort_walk = True
                                        last_reason = f"skipped_obstacle_unreachable:{err}"
                                        break
                                    abort_walk = True
                                    if err.startswith("cancelled:"):
                                        final_status = "cancelled"
                                    elif ob_res.get("stage") in ("disconnected", "dimension_changed"):
                                        final_status = "paused_recheck"
                                    elif ob_res.get("stage") == "damage":
                                        final_status = "retreated_safety"
                                    else:
                                        final_status = "stopped_error"
                                    last_reason = err
                                    break
                                blocks_broken += 1
                                self.memory.update_mining_run(
                                    run_id,
                                    blocks_broken=blocks_broken,
                                    last_reason=f"cleared_obstacle:{oname}",
                                )
                            if abort_walk:
                                break

                            sx_s, sy_s, sz_s = int(pstep["x"]), int(pstep["y"]), int(pstep["z"])
                            mv = bridge.move_to(sx_s, sy_s, sz_s)
                            if not mv.get("ok"):
                                mv = bridge.move_go(sx_s, sy_s, sz_s)
                            if not mv.get("ok"):
                                abort_walk = True
                                last_reason = f"move_step_failed:{mv.get('error')}"
                                break
                            ok_mv, mv_st = self._wait_move_safe(bridge, expected_dim, max_sec=8.0)
                            if not ok_mv:
                                if mv_st.startswith("move_stalled_hopping"):
                                    skipped_targets.add(target)
                                    abort_walk = True
                                    last_reason = f"skipped_stalled:{mv_st}"
                                    break
                                abort_walk = True
                                final_status = "cancelled" if mv_st.startswith("cancelled:") else "retreated_safety"
                                last_reason = f"move_step_aborted:{mv_st}"
                                break
                            wp = {"x": sx_s, "y": sy_s, "z": sz_s}
                            if waypoints[-1] != wp:
                                waypoints.append(wp)
                            if wp not in safe_stands_seen:
                                safe_stands_seen.append(wp)
                        if abort_walk:
                            if target in skipped_targets:
                                continue
                            break
                    else:
                        mv = bridge.move_to(stand_xyz[0], stand_xyz[1], stand_xyz[2])
                        if not mv.get("ok"):
                            mv = bridge.move_go(stand_xyz[0], stand_xyz[1], stand_xyz[2])
                        if not mv.get("ok"):
                            last_reason = f"move_to_stand_failed:{mv.get('error')}"
                            break
                        ok_mv, mv_st = self._wait_move_safe(bridge, expected_dim, max_sec=12.0)
                        if not ok_mv:
                            if mv_st.startswith("move_stalled_hopping"):
                                skipped_targets.add(target)
                                last_reason = f"skipped_stalled:{mv_st}"
                                continue
                            final_status = "cancelled" if mv_st.startswith("cancelled:") else "retreated_safety"
                            last_reason = f"move_aborted:{mv_st}"
                            break
                        wp = {"x": stand_xyz[0], "y": stand_xyz[1], "z": stand_xyz[2]}
                        if waypoints[-1] != wp:
                            waypoints.append(wp)
                        if wp not in safe_stands_seen:
                            safe_stands_seen.append(wp)

                if blocks_broken >= max_blocks:
                    last_reason = "max_blocks_reached"
                    break

                # Re-verify block identity & bounds right before breaking.
                blk_now = bridge.block_at(target[0], target[1], target[2])
                if not blk_now.get("ok") or not blk_now.get("loaded") or str(blk_now.get("name")) != ident.block_name:
                    continue

                mine_res = self._mine_single_block(bridge, target, tool, ident, expected_dim)
                if not mine_res.get("ok"):
                    err = str(mine_res.get("error") or "mine_failed")
                    if err.startswith(("out_of_reach(", "refused_block_under_feet")):
                        skipped_targets.add(target)
                        last_reason = f"skipped_unreachable:{err}"
                        continue
                    if err.startswith("cancelled:"):
                        final_status = "cancelled"
                    elif mine_res.get("stage") in ("disconnected", "dimension_changed"):
                        final_status = "paused_recheck"
                    elif mine_res.get("stage") == "damage":
                        final_status = "retreated_safety"
                    else:
                        final_status = "stopped_error"
                    last_reason = err
                    break

                blocks_broken += 1
                if ident.counts_as_vein_evidence:
                    observed_ys.append(target[1])

                if mine_res.get("pickup_confirmed"):
                    for g in mine_res["delta"]["gains"]:
                        qty = int(g["added"])
                        harvest_total += qty
                        lbl = str(g["label"])
                        harvest_by_label[lbl] = harvest_by_label.get(lbl, 0) + qty
                        bkey = (str(g["registry_name"]), int(g["damage"]))
                        harvest_budget[bkey] = harvest_budget.get(bkey, 0) + qty
                else:
                    blocks_without_pickup += 1

                self.memory.update_mining_run(
                    run_id,
                    blocks_broken=blocks_broken,
                    blocks_without_pickup=blocks_without_pickup,
                    harvest_total=harvest_total,
                    harvest=harvest_by_label,
                    waypoints=waypoints,
                    hazards=hazards_seen,
                    last_reason=str(mine_res.get("reason") or ""),
                )

            if self._stop_event.is_set():
                final_status = "cancelled"
                last_reason = f"cancelled:{self._stop_reason or 'stop'}"
            elif final_status not in ("paused_recheck", "cancelled"):
                # Final local sweep for any rolled/missed ore drops before leaving the mine site.
                if not self._stop_event.is_set():
                    try:
                        st_sw = bridge.get_state()
                        p_sw = st_sw.get("position") or {}
                        if st_sw.get("connected", True) and int(p_sw.get("dimension", expected_dim)) == expected_dim:
                            bag_before_sweep = bridge.get_bag()
                            swept = self._collect_nearby_drops(
                                bridge,
                                expected_dim,
                                (
                                    float(p_sw.get("x", 0.0)),
                                    float(p_sw.get("feet_y", 0.0)) + 0.5,
                                    float(p_sw.get("z", 0.0)),
                                ),
                                max_dist=8.0,
                                max_items=6,
                                move_timeout=4.0,
                            )
                            if swept > 0:
                                bag_after_sweep = bridge.get_bag()
                                sweep_delta = compute_bag_delta(bag_before_sweep, bag_after_sweep)
                                if sweep_delta["total_added"] > 0:
                                    for g in sweep_delta["gains"]:
                                        qty = int(g["added"])
                                        harvest_total += qty
                                        lbl = str(g["label"])
                                        harvest_by_label[lbl] = harvest_by_label.get(lbl, 0) + qty
                                        bkey = (str(g["registry_name"]), int(g["damage"]))
                                        harvest_budget[bkey] = harvest_budget.get(bkey, 0) + qty
                    except Exception:
                        pass

                # Return along entrance / waypoints and deposit to designated chest if authorized.
                self.memory.update_mining_run(run_id, phase="returning", last_reason=last_reason)
                if entrance is not None and not self._stop_event.is_set():
                    st_ret = bridge.get_state()
                    p_ret = st_ret.get("position") or {}
                    if st_ret.get("connected", True) and int(p_ret.get("dimension", expected_dim)) == expected_dim:
                        dist_ent = math.sqrt(
                            (entrance["x"] - float(p_ret.get("x", entrance["x"]))) ** 2
                            + (entrance["y"] - float(p_ret.get("feet_y", entrance["y"]))) ** 2
                            + (entrance["z"] - float(p_ret.get("z", entrance["z"]))) ** 2
                        )
                        if dist_ent > 1.8:
                            mv_ret = bridge.move_go(entrance["x"], entrance["y"], entrance["z"])
                            if mv_ret.get("ok"):
                                self._wait_move_safe(bridge, expected_dim, max_sec=20.0)

                if not self._stop_event.is_set() and harvest_total > 0:
                    self.memory.update_mining_run(run_id, phase="depositing")
                    dep = self._deposit_harvest_to_designated_chest(
                        bridge,
                        auth.get("deposit_chest"),
                        harvest_budget,
                        expected_dim,
                    )
                    deposited = dep.get("deposited") or {}
                    if not dep.get("ok"):
                        unloaded_reason = str(dep.get("reason") or "unloaded_in_bag")
                        if final_status == "completed":
                            final_status = "returned_unloaded"

        except (BridgeError, OSError, KeyError, ValueError, TypeError) as exc:
            final_status = "paused_recheck" if isinstance(exc, BridgeError) else "stopped_error"
            last_reason = f"exception:{exc}"
        finally:
            ended_utc = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
            self.memory.update_mining_run(
                run_id,
                status=final_status,
                phase="ended",
                blocks_broken=blocks_broken,
                blocks_without_pickup=blocks_without_pickup,
                harvest_total=harvest_total,
                harvest=harvest_by_label,
                waypoints=waypoints,
                hazards=hazards_seen,
                deposited=deposited,
                unloaded_reason=unloaded_reason,
                last_reason=last_reason,
                ended_at=ended_utc,
            )
            # Persist observed mine site facts (strictly keeping observed Y separate from guessed VP/GT Y).
            try:
                obs_y = None
                for oy in observed_ys:
                    obs_y = oy
                    self.memory.save_mine_site(
                        server_key=server_key,
                        dimension=expected_dim,
                        zone_name=str(auth.get("zone_name") or f"auth_{auth['id']}"),
                        vein_key=vein_key,
                        entrance=entrance,
                        observed_y=oy,
                        waypoints=waypoints,
                        safe_stands=safe_stands_seen,
                        hazards=hazards_seen,
                    )
                self.memory.save_mine_site(
                    server_key=server_key,
                    dimension=expected_dim,
                    zone_name=str(auth.get("zone_name") or f"auth_{auth['id']}"),
                    vein_key=vein_key,
                    entrance=entrance,
                    observed_y=obs_y,
                    waypoints=waypoints,
                    safe_stands=safe_stands_seen,
                    hazards=hazards_seen,
                    harvest_delta=harvest_by_label,
                    notes=f"最近一次任务 #{run_id} ({final_status}): {last_reason}",
                )
            except Exception:
                pass
            self._file_lock.release()
