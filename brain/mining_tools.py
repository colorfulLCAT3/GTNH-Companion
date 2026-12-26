"""GTNH 2.9.3 tool rule evaluation (Tinkers' Construct + IguanaTinkerTweaks + GregTech + vanilla).

Verified against local instance jars & configs:
- TConstruct-1.14.126-GTNH.jar (HarvestTool, AOEHarvestTool, Pickaxe -> InfiTool NBT)
- IguanaTweaksTConstruct-2.7.15.jar (config/IguanaTinkerTweaks/main.cfg, ToolDefaults.cfg)
- gregtech-5.09.54.279.jar (MetaGeneratedTool.getHarvestLevel, IDMetaTool01, GT.ToolStats NBT)
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any

from brain.ore_catalog import OreVeinCatalog

# Tinkers' Construct tools inheriting AOEHarvestTool (3x3 / area destruction) - excluded in v1.
TINKERS_AOE_TOOLS = frozenset({
    "TConstruct:hammer",
    "TConstruct:excavator",
    "TConstruct:lumberaxe",
    "TConstruct:scythe",
})

# Other known AOE / veinminer / quarry tools to exclude in v1.
OTHER_AOE_TOOL_FRAGMENTS = (
    "hammer",
    "excavator",
    "lumberaxe",
    "destructionpickaxe",
    "drillrockbreaker",
    "multipick",
    "multispade",
    "vajra",
)

# Vanilla pickaxes enabled/disabled under GTNH 2.9.3 IguanaTinkerTweaks (main.cfg + ToolDefaults.cfg).
VANILLA_PICKAXE_RULES: dict[str, dict[str, Any]] = {
    "minecraft:wooden_pickaxe": {"enabled": False, "reason": "disabled_by_iguana_tweaks_in_gtnh"},
    "minecraft:stone_pickaxe": {"enabled": False, "reason": "disabled_by_iguana_tweaks_in_gtnh"},
    "minecraft:golden_pickaxe": {"enabled": True, "harvest_level": 0, "max_durability": 32, "speed": 12.0},
    "minecraft:iron_pickaxe": {"enabled": True, "harvest_level": 3, "max_durability": 250, "speed": 6.0},
    "minecraft:diamond_pickaxe": {"enabled": True, "harvest_level": 5, "max_durability": 1561, "speed": 8.0},
}

# Verified IDMetaTool01 damage IDs for GregTech MetaGeneratedTool01.
GT_TOOL_META_RULES: dict[int, dict[str, Any]] = {
    12: {"name": "HardHammer", "tool_class": "hammer", "base_quality": 0, "crushes_ore": True, "usable_for_ore_v1": False, "reason": "gt_hard_hammer_crushes_ores"},
    100: {"name": "DrillLV", "tool_class": "pickaxe", "base_quality": 0, "electric": True, "min_charge": 1000, "usable_for_ore_v1": True, "prefer_penalty": 2},
    102: {"name": "DrillMV", "tool_class": "pickaxe", "base_quality": 1, "electric": True, "min_charge": 2000, "usable_for_ore_v1": True, "prefer_penalty": 3},
    104: {"name": "DrillHV", "tool_class": "pickaxe", "base_quality": 1, "electric": True, "min_charge": 4000, "usable_for_ore_v1": True, "prefer_penalty": 4},
    130: {"name": "JackHammerLV", "tool_class": "jackhammer", "base_quality": 0, "usable_for_ore_v1": False, "reason": "gt_jackhammer_excluded_v1"},
    132: {"name": "JackHammerMV", "tool_class": "jackhammer", "base_quality": 1, "usable_for_ore_v1": False, "reason": "gt_jackhammer_excluded_v1"},
    134: {"name": "JackHammerHV", "tool_class": "jackhammer", "base_quality": 1, "usable_for_ore_v1": False, "reason": "gt_jackhammer_excluded_v1"},
}


@dataclass(frozen=True)
class ToolAssessment:
    slot: int
    registry_name: str
    damage: int
    label: str
    usable: bool
    tool_class: str  # pickaxe | aoe | hammer | other | unknown
    is_aoe: bool
    harvest_level: int | None
    remaining_durability: int | None
    max_durability: int | None
    mining_speed: float | None
    silk_touch: bool
    fortune_level: int
    reason: str
    priority_penalty: int = 0

    def to_dict(self) -> dict[str, Any]:
        return {
            "slot": self.slot,
            "registry_name": self.registry_name,
            "damage": self.damage,
            "label": self.label,
            "usable": self.usable,
            "tool_class": self.tool_class,
            "is_aoe": self.is_aoe,
            "harvest_level": self.harvest_level,
            "remaining_durability": self.remaining_durability,
            "max_durability": self.max_durability,
            "mining_speed": self.mining_speed,
            "silk_touch": self.silk_touch,
            "fortune_level": self.fortune_level,
            "reason": self.reason,
        }


def _parse_ench(tool_nbt: dict[str, Any]) -> tuple[bool, int, int]:
    silk = False
    fortune = 0
    efficiency = 0
    for e in tool_nbt.get("enchantments") or []:
        eid = int(e.get("id", -1))
        lvl = int(e.get("lvl", 0))
        if eid == 33 and lvl > 0:
            silk = True
        elif eid == 35 and lvl > fortune:
            fortune = lvl
        elif eid == 32 and lvl > efficiency:
            efficiency = lvl
    return silk, fortune, efficiency


def assess_item_as_pickaxe(
    item: dict[str, Any],
    ore_catalog: OreVeinCatalog | None = None,
    min_durability: int = 12,
) -> ToolAssessment:
    """Strictly evaluate whether an inventory item is a verified single-block pickaxe with known stats.

    Never guesses from display name or untrusted custom NBT text.
    """
    slot = int(item.get("slot", -1))
    reg = str(item.get("registry_name") or "").strip()
    dmg = int(item.get("damage") or 0)
    label = str(item.get("label") or item.get("display_name") or reg or f"slot:{slot}")
    tool_nbt = item.get("tool_nbt") if isinstance(item.get("tool_nbt"), dict) else {}
    silk_e, fort_e, eff_e = _parse_ench(tool_nbt)

    if not reg:
        return ToolAssessment(slot, "", dmg, label, False, "unknown", False, None, None, None, None, False, 0, "missing_registry_name")

    # 1. Explicit Tinkers' AOE tools excluded in v1.
    if reg in TINKERS_AOE_TOOLS:
        return ToolAssessment(slot, reg, dmg, label, False, "aoe", True, None, None, None, None, False, 0, "aoe_tool_excluded_v1")

    # 2. Tinkers' Construct single-block Pickaxe (TConstruct:pickaxe).
    if reg == "TConstruct:pickaxe":
        tic = tool_nbt.get("tinkers") if isinstance(tool_nbt.get("tinkers"), dict) else None
        if not tic:
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, None, None, None, None, False, 0, "missing_tinkers_infitool_nbt")
        if tic.get("broken"):
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, int(tic.get("harvest_level", 0)), 0, tic.get("total_durability"), None, False, 0, "tinkers_tool_broken")
        if "harvest_level" not in tic or "total_durability" not in tic:
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, None, None, None, None, False, 0, "incomplete_tinkers_infitool_nbt")
        hl = int(tic["harvest_level"])
        max_dur = int(tic["total_durability"])
        cur_dmg = int(tic.get("damage", 0))
        rem_dur = max(0, max_dur - cur_dmg)
        raw_speed = tic.get("mining_speed")
        speed = round(float(raw_speed) / 100.0, 2) if raw_speed is not None else 4.0
        silk = bool(tic.get("silk_touch")) or silk_e
        lapis = int(tic.get("lapis") or 0)
        fort = max(fort_e, 3 if lapis >= 450 else 2 if lapis >= 300 else 1 if lapis >= 100 else 0)
        if rem_dur < min_durability:
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, hl, rem_dur, max_dur, speed, silk, fort, f"durability_too_low({rem_dur}<{min_durability})")
        return ToolAssessment(slot, reg, dmg, label, True, "pickaxe", False, hl, rem_dur, max_dur, speed, silk, fort, "tinkers_pickaxe_verified", priority_penalty=0)

    # 3. Vanilla pickaxes (subject to GTNH IguanaTinkerTweaks rules).
    if reg in VANILLA_PICKAXE_RULES:
        rule = VANILLA_PICKAXE_RULES[reg]
        if not rule.get("enabled"):
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, None, None, None, None, silk_e, fort_e, str(rule.get("reason", "disabled")))
        max_dur = int(rule["max_durability"])
        rem_dur = max(0, max_dur - dmg)
        hl = int(rule["harvest_level"])
        speed = float(rule["speed"]) + (eff_e * eff_e + 1 if eff_e > 0 else 0)
        if rem_dur < min_durability:
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, hl, rem_dur, max_dur, speed, silk_e, fort_e, f"durability_too_low({rem_dur}<{min_durability})")
        return ToolAssessment(slot, reg, dmg, label, True, "pickaxe", False, hl, rem_dur, max_dur, speed, silk_e, fort_e, "vanilla_pickaxe_verified", priority_penalty=1)

    # 4. GregTech MetaGeneratedTool01.
    if reg == "gregtech:gt.metatool.01":
        rule = GT_TOOL_META_RULES.get(dmg)
        if not rule:
            return ToolAssessment(slot, reg, dmg, label, False, "other", False, None, None, None, None, silk_e, fort_e, f"gt_tool_meta_{dmg}_not_single_pickaxe")
        if not rule.get("usable_for_ore_v1"):
            return ToolAssessment(slot, reg, dmg, label, False, str(rule.get("tool_class", "other")), False, None, None, None, None, silk_e, fort_e, str(rule.get("reason", "gt_tool_excluded_v1")))
        gt = tool_nbt.get("gt_tool") if isinstance(tool_nbt.get("gt_tool"), dict) else None
        if not gt:
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, None, None, None, None, silk_e, fort_e, "missing_gt_tool_stats_nbt")
        mode = int(gt.get("mode") or 0)
        if mode != 0:
            return ToolAssessment(slot, reg, dmg, label, False, "aoe", True, None, None, None, None, silk_e, fort_e, f"gt_drill_aoe_mode_active(mode={mode})")
        mat_name = str(gt.get("primary_material") or "").strip()
        if not mat_name or ore_catalog is None or mat_name not in ore_catalog.materials:
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, None, None, None, None, silk_e, fort_e, f"unknown_gt_primary_material({mat_name or 'empty'})")
        mat_info = ore_catalog.materials[mat_name]
        hl = int(rule["base_quality"]) + int(mat_info.get("tool_quality", 0))
        max_dur = int(gt.get("max_damage") or 0)
        cur_dmg = int(gt.get("damage") or 0)
        rem_dur = max(0, max_dur - cur_dmg) if max_dur > 0 else None
        if rule.get("electric"):
            charge = gt.get("charge")
            if charge is None or int(charge) < int(rule.get("min_charge", 1000)):
                return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, hl, rem_dur, max_dur or None, None, silk_e, fort_e, "gt_electric_tool_low_or_unknown_charge")
        if rem_dur is None or rem_dur < min_durability:
            return ToolAssessment(slot, reg, dmg, label, False, "pickaxe", False, hl, rem_dur, max_dur or None, None, silk_e, fort_e, f"durability_too_low_or_unknown({rem_dur})")
        return ToolAssessment(
            slot, reg, dmg, label, True, "pickaxe", False, hl, rem_dur, max_dur, 8.0, silk_e, fort_e,
            f"gt_{rule['name']}_verified(material={mat_name})",
            priority_penalty=int(rule.get("prefer_penalty", 2)),
        )

    # 5. Any other tool with AOE indicator fragment is explicitly rejected as AOE.
    reg_low = reg.lower()
    if any(frag in reg_low for frag in OTHER_AOE_TOOL_FRAGMENTS):
        return ToolAssessment(slot, reg, dmg, label, False, "aoe", True, None, None, None, None, silk_e, fort_e, "aoe_tool_excluded_v1")

    # 6. Unknown tools: never guess by name.
    return ToolAssessment(slot, reg, dmg, label, False, "unknown", False, None, None, None, None, silk_e, fort_e, "unknown_tool_insufficient_evidence")


def select_pickaxe_for_ore(
    bag_items: list[dict[str, Any]],
    required_harvest_level: int | None,
    ore_catalog: OreVeinCatalog | None = None,
    min_durability: int = 12,
) -> tuple[ToolAssessment | None, list[ToolAssessment]]:
    """Inspect hotbar (slots 36..44) and select the safest single-block pickaxe meeting harvest_level."""
    hotbar_assessments: list[ToolAssessment] = []
    usable_candidates: list[ToolAssessment] = []

    for item in bag_items:
        slot = int(item.get("slot", -1))
        if not (36 <= slot <= 44):
            continue
        reg = str(item.get("registry_name") or "")
        # Only list relevant tool candidates in summary (skip gravel/food/torches unless they carry tool_nbt).
        is_candidate_like = (
            reg in VANILLA_PICKAXE_RULES
            or reg in TINKERS_AOE_TOOLS
            or reg.startswith("TConstruct:")
            or reg == "gregtech:gt.metatool.01"
            or "pick" in reg.lower()
            or "drill" in reg.lower()
            or "hammer" in reg.lower()
            or bool(item.get("tool_nbt"))
        )
        if not is_candidate_like:
            continue
        a = assess_item_as_pickaxe(item, ore_catalog=ore_catalog, min_durability=min_durability)
        hotbar_assessments.append(a)
        if a.usable and required_harvest_level is not None and a.harvest_level is not None:
            if a.harvest_level >= required_harvest_level:
                usable_candidates.append(a)

    if not usable_candidates:
        return None, hotbar_assessments

    # Prefer simple single-block pickaxes (lowest priority_penalty), non-silk-touch unless only option, higher durability.
    usable_candidates.sort(
        key=lambda a: (
            a.priority_penalty,
            1 if a.silk_touch else 0,
            a.harvest_level or 0,
            -(a.remaining_durability or 0),
            a.slot,
        )
    )
    return usable_candidates[0], hotbar_assessments


def estimate_dig_duration_ms(harvest_level: int | None, mining_speed: float | None, is_small: bool = False) -> int:
    """Conservative mining duration in ms (safe buffer above MC 1.7.10 hardness 3.0..5.0 formula)."""
    hardness = 2.0 if is_small else 3.5 + 0.5 * max(0, int(harvest_level or 0))
    speed = max(2.0, float(mining_speed or 4.0))
    # Vanilla formula: seconds = hardness * 1.5 / speed; add safety margin + network jitter buffer.
    raw_ms = int((hardness * 1.5 / speed) * 1000.0 * 1.45) + 350
    return max(700, min(9000, raw_ms))
