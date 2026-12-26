"""Controlled Baritone-style 3D A* pathfinder with optional costed obstacle breaking.

Design goals:
- Reuse the exact same safety rules as brain/mining.py (no lava/water/fire leaks,
  no falling sand/gravel ceilings, no protected/artificial blocks, no unbreakable blocks).
- Heavily prefer open air/tunnel steps over breaking blocks (weighted break cost).
- Never dig >1 block down drops or bridge over air (walk/step-up/step-down only).
- Enforce authorization bounds and max_breaks budget strictly inside the planner.
"""

from __future__ import annotations

import heapq
import math
from dataclasses import dataclass
from typing import Any, Callable

CARDINAL_DIRS: tuple[tuple[int, int], ...] = (
    (1, 0),
    (-1, 0),
    (0, 1),
    (0, -1),
)

FACE_OFFSETS: tuple[tuple[int, int, int], ...] = (
    (0, -1, 0),
    (0, 1, 0),
    (0, 0, -1),
    (0, 0, 1),
    (-1, 0, 0),
    (1, 0, 0),
)

UNBREAKABLE_BLOCKS = frozenset({
    "minecraft:bedrock",
    "minecraft:portal",
    "minecraft:end_portal",
    "minecraft:end_portal_frame",
    "minecraft:command_block",
    "minecraft:obsidian",
})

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

SOFT_DIG_BLOCKS = frozenset({
    "minecraft:dirt",
    "minecraft:grass",
    "minecraft:podzol",
    "minecraft:mycelium",
    "minecraft:farmland",
    "minecraft:clay",
    "minecraft:snow",
})

# Default movement costs modeled after Baritone's ActionCosts concepts.
WALK_COST = 1.0
STEP_UP_COST = 1.5
STEP_DOWN_COST = 1.2
BREAK_PENALTY_HARD = 6.5   # Stone / ores / granite
BREAK_PENALTY_SOFT = 3.0   # Dirt / grass / clay


@dataclass(frozen=True)
class PathStep:
    """Single step from previous node to (x, y, z) after breaking any prerequisite obstacle blocks."""

    x: int
    y: int
    z: int
    break_blocks: tuple[tuple[int, int, int], ...] = ()
    step_cost: float = WALK_COST

    def to_dict(self) -> dict[str, Any]:
        return {
            "x": self.x,
            "y": self.y,
            "z": self.z,
            "break_blocks": [{"x": bx, "y": by, "z": bz} for (bx, by, bz) in self.break_blocks],
            "step_cost": round(self.step_cost, 2),
        }


@dataclass(frozen=True)
class BaritonePathResult:
    ok: bool
    reason: str
    start: tuple[int, int, int]
    goal: tuple[int, int, int]
    steps: tuple[PathStep, ...] = ()
    total_cost: float = 0.0
    total_breaks: int = 0

    @property
    def all_break_blocks(self) -> tuple[tuple[int, int, int], ...]:
        seen: set[tuple[int, int, int]] = set()
        out: list[tuple[int, int, int]] = []
        for s in self.steps:
            for b in s.break_blocks:
                if b not in seen:
                    seen.add(b)
                    out.append(b)
        return tuple(out)

    def to_dict(self) -> dict[str, Any]:
        return {
            "ok": self.ok,
            "reason": self.reason,
            "start": {"x": self.start[0], "y": self.start[1], "z": self.start[2]},
            "goal": {"x": self.goal[0], "y": self.goal[1], "z": self.goal[2]},
            "step_count": len(self.steps),
            "total_cost": round(self.total_cost, 2),
            "total_breaks": self.total_breaks,
            "steps": [s.to_dict() for s in self.steps],
        }


def _block_name(blk: dict[str, Any] | None) -> str:
    if not blk:
        return "minecraft:air"
    return str(blk.get("name") or "minecraft:air")


def _in_bounds(pos: tuple[int, int, int], bounds: dict[str, Any] | None) -> bool:
    if bounds is None:
        return True
    x, y, z = pos
    return (
        int(bounds["min_x"]) <= x <= int(bounds["max_x"])
        and int(bounds["min_y"]) <= y <= int(bounds["max_y"])
        and int(bounds["min_z"]) <= z <= int(bounds["max_z"])
    )


def estimate_obstacle_dig_ms(block_name: str, mining_speed: float | None = None) -> int:
    """Conservative dig duration (ms) for non-ore obstacle blocks (stone/dirt/cobble/etc.)."""
    low = (block_name or "").lower()
    if low in SOFT_DIG_BLOCKS:
        # Dirt/grass/clay: fast even with pickaxe/hand
        hardness = 0.6
        speed = max(1.0, float(mining_speed or 2.0) * 0.5)
    elif "deepslate" in low or "obsidian" in low or "granite" in low:
        hardness = 3.0
        speed = max(2.0, float(mining_speed or 4.0))
    else:
        # Vanilla stone / cobble / netherrack / sandstone
        hardness = 1.5
        speed = max(2.0, float(mining_speed or 4.0))
    raw_ms = int((hardness * 1.5 / speed) * 1000.0 * 1.5) + 350
    return max(600, min(6000, raw_ms))


def is_block_safe_to_break_as_obstacle(
    pos: tuple[int, int, int],
    block_map: dict[tuple[int, int, int], dict[str, Any]],
    *,
    is_transparent_fn: Callable[[dict[str, Any] | None], bool],
    is_protected_fn: Callable[[str | None], bool],
    bounds: dict[str, Any] | None = None,
    avoid_coords: frozenset[tuple[int, int, int]] = frozenset(),
) -> tuple[bool, float, str]:
    """Check if a solid block can be safely broken as a path obstacle.

    Returns (ok, break_cost, reason).
    """
    if pos in avoid_coords:
        return False, 0.0, "avoid_target_coord"
    blk = block_map.get(pos)
    if is_transparent_fn(blk):
        return True, 0.0, "already_passable"
    if not _in_bounds(pos, bounds):
        return False, 0.0, "outside_authorized_bounds"

    name = _block_name(blk)
    if name in UNBREAKABLE_BLOCKS:
        return False, 0.0, f"unbreakable({name})"
    if name in FLUID_OR_LAVA_BLOCKS:
        return False, 0.0, f"fluid({name})"
    if name in FALLING_BLOCKS:
        return False, 0.0, f"falling_block({name})"
    if is_protected_fn(name):
        return False, 0.0, f"protected({name})"

    x, y, z = pos
    # Do not collapse sand/gravel/fluids/protected props from directly above.
    above = block_map.get((x, y + 1, z))
    above_name = _block_name(above)
    if above_name in FALLING_BLOCKS:
        return False, 0.0, f"falling_above({above_name})"
    if above_name in FLUID_OR_LAVA_BLOCKS:
        return False, 0.0, f"fluid_above({above_name})"
    if above_name != "minecraft:air" and is_protected_fn(above_name):
        return False, 0.0, f"protected_above({above_name})"

    # Do not open lava/fire/water leaks from any adjacent face.
    for dx, dy, dz in FACE_OFFSETS:
        nb = block_map.get((x + dx, y + dy, z + dz))
        nb_name = _block_name(nb)
        if nb_name in LAVA_BLOCKS:
            return False, 0.0, f"adjacent_lava({nb_name})"
        if nb_name in FLUID_OR_LAVA_BLOCKS:
            return False, 0.0, f"adjacent_fluid({nb_name})"

    cost = BREAK_PENALTY_SOFT if name in SOFT_DIG_BLOCKS else BREAK_PENALTY_HARD
    return True, cost, "ok"


def _heuristic(a: tuple[int, int, int], b: tuple[int, int, int]) -> float:
    return float(abs(a[0] - b[0]) + abs(a[1] - b[1]) + abs(a[2] - b[2]))


def _is_solid_floor_at(
    pos: tuple[int, int, int],
    block_map: dict[tuple[int, int, int], dict[str, Any]],
    is_transparent_fn: Callable[[dict[str, Any] | None], bool],
) -> bool:
    blk = block_map.get(pos)
    if blk is None or is_transparent_fn(blk):
        return False
    name = _block_name(blk)
    if name in FLUID_OR_LAVA_BLOCKS or name in LAVA_BLOCKS:
        return False
    return True


def find_baritone_path(
    start: tuple[int, int, int],
    goal: tuple[int, int, int],
    block_map: dict[tuple[int, int, int], dict[str, Any]],
    *,
    is_transparent_fn: Callable[[dict[str, Any] | None], bool],
    is_protected_fn: Callable[[str | None], bool],
    allow_break: bool = False,
    bounds: dict[str, Any] | None = None,
    max_breaks: int = 8,
    max_expansions: int = 1200,
    avoid_coords: frozenset[tuple[int, int, int]] = frozenset(),
    valid_bounds_coords: tuple[int, int, int, int, int, int] | None = None,
) -> BaritonePathResult:
    """Find a minimum-cost safe path from start feet to goal feet.

    When allow_break=False, only open/passable walk, step-up (+1), and step-down (-1) moves are used.
    When allow_break=True, solid non-protected safe blocks inside `bounds` may be broken at high cost.
    """
    if start == goal:
        return BaritonePathResult(ok=True, reason="already_at_goal", start=start, goal=goal)

    if valid_bounds_coords is None:
        pad = 6
        x0 = min(start[0], goal[0]) - pad
        x1 = max(start[0], goal[0]) + pad
        y0 = max(0, min(start[1], goal[1]) - pad)
        y1 = min(255, max(start[1], goal[1]) + pad)
        z0 = min(start[2], goal[2]) - pad
        z1 = max(start[2], goal[2]) + pad
        valid_bounds_coords = (x0, x1, y0, y1, z0, z1)

    vx0, vx1, vy0, vy1, vz0, vz1 = valid_bounds_coords
    effective_max_breaks = max(0, int(max_breaks)) if allow_break else 0

    # Priority queue items: (f_score, g_score, node, breaks_used)
    open_heap: list[tuple[float, float, tuple[int, int, int], int]] = []
    heapq.heappush(open_heap, (_heuristic(start, goal), 0.0, start, 0))

    best_g: dict[tuple[int, int, int], float] = {start: 0.0}
    came_from: dict[tuple[int, int, int], tuple[tuple[int, int, int], PathStep]] = {}
    expansions = 0

    while open_heap and expansions < max_expansions:
        _, g, cur, breaks_used = heapq.heappop(open_heap)
        if g > best_g.get(cur, float("inf")) + 1e-6:
            continue
        if cur == goal:
            steps: list[PathStep] = []
            node = cur
            total_b = 0
            while node != start:
                prev, st = came_from[node]
                steps.append(st)
                total_b += len(st.break_blocks)
                node = prev
            steps.reverse()
            return BaritonePathResult(
                ok=True,
                reason="path_found_with_breaks" if total_b > 0 else "path_found_open",
                start=start,
                goal=goal,
                steps=tuple(steps),
                total_cost=g,
                total_breaks=total_b,
            )

        expansions += 1
        cx, cy, cz = cur

        for dx, dz in CARDINAL_DIRS:
            nx, nz = cx + dx, cz + dz
            if not (vx0 <= nx <= vx1 and vz0 <= nz <= vz1):
                continue

            # Three possible vertical moves: flat (dy=0), step up (dy=+1), step down (dy=-1).
            for dy in (0, 1, -1):
                ny = cy + dy
                if not (vy0 <= ny <= vy1):
                    continue
                nxt = (nx, ny, nz)

                # Must have solid floor under destination (never fall >1 or bridge).
                if not _is_solid_floor_at((nx, ny - 1, nz), block_map, is_transparent_fn):
                    continue

                # Avoid standing in fluids/lava.
                feet_name = _block_name(block_map.get((nx, ny, nz)))
                head_name = _block_name(block_map.get((nx, ny + 1, nz)))
                if feet_name in FLUID_OR_LAVA_BLOCKS or head_name in FLUID_OR_LAVA_BLOCKS:
                    continue

                # Determine required clearance blocks for this move.
                if dy == 0:
                    req = [(nx, ny, nz), (nx, ny + 1, nz)]
                    base_cost = WALK_COST
                elif dy == 1:
                    req = [(cx, cy + 2, cz), (nx, ny, nz), (nx, ny + 1, nz)]
                    base_cost = STEP_UP_COST
                else:
                    req = [(nx, cy + 1, nz), (nx, ny, nz), (nx, ny + 1, nz)]
                    base_cost = STEP_DOWN_COST

                # Deduplicate while preserving break order (head first for safety, then feet).
                seen_req: set[tuple[int, int, int]] = set()
                to_break: list[tuple[int, int, int]] = []
                blocked = False
                break_cost_sum = 0.0

                for rpos in req:
                    if rpos in seen_req:
                        continue
                    seen_req.add(rpos)
                    rblk = block_map.get(rpos)
                    if is_transparent_fn(rblk):
                        continue
                    if not allow_break:
                        blocked = True
                        break
                    # Never break directly beneath current player position (covered by req already)
                    ok_b, bcost, _ = is_block_safe_to_break_as_obstacle(
                        rpos,
                        block_map,
                        is_transparent_fn=is_transparent_fn,
                        is_protected_fn=is_protected_fn,
                        bounds=bounds,
                        avoid_coords=avoid_coords,
                    )
                    if not ok_b:
                        blocked = True
                        break
                    to_break.append(rpos)
                    break_cost_sum += bcost

                if blocked:
                    continue

                new_breaks = breaks_used + len(to_break)
                if new_breaks > effective_max_breaks:
                    continue

                step_cost = base_cost + break_cost_sum
                new_g = g + step_cost
                if new_g + 1e-6 < best_g.get(nxt, float("inf")):
                    best_g[nxt] = new_g
                    came_from[nxt] = (
                        cur,
                        PathStep(
                            x=nx,
                            y=ny,
                            z=nz,
                            break_blocks=tuple(to_break),
                            step_cost=step_cost,
                        ),
                    )
                    f = new_g + _heuristic(nxt, goal)
                    heapq.heappush(open_heap, (f, new_g, nxt, new_breaks))

    return BaritonePathResult(
        ok=False,
        reason="max_expansions_reached" if expansions >= max_expansions else ("no_safe_dig_path" if allow_break else "no_safe_open_path"),
        start=start,
        goal=goal,
    )
