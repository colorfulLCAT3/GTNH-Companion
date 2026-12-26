"""Offline unit tests for Baritone-style controlled dig-through A* pathfinding and mining integration."""

from __future__ import annotations

import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from brain import mining
from brain.baritone_path import find_baritone_path
from brain.memory import MemoryStore
from brain.test_mining import SimulatedMiningBridge, make_synthetic_ore_catalog


def _make_tunnel(x0: int, x1: int, z0: int, z1: int, y_floor: int = 39) -> dict[tuple[int, int, int], dict[str, Any]]:
    """Create a realistic 2-block-high stone mine tunnel (solid floor at y_floor, solid ceiling at y_floor+3)."""
    out: dict[tuple[int, int, int], dict[str, Any]] = {}
    for x in range(x0, x1 + 1):
        for z in range(z0, z1 + 1):
            out[(x, y_floor, z)] = {"x": x, "y": y_floor, "z": z, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
            out[(x, y_floor + 3, z)] = {"x": x, "y": y_floor + 3, "z": z, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
    return out


class BaritonePathTests(unittest.TestCase):
    def test_prefers_open_detour_over_breaking_stone(self) -> None:
        bmap = _make_tunnel(0, 4, -2, 2, y_floor=39)
        # Put a 1-block wide stone pillar at x=2, z=0 only (leaving z=1 open!).
        bmap[(2, 40, 0)] = {"x": 2, "y": 40, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        bmap[(2, 41, 0)] = {"x": 2, "y": 41, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}

        res = find_baritone_path(
            (0, 40, 0),
            (4, 40, 0),
            bmap,
            is_transparent_fn=mining._is_transparent,
            is_protected_fn=mining.is_protected_block,
            allow_break=True,
            max_breaks=6,
        )
        self.assertTrue(res.ok, res.reason)
        self.assertEqual(res.total_breaks, 0, "A* should walk around the wall instead of digging through stone")

    def test_digs_1x2_stone_wall_when_no_open_path(self) -> None:
        bmap = _make_tunnel(0, 4, 0, 0, y_floor=39)
        # Solid stone wall across the only corridor at x=2.
        bmap[(2, 40, 0)] = {"x": 2, "y": 40, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        bmap[(2, 41, 0)] = {"x": 2, "y": 41, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}

        closed = find_baritone_path(
            (0, 40, 0),
            (4, 40, 0),
            bmap,
            is_transparent_fn=mining._is_transparent,
            is_protected_fn=mining.is_protected_block,
            allow_break=False,
        )
        self.assertFalse(closed.ok)

        opened = find_baritone_path(
            (0, 40, 0),
            (4, 40, 0),
            bmap,
            is_transparent_fn=mining._is_transparent,
            is_protected_fn=mining.is_protected_block,
            allow_break=True,
            max_breaks=4,
        )
        self.assertTrue(opened.ok, opened.reason)
        self.assertEqual(opened.total_breaks, 2)
        self.assertEqual(set(opened.all_break_blocks), {(2, 40, 0), (2, 41, 0)})

    def test_steps_over_low_wall_when_open_above(self) -> None:
        # In open air, Baritone-style A* smartly climbs over a 1-block wall with 0 breaks!
        bmap = _make_tunnel(0, 4, 0, 0, y_floor=39)
        # Remove ceiling so player can jump over (2, 40, 0)
        for x in range(0, 5):
            bmap.pop((x, 42, 0), None)
        bmap[(2, 40, 0)] = {"x": 2, "y": 40, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}

        res = find_baritone_path(
            (0, 40, 0),
            (4, 40, 0),
            bmap,
            is_transparent_fn=mining._is_transparent,
            is_protected_fn=mining.is_protected_block,
            allow_break=True,
            max_breaks=4,
        )
        self.assertTrue(res.ok, res.reason)
        self.assertEqual(res.total_breaks, 0)

    def test_refuses_lava_gravel_chest_and_out_of_bounds(self) -> None:
        # 1. Protected chest wall in closed tunnel (both feet and head blocked by chests)
        bmap = _make_tunnel(0, 3, 0, 0, y_floor=39)
        bmap[(1, 40, 0)] = {"x": 1, "y": 40, "z": 0, "block_id": 54, "metadata": 0, "name": "minecraft:chest", "passable": False}
        bmap[(1, 41, 0)] = {"x": 1, "y": 41, "z": 0, "block_id": 54, "metadata": 0, "name": "minecraft:chest", "passable": False}
        self.assertFalse(find_baritone_path((0, 40, 0), (3, 40, 0), bmap, is_transparent_fn=mining._is_transparent, is_protected_fn=mining.is_protected_block, allow_break=True).ok)

        # 2. Gravel directly above stone wall
        bmap = _make_tunnel(0, 3, 0, 0, y_floor=39)
        bmap[(1, 40, 0)] = {"x": 1, "y": 40, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        bmap[(1, 41, 0)] = {"x": 1, "y": 41, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        bmap[(1, 42, 0)] = {"x": 1, "y": 42, "z": 0, "block_id": 13, "metadata": 0, "name": "minecraft:gravel", "passable": False}
        self.assertFalse(find_baritone_path((0, 40, 0), (3, 40, 0), bmap, is_transparent_fn=mining._is_transparent, is_protected_fn=mining.is_protected_block, allow_break=True).ok)

        # 3. Adjacent lava next to stone wall: never break (1, 40, 0) adjacent to lava (may climb safely over if open above)
        bmap = _make_tunnel(0, 3, 0, 1, y_floor=39)
        for x in range(0, 4):
            bmap[(x, 40, 1)] = {"x": x, "y": 40, "z": 1, "block_id": 10, "metadata": 0, "name": "minecraft:lava", "passable": False}
        bmap[(1, 40, 0)] = {"x": 1, "y": 40, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        bmap[(1, 41, 0)] = {"x": 1, "y": 41, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        lava_res = find_baritone_path((0, 40, 0), (3, 40, 0), bmap, is_transparent_fn=mining._is_transparent, is_protected_fn=mining.is_protected_block, allow_break=True)
        self.assertNotIn((1, 40, 0), lava_res.all_break_blocks, "Must never break block adjacent to lava")

        # 4. Out of authorized bounds
        bmap = _make_tunnel(0, 3, 0, 0, y_floor=39)
        bmap[(2, 40, 0)] = {"x": 2, "y": 40, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        bmap[(2, 41, 0)] = {"x": 2, "y": 41, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        bounds = {"min_x": 0, "max_x": 1, "min_y": 38, "max_y": 44, "min_z": -1, "max_z": 1}
        self.assertFalse(find_baritone_path((0, 40, 0), (3, 40, 0), bmap, is_transparent_fn=mining._is_transparent, is_protected_fn=mining.is_protected_block, allow_break=True, bounds=bounds).ok)

    def test_respects_max_breaks_budget(self) -> None:
        bmap = _make_tunnel(0, 4, 0, 0, y_floor=39)
        bmap[(2, 40, 0)] = {"x": 2, "y": 40, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        bmap[(2, 41, 0)] = {"x": 2, "y": 41, "z": 0, "block_id": 1, "metadata": 0, "name": "minecraft:stone", "passable": False}
        res = find_baritone_path((0, 40, 0), (4, 40, 0), bmap, is_transparent_fn=mining._is_transparent, is_protected_fn=mining.is_protected_block, allow_break=True, max_breaks=1)
        self.assertFalse(res.ok)

    def test_end_to_end_dig_through_stone_to_mine_buried_coal(self) -> None:
        cat = make_synthetic_ore_catalog()
        bridge = SimulatedMiningBridge(player_pos=(0.5, 40.0, 0.5), dimension=0)
        # Put a ceiling and a 1-block stone wall hiding a Coal ore block at (3, 40, 0).
        for x in range(-1, 6):
            for z in range(-5, 6):
                bridge.set_block(x, 42, z, "minecraft:stone", 0, block_id=1)
        for z in range(-5, 6):
            bridge.set_block(1, 40, z, "minecraft:stone", 0, block_id=1)
            bridge.set_block(1, 41, z, "minecraft:stone", 0, block_id=1)
        bridge.set_block(3, 40, 0, "gregtech:gt.blockores2", 535, block_id=200)  # Large Coal ore (Stone, hl=1)
        bridge.set_bag_item(
            36,
            "TConstruct:pickaxe",
            1,
            label="Pickaxe",
            tool_nbt={"tinkers": {"harvest_level": 1, "damage": 0, "total_durability": 120, "mining_speed": 400, "broken": False}},
        )

        def _fake_move_to(x: int, y: int, z: int) -> dict[str, Any]:
            bridge.x = x + 0.5
            bridge.feet_y = float(y)
            bridge.z = z + 0.5
            bridge.move_status = "Completed"
            return {"ok": True}

        def _fake_move_go(x: int, y: int, z: int) -> dict[str, Any]:
            return _fake_move_to(x, y, z)

        def _fake_world_box(x0: int, y0: int, z0: int, x1: int, y1: int, z1: int, include_air: bool = False) -> dict[str, Any]:
            blks = [b for (bx, by, bz), b in bridge.blocks.items() if x0 <= bx <= x1 and y0 <= by <= y1 and z0 <= bz <= z1]
            return {"ok": True, "blocks": blks, "unloaded_blocks": 0}

        def _fake_block_break(x: int, y: int, z: int, duration_ms: int = 1500, slot: int | None = None, force: bool = False) -> dict[str, Any]:
            bridge.force_used = bridge.force_used or force
            blk = bridge.blocks.pop((x, y, z), None)
            bridge.block_action_state = "Confirmed"
            if blk and blk["name"].startswith("gregtech:gt.blockores"):
                bridge.set_bag_item(10, "minecraft:coal", count=1, label="煤")
            return {"ok": True}

        bridge.move_to = _fake_move_to  # type: ignore[attr-defined]
        bridge.move_go = _fake_move_go  # type: ignore[attr-defined]
        bridge.world_box = _fake_world_box  # type: ignore[attr-defined]
        bridge.block_break = _fake_block_break  # type: ignore[attr-defined]

        with tempfile.TemporaryDirectory() as tmp:
            mem = MemoryStore(Path(tmp))
            try:
                exp = (datetime.now(timezone.utc) + timedelta(minutes=30)).strftime("%Y-%m-%dT%H:%M:%SZ")

                # Without dig_obstacles permission, planning with allow_dig_obstacles=True must be rejected.
                auth_no_dig = mem.create_mining_authorization(
                    authorized_by="SampleOwner",
                    dimension=0,
                    zone_name="no_dig",
                    bounds={"min_x": 0, "max_x": 5, "min_y": 39, "max_y": 43, "min_z": -2, "max_z": 2},
                    max_blocks=6,
                    max_harvest=16,
                    time_limit_sec=60,
                    expires_at=exp,
                )
                denied_plan = mining.plan_mining_dry_run(
                    bridge, mem, cat,
                    owner_players=("SampleOwner",),
                    radius=6,
                    auth_id=auth_no_dig["id"],
                    allow_xray_config=True,
                    allow_xray_request=True,
                    allow_dig_obstacles=True,
                )
                self.assertIn("action_not_authorized(dig_obstacles)", denied_plan["blockers"])

                # With dig_obstacles permission, plan finds the buried coal ore and exact stone wall blocks.
                auth_dig = mem.create_mining_authorization(
                    authorized_by="SampleOwner",
                    dimension=0,
                    zone_name="dig_zone",
                    bounds={"min_x": 0, "max_x": 5, "min_y": 39, "max_y": 43, "min_z": -2, "max_z": 2},
                    max_blocks=6,
                    max_harvest=16,
                    time_limit_sec=60,
                    expires_at=exp,
                    allowed_actions=["mine_exposed_ores", "dig_obstacles", "return_home", "deposit_to_chest"],
                )
                plan = mining.plan_mining_dry_run(
                    bridge, mem, cat,
                    owner_players=("SampleOwner",),
                    radius=6,
                    auth_id=auth_dig["id"],
                    allow_xray_config=True,
                    allow_xray_request=True,
                )
                self.assertTrue(plan["ready_to_start"], plan["blockers"])
                self.assertTrue(plan["allow_dig_obstacles"])
                self.assertEqual(len(plan["candidates"]), 1)
                self.assertEqual(len(plan["candidates"][0]["obstacles_to_break"]), 2)

                # Execute end-to-end: digs through stone wall, mines coal ore, picks up drop, never uses force=True.
                mgr = mining.MiningTaskManager(
                    mem, cat, owner_players=("SampleOwner",), allow_xray_config=True, sleep_fn=lambda _: None
                )
                out = mgr.start_run(bridge, auth_id=auth_dig["id"], run_sync=True)
                self.assertTrue(out["ok"])
                run = out["run"]
                self.assertFalse(bridge.force_used)
                self.assertNotIn((3, 40, 0), bridge.blocks, "Buried coal ore should be mined")
                self.assertEqual(run["harvest_total"], 1)
                self.assertEqual(run["blocks_broken"], 3)
            finally:
                mem.close()


if __name__ == "__main__":
    unittest.main()
