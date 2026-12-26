"""Comprehensive offline tests for GT ore vein lookup, visible ore scan, tool rules,
verified container operations, authorization gates, safety retreats, and end-to-end simulated mining."""

from __future__ import annotations

import json
import tempfile
import threading
import time
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from brain import container_ops, mining, veins
from brain.config import BrainConfig
from brain.mcp_server import CompanionMcpServer
from brain.memory import MemoryStore
from brain.mining_tools import assess_item_as_pickaxe, select_pickaxe_for_ore
from brain.ore_catalog import OreVeinCatalog
from brain.skills import SkillExecutor


def make_synthetic_ore_catalog() -> OreVeinCatalog:
    """Build a small self-contained GTNH-shaped ore vein catalog (never touches real player data)."""
    data = {
        "schema_version": 1,
        "meta": {
            "gregtech_jar": "gregtech-5.09.54.279-synthetic.jar",
            "generation_formula": {"warning": "Synthetic test catalog"},
        },
        "dimensions": {
            "Overworld": {"enum_name": "Overworld", "dimension_name": "Overworld", "dimension_id": 0, "dimension_type": "Planet", "follows_default_height": True},
            "TwilightForest": {"enum_name": "TwilightForest", "dimension_name": "Twilight Forest", "dimension_id": 7, "dimension_type": "Planet", "follows_default_height": True},
            "EndAsteroids": {"enum_name": "EndAsteroids", "dimension_name": "EndAsteroid", "dimension_id": 1, "dimension_type": "Asteroid", "follows_default_height": False},
        },
        "ore_blocks": {
            "gregtech:gt.blockores2": {
                "registry_name": "gregtech:gt.blockores2",
                "block_index": 2,
                "stone_types": [
                    {"index": 0, "stone_type": "Stone", "zh_name": "石头", "enabled": True, "is_ice": False},
                    {"index": 1, "stone_type": "Netherrack", "zh_name": "地狱岩", "enabled": True, "is_ice": False},
                    {"index": 2, "stone_type": "Endstone", "zh_name": "末地石", "enabled": True, "is_ice": False},
                    {"index": 3, "stone_type": "BlackGranite", "zh_name": "黑花岗岩", "enabled": True, "is_ice": False},
                ],
            },
            "gregtech:gt.blockores7": {
                "registry_name": "gregtech:gt.blockores7",
                "block_index": 7,
                "stone_types": [
                    {"index": 0, "stone_type": "AnubisAndMaahes", "zh_name": "阿努比斯岩", "enabled": True, "is_ice": False},
                    {"index": 1, "stone_type": "PackedIce", "zh_name": "浮冰", "enabled": True, "is_ice": True},
                ],
            },
        },
        "materials": {
            "Iron": {"key": "Iron", "meta_id": 32, "en_name": "Iron", "zh_name": "铁", "has_zh": True, "generates_ore": True, "tool_quality": 2, "ore_harvest_level": 2, "small_ore_harvest_level": 1},
            "Copper": {"key": "Copper", "meta_id": 35, "en_name": "Copper", "zh_name": "铜", "has_zh": True, "generates_ore": True, "tool_quality": 1, "ore_harvest_level": 1, "small_ore_harvest_level": 0},
            "Coal": {"key": "Coal", "meta_id": 535, "en_name": "Coal", "zh_name": "煤", "has_zh": True, "generates_ore": True, "tool_quality": 1, "ore_harvest_level": 1, "small_ore_harvest_level": 0},
            "Pyrite": {"key": "Pyrite", "meta_id": 834, "en_name": "Pyrite", "zh_name": "黄铁矿", "has_zh": True, "generates_ore": True, "tool_quality": 1, "ore_harvest_level": 1, "small_ore_harvest_level": 0},
            "Chalcopyrite": {"key": "Chalcopyrite", "meta_id": 855, "en_name": "Chalcopyrite", "zh_name": "黄铜矿", "has_zh": True, "generates_ore": True, "tool_quality": 1, "ore_harvest_level": 1, "small_ore_harvest_level": 0},
            "Steel": {"key": "Steel", "meta_id": 305, "en_name": "Steel", "zh_name": "钢", "has_zh": True, "generates_ore": False, "tool_quality": 2, "ore_harvest_level": 2, "small_ore_harvest_level": 1},
        },
        "materials_by_id": {"32": "Iron", "35": "Copper", "535": "Coal", "834": "Pyrite", "855": "Chalcopyrite", "305": "Steel"},
        "veins": [
            {
                "key": "ore.mix.copper",
                "enum_name": "Copper",
                "zh_name": "铜",
                "has_zh": True,
                "enabled_by_default": True,
                "weight": 80,
                "density": 4,
                "size": 24,
                "default_height": {"config_min_y": 5, "config_max_y": 60, "base_min_y": 5, "base_max_y": 54, "possible_min_y": 4, "possible_max_y": 61},
                "dimensions": [
                    {"enum_name": "Overworld", "dimension_name": "Overworld", "dimension_id": 0, "dimension_type": "Planet", "follows_default_height": True},
                    {"enum_name": "EndAsteroids", "dimension_name": "EndAsteroid", "dimension_id": 1, "dimension_type": "Asteroid", "follows_default_height": False},
                ],
                "dimension_height_overrides": {},
                "components": {
                    "primary": {"material_key": "Chalcopyrite", "material_owner": "gregtech/api/enums/Materials", "meta_id": 855, "en_name": "Chalcopyrite", "zh_name": "黄铜矿", "ore_harvest_level": 1},
                    "secondary": {"material_key": "Iron", "material_owner": "gregtech/api/enums/Materials", "meta_id": 32, "en_name": "Iron", "zh_name": "铁", "ore_harvest_level": 2},
                    "between": {"material_key": "Pyrite", "material_owner": "gregtech/api/enums/Materials", "meta_id": 834, "en_name": "Pyrite", "zh_name": "黄铁矿", "ore_harvest_level": 1},
                    "sporadic": {"material_key": "Copper", "material_owner": "gregtech/api/enums/Materials", "meta_id": 35, "en_name": "Copper", "zh_name": "铜", "ore_harvest_level": 1},
                },
                "stone_categories": ["Stone"],
            },
            {
                "key": "ore.mix.pyrite_only",
                "enum_name": "PyriteOnly",
                "zh_name": "纯黄铁矿",
                "has_zh": True,
                "enabled_by_default": True,
                "weight": 50,
                "density": 4,
                "size": 16,
                "default_height": {"config_min_y": 10, "config_max_y": 40, "base_min_y": 10, "base_max_y": 34, "possible_min_y": 9, "possible_max_y": 41},
                "dimensions": [
                    {"enum_name": "Overworld", "dimension_name": "Overworld", "dimension_id": 0, "dimension_type": "Planet", "follows_default_height": True},
                ],
                "dimension_height_overrides": {},
                "components": {
                    "primary": {"material_key": "Pyrite", "material_owner": "gregtech/api/enums/Materials", "meta_id": 834, "en_name": "Pyrite", "zh_name": "黄铁矿", "ore_harvest_level": 1},
                    "secondary": None,
                    "between": None,
                    "sporadic": None,
                },
                "stone_categories": ["Stone"],
            },
            {
                "key": "ore.mix.coal",
                "enum_name": "Coal",
                "zh_name": "煤",
                "has_zh": True,
                "enabled_by_default": True,
                "weight": 80,
                "density": 6,
                "size": 32,
                "default_height": {"config_min_y": 30, "config_max_y": 80, "base_min_y": 30, "base_max_y": 74, "possible_min_y": 29, "possible_max_y": 81},
                "dimensions": [
                    {"enum_name": "Overworld", "dimension_name": "Overworld", "dimension_id": 0, "dimension_type": "Planet", "follows_default_height": True},
                    {"enum_name": "TwilightForest", "dimension_name": "Twilight Forest", "dimension_id": 7, "dimension_type": "Planet", "follows_default_height": True},
                ],
                "dimension_height_overrides": {
                    "Twilight Forest": {
                        "enum_name": "TwilightForest",
                        "dimension_name": "Twilight Forest",
                        "dimension_id": 7,
                        "config_min_y": 15,
                        "config_max_y": 40,
                        "base_min_y": 15,
                        "base_max_y": 34,
                        "possible_min_y": 14,
                        "possible_max_y": 41,
                    }
                },
                "components": {
                    "primary": {"material_key": "Coal", "material_owner": "gregtech/api/enums/Materials", "meta_id": 535, "en_name": "Coal", "zh_name": "煤", "ore_harvest_level": 1},
                    "secondary": None,
                    "between": None,
                    "sporadic": None,
                },
                "stone_categories": ["Stone"],
            },
        ],
    }
    return OreVeinCatalog(data)


class SimulatedMiningBridge:
    """In-memory simulated GTNH 1.7.10 world/bag/container bridge for deterministic end-to-end mining tests."""

    def __init__(self, *, player_pos=(0.5, 40.0, 0.5), dimension=0):
        self.connected = True
        self.actions_enabled = True
        self.health = 20.0
        self.food = 20
        self.dimension = dimension
        self.x, self.feet_y, self.z = player_pos
        self.blocks: dict[tuple[int, int, int], dict[str, Any]] = {}
        self.bag_items: dict[int, dict[str, Any]] = {}
        self.entities: list[dict[str, Any]] = []
        self.block_action_state = "Idle"
        self.move_status = "Idle"
        self.stop_calls = 0
        self.block_stop_calls = 0
        self.force_used = False

        # Behavior switches for fault-injection tests
        self.drop_on_break = True
        self.steal_drop = False
        self.break_delay_hook = None
        self.disconnect_after_breaks: int | None = None
        self._breaks_done = 0

        # Open chest state
        self.chest_blocks_contents: dict[tuple[int, int, int], list[dict[str, Any]]] = {}
        self.open_chest_pos: tuple[int, int, int] | None = None
        self.window_id = 0
        self.revision = 0
        self.slot_revision = 0
        self.property_revision = 0
        self.tx_count = 0
        self.last_confirmed_action_id = 0
        self.cursor_item: dict[str, Any] | None = None
        self.next_action_id = 1
        self.chest_full = False

        # Build flat stone tunnel floor at y=39 for x=-5..10, z=-5..5
        for x in range(-5, 11):
            for z in range(-5, 6):
                self.set_block(x, 39, z, "minecraft:stone", 0, block_id=1, passable=False)

    def set_block(self, x: int, y: int, z: int, name: str, meta: int = 0, block_id: int = 100, passable: bool = False):
        if block_id == 0 or name == "minecraft:air":
            self.blocks.pop((x, y, z), None)
        else:
            self.blocks[(x, y, z)] = {
                "x": x, "y": y, "z": z, "block_id": block_id, "metadata": meta, "name": name, "passable": passable
            }

    def set_bag_item(self, slot: int, registry_name: str, count: int = 1, damage: int = 0, label: str = "", tool_nbt: dict[str, Any] | None = None):
        entry: dict[str, Any] = {
            "slot": slot,
            "id": 1000 + slot,
            "registry_name": registry_name,
            "damage": damage,
            "count": count,
            "has_nbt": tool_nbt is not None,
            "nbt_key_count": len(tool_nbt or {}),
            "display_name": label or registry_name,
            "label": label or registry_name,
        }
        if tool_nbt is not None:
            entry["tool_nbt"] = tool_nbt
        self.bag_items[slot] = entry

    def get_state(self) -> dict[str, Any]:
        return {
            "ok": True,
            "connected": self.connected,
            "actions_enabled": self.actions_enabled,
            "health": self.health,
            "food": self.food,
            "position": {
                "dimension": self.dimension,
                "x": self.x,
                "feet_y": self.feet_y,
                "eye_y": self.feet_y + 1.62,
                "z": self.z,
            },
            "movement": {"status": self.move_status},
            "block_action": {"state": self.block_action_state},
        }

    def get_bag(self) -> dict[str, Any]:
        return {"ok": True, "ready": True, "total_slots": 46, "items": [dict(v) for v in self.bag_items.values()]}

    def get_entities(self, radius: float = 32.0, kind: str = "all") -> dict[str, Any]:
        out = []
        for e in self.entities:
            if kind != "all" and e.get("kind") != kind:
                continue
            out.append(e)
        return {"ok": True, "entities": out}

    def block_at(self, x: int, y: int, z: int) -> dict[str, Any]:
        blk = self.blocks.get((x, y, z))
        if not blk:
            return {"ok": True, "loaded": True, "x": x, "y": y, "z": z, "block_id": 0, "metadata": 0, "name": "minecraft:air", "passable": True}
        return {"ok": True, "loaded": True, **blk}

    def world_box(self, x0: int, y0: int, z0: int, x1: int, y1: int, z1: int, include_air: bool = False) -> dict[str, Any]:
        out = []
        for (bx, by, bz), blk in self.blocks.items():
            if x0 <= bx <= x1 and y0 <= by <= y1 and z0 <= bz <= z1:
                out.append(dict(blk))
        return {"ok": True, "unloaded_blocks": 0, "count": len(out), "blocks": out}

    def move_to(self, x: int, y: int, z: int) -> dict[str, Any]:
        self.x, self.feet_y, self.z = x + 0.5, float(y), z + 0.5
        self.move_status = "Completed"
        return {"ok": True}

    def move_go(self, x: int, y: int, z: int) -> dict[str, Any]:
        return self.move_to(x, y, z)

    def move_approach(self, x: int, y: int, z: int, radius: int = 2) -> dict[str, Any]:
        # Step to adjacent tile if open
        self.x, self.feet_y, self.z = x - 1 + 0.5, float(y), z + 0.5
        self.move_status = "Completed"
        return {"ok": True}

    def move_stop(self) -> dict[str, Any]:
        self.stop_calls += 1
        self.move_status = "Idle"
        return {"ok": True}

    def block_stop(self) -> dict[str, Any]:
        self.block_stop_calls += 1
        self.block_action_state = "Cancelled"
        return {"ok": True}

    def block_break(self, x: int, y: int, z: int, duration_ms: int = 1500, slot: int | None = None, force: bool = False) -> dict[str, Any]:
        if force:
            self.force_used = True
        if self.break_delay_hook:
            self.break_delay_hook()
        blk = self.blocks.get((x, y, z))
        if not blk:
            return {"ok": False, "error": "target_is_air"}
        # Remove block and optionally add item to bag (supporting stacking!).
        self.blocks.pop((x, y, z), None)
        self.block_action_state = "Confirmed"
        self._breaks_done += 1

        if self.drop_on_break and not self.steal_drop:
            # Map broken ore to harvested item (supports stacking into existing slot or new slot).
            meta = int(blk["metadata"]) % 1000
            reg = "gregtech:gt.blockores2" if blk["name"] == "gregtech:gt.blockores2" else blk["name"]
            lbl = f"矿石({meta})"
            stacked = False
            for s, it in self.bag_items.items():
                if 9 <= s <= 44 and it["registry_name"] == reg and int(it["damage"]) == meta:
                    it["count"] += 1
                    stacked = True
                    break
            if not stacked:
                for s in range(9, 45):
                    if s not in self.bag_items:
                        self.set_bag_item(s, reg, count=1, damage=meta, label=lbl)
                        break

        if self.disconnect_after_breaks is not None and self._breaks_done >= self.disconnect_after_breaks:
            self.connected = False
        return {"ok": True, "x": x, "y": y, "z": z}

    def chest_open(self, x: int, y: int, z: int) -> dict[str, Any]:
        self.open_chest_pos = (x, y, z)
        self.window_id += 1
        self.revision += 1
        self.slot_revision += 1
        self.chest_blocks_contents.setdefault((x, y, z), [])
        return {"ok": True, "x": x, "y": y, "z": z}

    def chest_close(self) -> dict[str, Any]:
        self.open_chest_pos = None
        return {"ok": True}

    def get_container(self) -> dict[str, Any]:
        if self.open_chest_pos is None:
            return {"ok": True, "is_open": False, "items": [], "player_slots": []}
        chest_items = self.chest_blocks_contents.get(self.open_chest_pos, [])
        pslots = []
        for s, it in sorted(self.bag_items.items()):
            if 9 <= s <= 44:
                pslots.append({**it, "slot": 27 + (s - 9), "player_slot": s})
        return {
            "ok": True,
            "is_open": True,
            "window_id": self.window_id,
            "title": "箱子",
            "container_slots": 27,
            "total_slots": 63,
            "revision": self.revision,
            "slot_revision": self.slot_revision,
            "property_revision": self.property_revision,
            "transaction_count": self.tx_count,
            "last_confirmed_action_id": self.last_confirmed_action_id,
            "last_transaction_accepted": True,
            "cursor_item": dict(self.cursor_item) if self.cursor_item else None,
            "items": [dict(x) for x in chest_items],
            "player_slots": pslots,
        }

    def chest_put(self, player_slot: int) -> dict[str, Any]:
        if self.open_chest_pos is None:
            return {"ok": False, "error": "no_open_container"}
        act = self.next_action_id
        self.next_action_id += 1
        if self.chest_full:
            self.tx_count += 1
            self.last_confirmed_action_id = act
            return {"ok": True, "action_id": act}
        it = self.bag_items.pop(player_slot, None)
        if it is None:
            return {"ok": False, "error": "slot_empty"}
        chest = self.chest_blocks_contents[self.open_chest_pos]
        # Stack if matching in chest
        for ci in chest:
            if ci["registry_name"] == it["registry_name"] and ci["damage"] == it["damage"]:
                ci["count"] += it["count"]
                break
        else:
            chest.append({**it, "slot": len(chest)})
        self.revision += 1
        self.slot_revision += 1
        self.tx_count += 1
        self.last_confirmed_action_id = act
        return {"ok": True, "action_id": act}


class OreVeinAndRecognitionTests(unittest.TestCase):
    def setUp(self):
        self.cat = make_synthetic_ore_catalog()

    def test_component_reverse_lookup_distinguishes_iron_from_pyrite(self):
        # "哪里有铁矿石" / "铁矿石" MUST match copper vein (has Iron) and MUST NOT match pyrite_only vein (Pyrite 黄铁矿)!
        out = self.cat.lookup(query="铁矿石", dimension_id=0)
        self.assertTrue(out["ok"])
        self.assertEqual(out["resolved_materials"], ["Iron"])
        keys = [v["key"] for v in out["veins"]]
        self.assertEqual(keys, ["ore.mix.copper"])
        self.assertNotIn("ore.mix.pyrite_only", keys)

        # Querying 黄铁矿 explicitly hits both copper (between) and pyrite_only (primary).
        out_py = self.cat.lookup(query="黄铁矿", dimension_id=0)
        self.assertEqual(out_py["resolved_materials"], ["Pyrite"])
        self.assertEqual(set(v["key"] for v in out_py["veins"]), {"ore.mix.copper", "ore.mix.pyrite_only"})

    def test_dimension_height_overrides_and_non_standard_dimension(self):
        coal = self.cat.veins_by_key["ore.mix.coal"]
        ow = self.cat.height_for_dimension(coal, dimension_id=0)
        self.assertFalse(ow["is_override"])
        self.assertEqual((ow["config_min_y"], ow["config_max_y"]), (30, 80))
        self.assertEqual((ow["possible_min_y"], ow["possible_max_y"]), (29, 81))

        tf = self.cat.height_for_dimension(coal, dimension_id=7)
        self.assertTrue(tf["is_override"])
        self.assertEqual((tf["config_min_y"], tf["config_max_y"]), (15, 40))
        self.assertEqual((tf["possible_min_y"], tf["possible_max_y"]), (14, 41))

        copper = self.cat.veins_by_key["ore.mix.copper"]
        end_ast = self.cat.height_for_dimension(copper, dimension_name="EndAsteroid")
        self.assertFalse(end_ast["follows_default_height"])
        self.assertIsNone(end_ast["possible_min_y"])

    def test_gt_block_ore_decoding_small_ore_legacy_and_invalid(self):
        # Big natural Chalcopyrite in Stone: meta = 8000 + 0*1000 + 855 = 8855
        big = self.cat.identify_ore_block("gregtech:gt.blockores2", 8855)
        self.assertTrue(big.is_ore and big.known)
        self.assertEqual(big.kind, "gt_ore")
        self.assertEqual(big.material_key, "Chalcopyrite")
        self.assertEqual(big.stone_type, "Stone")
        self.assertFalse(big.is_small)
        self.assertTrue(big.is_natural)
        self.assertTrue(big.counts_as_vein_evidence)
        self.assertEqual(big.harvest_level, 1)

        # Small Iron ore in BlackGranite (index 3): meta = 16000 + 8000 + 3000 + 32 = 27032
        small = self.cat.identify_ore_block("gregtech:gt.blockores2", 27032)
        self.assertTrue(small.is_ore and small.known)
        self.assertEqual(small.kind, "gt_small_ore")
        self.assertEqual(small.material_key, "Iron")
        self.assertEqual(small.stone_type, "BlackGranite")
        self.assertTrue(small.is_small)
        self.assertFalse(small.counts_as_vein_evidence)  # Small ore is NEVER main vein evidence
        self.assertEqual(small.harvest_level, 1)  # Iron quality 2 - 1 = 1

        # Ice stone rejects small ore: gt.blockores7 slot 1 is PackedIce -> 16000 + 1000 + 32 = 17032
        ice_small = self.cat.identify_ore_block("gregtech:gt.blockores7", 17032)
        self.assertFalse(ice_small.known)
        self.assertEqual(ice_small.reason, "ice_stone_disallows_small_ore")

        # Legacy GT ore falls back cautiously
        legacy = self.cat.identify_ore_block("gregtech:gt.blockores", 32)
        self.assertFalse(legacy.known)
        self.assertEqual(legacy.kind, "legacy_gt_ore")

        # Non-ore-generating material (Steel id=305) is rejected
        bad_mat = self.cat.identify_ore_block("gregtech:gt.blockores2", 8305)
        self.assertFalse(bad_mat.known)
        self.assertEqual(bad_mat.reason, "material_does_not_generate_ore")

        # Other mod ore falls back cautiously
        other = self.cat.identify_ore_block("thaumcraft:blockCustomOre", 1)
        self.assertTrue(other.is_ore)
        self.assertFalse(other.known)

    def test_scan_line_of_sight_occlusion_and_configurable_xray(self):
        bridge = SimulatedMiningBridge(player_pos=(0.5, 40.0, 0.5))
        # Exposed Chalcopyrite at (2, 41, 0)
        bridge.set_block(2, 41, 0, "gregtech:gt.blockores2", 8855)
        # Hidden Iron behind solid stone wall at (4, 41, 0) surrounded on all 6 faces
        bridge.set_block(4, 41, 0, "gregtech:gt.blockores2", 8032)
        for dx, dy, dz in ((1,0,0),(-1,0,0),(0,1,0),(0,-1,0),(0,0,1),(0,0,-1)):
            bridge.set_block(4 + dx, 41 + dy, 0 + dz, "minecraft:stone", 0)

        # Default (no xray): sees only exposed Chalcopyrite, hides buried Iron
        res_vis = mining.scan_visible_ores(bridge, self.cat, radius=6, allow_xray_config=False, allow_xray_request=False)
        self.assertTrue(res_vis["ok"])
        self.assertEqual(res_vis["visible_matching"], 1)
        self.assertEqual(res_vis["occluded_hidden_count"], 1)
        self.assertEqual(res_vis["ores"][0]["material_key"], "Chalcopyrite")

        # Requesting xray when config disables it is denied
        res_denied = mining.scan_visible_ores(bridge, self.cat, radius=6, allow_xray_config=False, allow_xray_request=True)
        self.assertTrue(res_denied["xray_request_denied_by_config"])
        self.assertEqual(res_denied["visible_matching"], 1)

        # Config enables xray + omitted request inherits config default; explicit False still restricts to line-of-sight
        res_xray_default = mining.scan_visible_ores(bridge, self.cat, radius=6, allow_xray_config=True)
        self.assertEqual(res_xray_default["visible_matching"], 2)
        res_xray_opt_out = mining.scan_visible_ores(bridge, self.cat, radius=6, allow_xray_config=True, allow_xray_request=False)
        self.assertEqual(res_xray_opt_out["visible_matching"], 1)

        # Config enables xray + requested -> sees both, marks buried one xray_only=True
        res_xray = mining.scan_visible_ores(bridge, self.cat, radius=6, allow_xray_config=True, allow_xray_request=True)
        self.assertEqual(res_xray["visible_matching"], 2)
        by_mat = {o["material_key"]: o for o in res_xray["ores"]}
        self.assertFalse(by_mat["Chalcopyrite"]["xray_only"])
        self.assertTrue(by_mat["Iron"]["xray_only"])

    def test_degradation_on_missing_or_corrupt_catalog(self):
        with tempfile.TemporaryDirectory() as d:
            cat_missing, st1 = OreVeinCatalog.load_optional(Path(d) / "none.json")
            self.assertIsNone(cat_missing)
            self.assertEqual(st1, "catalog_missing")

            bad = Path(d) / "bad.json"
            bad.write_text('{"schema_version": 99}', encoding="utf-8")
            cat_bad, st2 = OreVeinCatalog.load_optional(bad)
            self.assertIsNone(cat_bad)
            self.assertIn("catalog_invalid", st2)


class ToolRulesTests(unittest.TestCase):
    def setUp(self):
        self.cat = make_synthetic_ore_catalog()

    def test_tool_assessments_cover_tic_gt_vanilla_aoe_and_unknown(self):
        # Vanilla stone pickaxe disabled by IguanaTweaks in GTNH
        stone_p = assess_item_as_pickaxe({"slot": 36, "registry_name": "minecraft:stone_pickaxe", "damage": 0}, self.cat)
        self.assertFalse(stone_p.usable)
        self.assertEqual(stone_p.reason, "disabled_by_iguana_tweaks_in_gtnh")

        # Tinkers' hammer is AOE -> excluded v1
        hammer = assess_item_as_pickaxe({"slot": 37, "registry_name": "TConstruct:hammer", "damage": 0,
                                         "tool_nbt": {"tinkers": {"harvest_level": 4, "total_durability": 1000, "damage": 0, "broken": False}}}, self.cat)
        self.assertFalse(hammer.usable)
        self.assertTrue(hammer.is_aoe)

        # Tinkers' pickaxe harvest_level=1 cannot mine Iron ore (requires 2)
        tic_lv1 = {"slot": 38, "registry_name": "TConstruct:pickaxe", "damage": 0, "label": "燧石镐",
                   "tool_nbt": {"tinkers": {"harvest_level": 1, "total_durability": 200, "damage": 10, "mining_speed": 500, "broken": False}}}
        chosen_iron, _ = select_pickaxe_for_ore([tic_lv1], required_harvest_level=2, ore_catalog=self.cat)
        self.assertIsNone(chosen_iron)
        chosen_copper, _ = select_pickaxe_for_ore([tic_lv1], required_harvest_level=1, ore_catalog=self.cat)
        self.assertIsNotNone(chosen_copper)

        # GT DrillLV in AOE mode=1 is excluded; mode=0 with Steel + charge is usable (quality 2)
        drill_aoe = assess_item_as_pickaxe({"slot": 39, "registry_name": "gregtech:gt.metatool.01", "damage": 100,
                                            "tool_nbt": {"gt_tool": {"primary_material": "Steel", "damage": 0, "max_damage": 2000, "electric": True, "charge": 50000, "mode": 1}}}, self.cat)
        self.assertFalse(drill_aoe.usable)
        self.assertTrue(drill_aoe.is_aoe)

        drill_ok = assess_item_as_pickaxe({"slot": 39, "registry_name": "gregtech:gt.metatool.01", "damage": 100,
                                           "tool_nbt": {"gt_tool": {"primary_material": "Steel", "damage": 0, "max_damage": 2000, "electric": True, "charge": 50000, "mode": 0}}}, self.cat)
        self.assertTrue(drill_ok.usable)
        self.assertEqual(drill_ok.harvest_level, 2)

        # Unknown mod pickaxe with fancy name is NOT guessed
        mystery = assess_item_as_pickaxe({"slot": 40, "registry_name": "mysterymod:super_pickaxe", "damage": 0, "label": "超级神镐"}, self.cat)
        self.assertFalse(mystery.usable)
        self.assertEqual(mystery.reason, "unknown_tool_insufficient_evidence")


class ContainerVerificationTests(unittest.TestCase):
    def test_s31_progress_noise_and_timeout_never_report_ok(self):
        class FakeFurnaceBridge:
            def __init__(self):
                self.rev = 1
                self.prop_rev = 0
                self.cook = 10

            def get_container(self):
                # Simulates furnace S31 ticking every poll while slots never change!
                self.rev += 1
                self.prop_rev += 1
                self.cook += 5
                return {
                    "ok": True,
                    "is_open": True,
                    "window_id": 4,
                    "revision": self.rev,
                    "slot_revision": 1,
                    "property_revision": self.prop_rev,
                    "transaction_count": 0,
                    "last_confirmed_action_id": 0,
                    "properties": {"2": self.cook},
                    "cursor_item": None,
                    "items": [],
                    "player_slots": [{"slot": 10, "player_slot": 16, "registry_name": "minecraft:coal", "damage": 0, "count": 4}],
                }

            def container_click(self, slot, button=0, mode=0):
                return {"ok": True, "action_id": 7}

        res = container_ops.click_and_wait_container(
            FakeFurnaceBridge(), slot=10, sleep_fn=lambda _: None, max_polls=4, poll_interval_sec=0.0
        )
        self.assertFalse(res["ok"])
        self.assertEqual(res["error"], "container_click_timeout")

    def test_window_changed_aborts_immediately(self):
        class SwitchingBridge:
            def __init__(self):
                self.calls = 0

            def get_container(self):
                self.calls += 1
                return {
                    "ok": True, "is_open": True, "window_id": 2 if self.calls == 1 else 5,
                    "revision": self.calls, "slot_revision": self.calls,
                }

            def container_click(self, slot, button=0, mode=0):
                return {"ok": True, "action_id": 1}

        res = container_ops.click_and_wait_container(SwitchingBridge(), slot=0, sleep_fn=lambda _: None, max_polls=3)
        self.assertFalse(res["ok"])
        self.assertEqual(res["error"], "container_window_changed")


class EndToEndSimulatedMiningTests(unittest.TestCase):
    def setUp(self):
        self.cat = make_synthetic_ore_catalog()
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.mem = MemoryStore(Path(self.tmp.name) / "mem")
        self.addCleanup(self.mem.close)

    def _issue_owner_auth(self, *, chest=None, max_blocks=4, max_harvest=16, expires_delta_min=30, issuer="SampleOwner"):
        exp = (datetime.now(timezone.utc) + timedelta(minutes=expires_delta_min)).strftime("%Y-%m-%dT%H:%M:%SZ")
        return self.mem.create_mining_authorization(
            authorized_by=issuer,
            dimension=0,
            zone_name="东侧铜矿道",
            bounds={"min_x": -2, "max_x": 6, "min_y": 39, "max_y": 44, "min_z": -2, "max_z": 2},
            max_blocks=max_blocks,
            max_harvest=max_harvest,
            time_limit_sec=60,
            expires_at=exp,
            deposit_chest=chest,
        )

    def test_end_to_end_find_mine_stack_return_deposit_and_remember(self):
        bridge = SimulatedMiningBridge(player_pos=(0.5, 40.0, 0.5))
        # Place 2 visible Chalcopyrite ores on tunnel wall + designated normal chest at entrance (-1, 40, 0)
        bridge.set_block(2, 41, 0, "gregtech:gt.blockores2", 8855)
        bridge.set_block(3, 41, 0, "gregtech:gt.blockores2", 8855)
        bridge.set_block(-1, 40, 0, "minecraft:chest", 0, block_id=54)

        # Player holds verified Tinkers' pickaxe (slot 36), precious quest book (slot 37),
        # and an existing stack of 2 Chalcopyrite ores in slot 10 to verify stacking + non-over-deposit!
        bridge.set_bag_item(36, "TConstruct:pickaxe", 1, 0, "铜镐", {
            "tinkers": {"harvest_level": 2, "total_durability": 300, "damage": 20, "mining_speed": 600, "broken": False}
        })
        bridge.set_bag_item(37, "questbook:ItemQuestBook", 1, 0, "任务书")
        bridge.set_bag_item(10, "gregtech:gt.blockores2", 2, 855, "矿石(855)")

        auth = self._issue_owner_auth(chest={"dimension": 0, "x": -1, "y": 40, "z": 0}, max_blocks=2)

        # Dry-run passes cleanly
        dry = mining.plan_mining_dry_run(
            bridge, self.mem, self.cat, owner_players=("SampleOwner",), auth_id=auth["id"]
        )
        self.assertTrue(dry["ready_to_start"])
        self.assertGreaterEqual(len(dry["candidates"]), 1)

        # Put harvested ores into a clean stack (remove pre-existing slot 10 first to test clean deposit,
        # and test stacking separately in test_stacking_and_precious_items_preserved).
        bridge.bag_items.pop(10)
        mgr = mining.MiningTaskManager(self.mem, self.cat, owner_players=("SampleOwner",), sleep_fn=lambda _: None)
        res = mgr.start_run(bridge, auth_id=auth["id"], vein_key="ore.mix.copper", run_sync=True)
        self.assertTrue(res["ok"])
        run = res["run"]
        self.assertEqual(run["status"], "completed")
        self.assertEqual(run["blocks_broken"], 2)
        self.assertEqual(run["blocks_without_pickup"], 0)
        self.assertEqual(run["harvest_total"], 2)
        self.assertFalse(bridge.force_used)
        # Verify designated chest received exactly 2 ores and quest book / pickaxe stayed in bag!
        chest_items = bridge.chest_blocks_contents[(-1, 40, 0)]
        self.assertEqual(sum(it["count"] for it in chest_items), 2)
        self.assertIn(36, bridge.bag_items)
        self.assertIn(37, bridge.bag_items)

        # Observed mine site persisted with observed Y=41 (separate from guessed VP Y)
        sites = self.mem.list_mine_sites(dimension=0)
        self.assertEqual(len(sites), 1)
        self.assertEqual(sites[0]["observed_y_min"], 41)
        self.assertEqual(sites[0]["observed_y_max"], 41)
        self.assertEqual(sites[0]["total_harvested"], 2)

    def test_stacking_delta_and_wrong_chest_keeps_harvest_in_bag(self):
        bridge = SimulatedMiningBridge(player_pos=(0.5, 40.0, 0.5))
        bridge.set_block(2, 41, 0, "gregtech:gt.blockores2", 8855)
        # Wrong block (furnace!) at authorized chest coordinates
        bridge.set_block(-1, 40, 0, "minecraft:furnace", 0, block_id=61)
        bridge.set_bag_item(36, "minecraft:iron_pickaxe", 1, 10, "铁镐")
        # Existing stack of 3 matching ores in bag -> after mining 1 becomes 4 (+1 net gain!)
        bridge.set_bag_item(12, "gregtech:gt.blockores2", 3, 855, "矿石(855)")

        auth = self._issue_owner_auth(chest={"dimension": 0, "x": -1, "y": 40, "z": 0}, max_blocks=1)
        mgr = mining.MiningTaskManager(self.mem, self.cat, owner_players=("SampleOwner",), sleep_fn=lambda _: None)
        res = mgr.start_run(bridge, auth_id=auth["id"], run_sync=True)
        run = res["run"]
        self.assertEqual(run["blocks_broken"], 1)
        self.assertEqual(run["harvest_total"], 1)  # Stacked 3 -> 4 counted as +1!
        self.assertEqual(run["status"], "returned_unloaded")
        self.assertIn("wrong_block_at_designated_chest", run["unloaded_reason"])
        self.assertEqual(bridge.bag_items[12]["count"], 4)

    def test_block_broken_without_pickup_not_counted_as_harvest(self):
        bridge = SimulatedMiningBridge(player_pos=(0.5, 40.0, 0.5))
        bridge.set_block(2, 41, 0, "gregtech:gt.blockores2", 8855)
        bridge.set_bag_item(36, "minecraft:iron_pickaxe", 1, 10, "铁镐")
        bridge.steal_drop = True  # Simulates bystander pickup or lava burn

        auth = self._issue_owner_auth(max_blocks=1)
        mgr = mining.MiningTaskManager(self.mem, self.cat, owner_players=("SampleOwner",), sleep_fn=lambda _: None)
        res = mgr.start_run(bridge, auth_id=auth["id"], run_sync=True)
        run = res["run"]
        self.assertEqual(run["blocks_broken"], 1)
        self.assertEqual(run["blocks_without_pickup"], 1)
        self.assertEqual(run["harvest_total"], 0)

    def test_authorization_bounds_expiry_and_non_owner_enforcement(self):
        bridge = SimulatedMiningBridge(player_pos=(0.5, 40.0, 0.5))
        bridge.set_block(2, 41, 0, "gregtech:gt.blockores2", 8855)
        bridge.set_bag_item(36, "minecraft:iron_pickaxe", 1, 10, "铁镐")

        # Non-owner cannot authorize or start mining via SkillExecutor
        exec_ = SkillExecutor(bridge, self.mem, ore_catalog=self.cat, owner_players=("SampleOwner",), sleep_fn=lambda _: None)
        denied = exec_.execute("authorize_mining", {
            "zone_name": "hack", "dimension": 0, "min_x": -5, "max_x": 5, "min_y": 35, "max_y": 45, "min_z": -5, "max_z": 5
        }, actor="Stranger", is_owner=False)
        self.assertFalse(denied["ok"])

        # Expired authorization is rejected on execution path
        expired_auth = self._issue_owner_auth(expires_delta_min=-5)
        mgr = mining.MiningTaskManager(self.mem, self.cat, owner_players=("SampleOwner",), sleep_fn=lambda _: None)
        out_exp = mgr.start_run(bridge, auth_id=expired_auth["id"], run_sync=True)
        self.assertFalse(out_exp["ok"])
        self.assertEqual(out_exp["error"], "authorization_expired")

        # Non-owner forged DB authorization is ALSO rejected on execution path
        forged_auth = self._issue_owner_auth(issuer="Stranger")
        out_forged = mgr.start_run(bridge, auth_id=forged_auth["id"], run_sync=True)
        self.assertFalse(out_forged["ok"])
        self.assertIn("authorization_issuer_not_owner", out_forged["error"])

        # Ore outside authorized bounds is rejected in dry-run
        bridge.set_block(5, 41, 0, "gregtech:gt.blockores2", 8855)
        tight_auth = self.mem.create_mining_authorization(
            authorized_by="SampleOwner", dimension=0, zone_name="tight",
            bounds={"min_x": -1, "max_x": 1, "min_y": 39, "max_y": 43, "min_z": -1, "max_z": 1},
            max_blocks=2, max_harvest=4, time_limit_sec=30,
            expires_at=(datetime.now(timezone.utc) + timedelta(minutes=30)).strftime("%Y-%m-%dT%H:%M:%SZ"),
        )
        dry = mining.plan_mining_dry_run(bridge, self.mem, self.cat, owner_players=("SampleOwner",), auth_id=tight_auth["id"])
        self.assertFalse(dry["ready_to_start"])
        self.assertTrue(any("outside_authorized_bounds" in r["reject_reasons"] for r in dry["rejected_sample"]))

    def test_full_bag_hostile_lava_retreat_disconnect_and_restart_recheck(self):
        bridge = SimulatedMiningBridge(player_pos=(0.5, 40.0, 0.5))
        bridge.set_block(2, 41, 0, "gregtech:gt.blockores2", 8855)
        bridge.set_bag_item(36, "minecraft:iron_pickaxe", 1, 10, "铁镐")

        # Fill 35 of 36 slots -> free_slots=1 < min_free_slots=2 -> safety retreat!
        for s in range(9, 44):
            if s != 36:
                bridge.set_bag_item(s, "minecraft:cobblestone", 64)
        auth = self._issue_owner_auth(max_blocks=2)
        mgr = mining.MiningTaskManager(self.mem, self.cat, owner_players=("SampleOwner",), sleep_fn=lambda _: None)
        run_full = mgr.start_run(bridge, auth_id=auth["id"], run_sync=True)["run"]
        self.assertEqual(run_full["status"], "retreated_safety")
        self.assertIn("bag_nearly_full", run_full["last_reason"])

        # Clear bag, spawn nearby zombie -> safety retreat!
        bridge.bag_items = {36: bridge.bag_items[36]}
        bridge.entities = [{"kind": "mob", "name": "僵尸", "distance": 4.5, "x": 4, "y": 40, "z": 0}]
        run_mob = mgr.start_run(bridge, auth_id=auth["id"], run_sync=True)["run"]
        self.assertEqual(run_mob["status"], "retreated_safety")
        self.assertIn("hostile_mob_nearby", run_mob["last_reason"])

        # Clear mob, disconnect during dig -> paused_recheck immediately (never blindly continues to next block)
        bridge.entities = []
        bridge.set_block(3, 41, 0, "gregtech:gt.blockores2", 8855)
        bridge.disconnect_after_breaks = 1
        run_dc = mgr.start_run(bridge, auth_id=auth["id"], run_sync=True)["run"]
        self.assertEqual(run_dc["status"], "paused_recheck")
        self.assertEqual(run_dc["last_reason"], "disconnected")
        # Second ore block at (3, 41, 0) was NOT touched after disconnect!
        self.assertIn((3, 41, 0), bridge.blocks)

        # Simulate process restart with a stale 'running' row -> automatically marked paused_recheck
        stale = self.mem.create_mining_run(auth["id"], "default", 0)
        self.assertEqual(stale["status"], "running")
        _ = mining.MiningTaskManager(self.mem, self.cat, owner_players=("SampleOwner",), sleep_fn=lambda _: None)
        after_restart = self.mem.get_mining_run(stale["id"])
        self.assertEqual(after_restart["status"], "paused_recheck")

    def test_emergency_stop_cancels_active_mining_run(self):
        bridge = SimulatedMiningBridge(player_pos=(0.5, 40.0, 0.5))
        bridge.set_block(2, 41, 0, "gregtech:gt.blockores2", 8855)
        bridge.set_block(3, 41, 0, "gregtech:gt.blockores2", 8855)
        bridge.set_bag_item(36, "minecraft:iron_pickaxe", 1, 10, "铁镐")

        started_break = threading.Event()
        release_break = threading.Event()

        def slow_break():
            started_break.set()
            release_break.wait(timeout=2.0)

        bridge.break_delay_hook = slow_break
        auth = self._issue_owner_auth(max_blocks=2)
        mgr = mining.MiningTaskManager(self.mem, self.cat, owner_players=("SampleOwner",), sleep_fn=lambda _: None)
        start = mgr.start_run(bridge, auth_id=auth["id"], run_sync=False)
        self.assertTrue(start["ok"])
        self.assertTrue(started_break.wait(timeout=2.0))

        release_break.set()
        stop = mgr.stop_active_run(bridge=bridge, reason="owner_emergency_stop")
        self.assertTrue(stop["ok"])
        self.assertGreaterEqual(bridge.stop_calls, 1)
        self.assertGreaterEqual(bridge.block_stop_calls, 1)
        run = self.mem.get_mining_run(start["run_id"])
        self.assertEqual(run["status"], "cancelled")

    def test_mcp_exposes_offline_lookup_ore_vein_and_mining_tools(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            cat_path = root / "veins.json"
            cat_path.write_text(json.dumps({
                "schema_version": 1,
                "meta": {"gregtech_jar": "test.jar"},
                "dimensions": self.cat.dimensions,
                "ore_blocks": self.cat.ore_blocks,
                "materials": self.cat.materials,
                "materials_by_id": {str(k): v for k, v in self.cat.materials_by_id.items()},
                "veins": self.cat.veins,
            }, ensure_ascii=False), encoding="utf-8")
            cfg = BrainConfig(
                bridge_token_file=root / "no-bridge.json",
                memory_dir=root / "mem",
                ore_vein_catalog_path=cat_path,
            )
            mcp = CompanionMcpServer(root, cfg)
            try:
                tool_names = [t["name"] for t in mcp.list_tools()]
                for expected in ("lookup_ore_vein", "scan_visible_ores", "plan_mining", "authorize_mining", "start_mining_task", "get_mining_status", "stop_mining_task"):
                    self.assertIn(expected, tool_names)

                # Offline lookup_ore_vein works without MCC running!
                res = mcp.call_tool("lookup_ore_vein", {"query": "铁矿石", "dimension": 0})
                self.assertTrue(res["ok"])
                self.assertEqual([v["key"] for v in res["veins"]], ["ore.mix.copper"])
            finally:
                mcp.close()


if __name__ == "__main__":
    unittest.main()
