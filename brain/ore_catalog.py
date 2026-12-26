"""Offline GTNH 2.9.3 GregTech ore vein knowledge base and GTBlockOre block decoder."""

from __future__ import annotations

import json
from dataclasses import dataclass
from pathlib import Path
from typing import Any

SUPPORTED_SCHEMA_VERSION = 1

# Vanilla ore fallback table (note: GTNH disables most vanilla ore gen by default).
# Harvest levels reflect GTNH / IguanaTweaks baseline where known; server overrides may differ.
VANILLA_ORES: dict[str, dict[str, Any]] = {
    "minecraft:coal_ore": {"material_key": "Coal", "zh_name": "煤矿石", "harvest_level": 0, "drop_kind": "item:minecraft:coal"},
    "minecraft:iron_ore": {"material_key": "Iron", "zh_name": "铁矿石", "harvest_level": 1, "drop_kind": "block:minecraft:iron_ore"},
    "minecraft:gold_ore": {"material_key": "Gold", "zh_name": "金矿石", "harvest_level": 2, "drop_kind": "block:minecraft:gold_ore"},
    "minecraft:lapis_ore": {"material_key": "Lapis", "zh_name": "青金石矿石", "harvest_level": 1, "drop_kind": "item:minecraft:dye:4"},
    "minecraft:redstone_ore": {"material_key": "Redstone", "zh_name": "红石矿石", "harvest_level": 2, "drop_kind": "item:minecraft:redstone"},
    "minecraft:lit_redstone_ore": {"material_key": "Redstone", "zh_name": "红石矿石", "harvest_level": 2, "drop_kind": "item:minecraft:redstone"},
    "minecraft:diamond_ore": {"material_key": "Diamond", "zh_name": "钻石矿石", "harvest_level": 3, "drop_kind": "item:minecraft:diamond"},
    "minecraft:emerald_ore": {"material_key": "Emerald", "zh_name": "绿宝石矿石", "harvest_level": 3, "drop_kind": "item:minecraft:emerald"},
    "minecraft:quartz_ore": {"material_key": "NetherQuartz", "zh_name": "下界石英矿石", "harvest_level": 0, "drop_kind": "item:minecraft:quartz"},
}

ROLE_ZH = {
    "primary": "主矿",
    "secondary": "次矿",
    "between": "夹层",
    "sporadic": "零星",
}

_STRIP_SUFFIXES = ("矿脉", "原矿", "矿石", "矿层", "矿")


def normalize_material_query(query: str) -> str:
    """Normalize a user query like '铁矿石' -> '铁' without conflating distinct minerals like '黄铁矿'."""
    q = " ".join(str(query or "").strip().split())
    if not q:
        return ""
    for suffix in _STRIP_SUFFIXES:
        if q.endswith(suffix) and len(q) > len(suffix):
            candidate = q[: -len(suffix)].strip()
            # Keep mineral names ending in 矿 like 黄铜矿 / 黄铁矿 / 磁铁矿 intact if stripping '矿'
            # would change their meaning, unless suffix was 矿石/矿脉/原矿.
            if suffix == "矿" and len(candidate) >= 2:
                return q
            return candidate
    return q


@dataclass(frozen=True)
class OreBlockIdentification:
    is_ore: bool
    known: bool
    kind: str  # gt_ore | gt_small_ore | vanilla_ore | legacy_gt_ore | non_ore | invalid_gt_ore | unknown_ore
    block_name: str
    metadata: int
    material_key: str | None = None
    material_id: int | None = None
    zh_name: str | None = None
    stone_type: str | None = None
    stone_zh: str | None = None
    is_small: bool = False
    is_natural: bool = False
    counts_as_vein_evidence: bool = False
    harvest_level: int | None = None
    harvest_tool: str | None = None
    expected_drop_hint: str = ""
    reason: str = ""

    def to_dict(self) -> dict[str, Any]:
        return {
            "is_ore": self.is_ore,
            "known": self.known,
            "kind": self.kind,
            "block_name": self.block_name,
            "metadata": self.metadata,
            "material_key": self.material_key,
            "material_id": self.material_id,
            "zh_name": self.zh_name,
            "stone_type": self.stone_type,
            "stone_zh": self.stone_zh,
            "is_small": self.is_small,
            "is_natural": self.is_natural,
            "counts_as_vein_evidence": self.counts_as_vein_evidence,
            "harvest_level": self.harvest_level,
            "harvest_tool": self.harvest_tool,
            "expected_drop_hint": self.expected_drop_hint,
            "reason": self.reason,
        }


class OreVeinCatalog:
    """Read-only GregTech ore vein & GTBlockOre material catalog."""

    def __init__(self, data: dict[str, Any], source_path: Path | None = None):
        schema = data.get("schema_version")
        if schema != SUPPORTED_SCHEMA_VERSION:
            raise ValueError(f"Unsupported ore vein catalog schema_version={schema}")
        self.source_path = source_path
        self.meta: dict[str, Any] = data.get("meta") or {}
        self.dimensions: dict[str, dict[str, Any]] = data.get("dimensions") or {}
        self.ore_blocks: dict[str, dict[str, Any]] = data.get("ore_blocks") or {}
        self.materials: dict[str, dict[str, Any]] = data.get("materials") or {}
        self.materials_by_id: dict[int, str] = {}
        for k, v in (data.get("materials_by_id") or {}).items():
            try:
                self.materials_by_id[int(k)] = str(v)
            except (TypeError, ValueError):
                pass
        self.veins: list[dict[str, Any]] = list(data.get("veins") or [])
        self.veins_by_key: dict[str, dict[str, Any]] = {str(v["key"]): v for v in self.veins if v.get("key")}

        # Build exact material name index (case-insensitive) so "铁" ONLY matches Iron, never Pyrite (黄铁矿).
        self._exact_material_lookup: dict[str, set[str]] = {}
        for mkey, minfo in self.materials.items():
            self._register_material_token(mkey, mkey)
            self._register_material_token(str(minfo.get("en_name") or ""), mkey)
            self._register_material_token(str(minfo.get("zh_name") or ""), mkey)
        for v in self.veins:
            for comp in (v.get("components") or {}).values():
                if not comp:
                    continue
                mk = str(comp.get("material_key") or "")
                if not mk:
                    continue
                self._register_material_token(mk, mk)
                self._register_material_token(str(comp.get("en_name") or ""), mk)
                self._register_material_token(str(comp.get("zh_name") or ""), mk)

    def _register_material_token(self, token: str, material_key: str) -> None:
        t = token.strip().casefold()
        if not t:
            return
        self._exact_material_lookup.setdefault(t, set()).add(material_key)
        # Also allow "黄铜" for "黄铜矿" only if token explicitly ends in "矿" and length >= 3?
        # NO: "黄铁" != "铁", and we never create ambiguous substrings. Only exact material name or with "矿石"/"原矿".
        if not t.endswith("矿"):
            self._exact_material_lookup.setdefault(f"{t}矿", set()).add(material_key)

    @classmethod
    def load_optional(cls, path: Path) -> tuple["OreVeinCatalog | None", str]:
        if not path.is_file():
            return None, "catalog_missing"
        try:
            raw = json.loads(path.read_text(encoding="utf-8"))
            if not isinstance(raw, dict):
                return None, "catalog_corrupt"
            return cls(raw, source_path=path), "loaded"
        except ValueError as exc:
            return None, f"catalog_invalid:{exc}"
        except OSError as exc:
            return None, f"catalog_io_error:{exc}"

    def resolve_exact_materials(self, query: str) -> set[str]:
        """Return exact material keys matching query (e.g. '铁矿石' -> {'Iron'}, never 'Pyrite')."""
        q_raw = str(query or "").strip().casefold()
        if not q_raw:
            return set()
        hits = set(self._exact_material_lookup.get(q_raw, ()))
        norm = normalize_material_query(q_raw).casefold()
        if norm and norm != q_raw:
            hits |= set(self._exact_material_lookup.get(norm, ()))
        return hits

    def height_for_dimension(self, vein: dict[str, Any], dimension_id: int | None = None, dimension_name: str | None = None) -> dict[str, Any]:
        """Return height info separating configured range, regular possible range, and dimension overrides."""
        overrides = vein.get("dimension_height_overrides") or {}
        dims = vein.get("dimensions") or []

        matched_dim: dict[str, Any] | None = None
        if dimension_name:
            dn_cf = dimension_name.strip().casefold()
            for d in dims:
                if str(d.get("dimension_name", "")).casefold() == dn_cf or str(d.get("enum_name", "")).casefold() == dn_cf:
                    matched_dim = d
                    break
        elif dimension_id is not None:
            for d in dims:
                if d.get("dimension_id") == dimension_id:
                    matched_dim = d
                    break

        # Check explicit dimension override first.
        override_entry = None
        if matched_dim is not None:
            override_entry = overrides.get(matched_dim["dimension_name"])
        elif dimension_id is not None:
            for ov in overrides.values():
                if ov.get("dimension_id") == dimension_id:
                    override_entry = ov
                    break
        elif dimension_name:
            for k, ov in overrides.items():
                if k.casefold() == dimension_name.strip().casefold():
                    override_entry = ov
                    break

        if override_entry is not None:
            follows = True if matched_dim is None else bool(matched_dim.get("follows_default_height", True))
            return {
                "dimension_name": override_entry.get("dimension_name"),
                "dimension_id": override_entry.get("dimension_id"),
                "is_override": True,
                "follows_default_height": follows,
                "config_min_y": override_entry["config_min_y"],
                "config_max_y": override_entry["config_max_y"],
                "base_min_y": override_entry["base_min_y"],
                "base_max_y": override_entry["base_max_y"],
                "possible_min_y": override_entry["possible_min_y"],
                "possible_max_y": override_entry["possible_max_y"],
                "note": "维度覆盖高度（服务器配置可能覆盖，实际矿层需现场观测）",
            }

        default_h = vein.get("default_height") or {}
        if matched_dim is not None and not matched_dim.get("follows_default_height", True):
            return {
                "dimension_name": matched_dim.get("dimension_name"),
                "dimension_id": matched_dim.get("dimension_id"),
                "is_override": False,
                "follows_default_height": False,
                "config_min_y": default_h.get("config_min_y"),
                "config_max_y": default_h.get("config_max_y"),
                "possible_min_y": None,
                "possible_max_y": None,
                "note": f"维度 {matched_dim.get('dimension_name')} ({matched_dim.get('dimension_type')}) 不一定遵守常规默认高度公式",
            }

        if dimension_id is not None and matched_dim is None:
            return {
                "dimension_name": None,
                "dimension_id": dimension_id,
                "is_override": False,
                "follows_default_height": None,
                "config_min_y": default_h.get("config_min_y"),
                "config_max_y": default_h.get("config_max_y"),
                "possible_min_y": default_h.get("possible_min_y"),
                "possible_max_y": default_h.get("possible_max_y"),
                "note": "该维度 ID 未在默认矿脉允许列表中（可能是未知模组维度或服务端自定义配置）",
            }

        return {
            "dimension_name": matched_dim.get("dimension_name") if matched_dim else "Default",
            "dimension_id": matched_dim.get("dimension_id") if matched_dim else dimension_id,
            "is_override": False,
            "follows_default_height": True,
            "config_min_y": default_h.get("config_min_y"),
            "config_max_y": default_h.get("config_max_y"),
            "base_min_y": default_h.get("base_min_y"),
            "base_max_y": default_h.get("base_max_y"),
            "possible_min_y": default_h.get("possible_min_y"),
            "possible_max_y": default_h.get("possible_max_y"),
            "note": "GT 默认生成高度（常规 9 层 b-1..b+7，服务端可能改过配置，非实测 Y）",
        }

    def match_vein(self, vein: dict[str, Any], query: str, exact_materials: set[str] | None = None) -> list[str]:
        """Return brief match reasons if vein matches query by vein name or exact component material."""
        q = str(query or "").strip().casefold()
        if not q:
            return ["all"]
        needle = q.removesuffix("矿脉").removesuffix("矿石").removesuffix("原矿").strip() or q
        reasons: list[str] = []

        # 1. Exact component material matches (strict: Iron never matches Pyrite).
        mat_hits = exact_materials if exact_materials is not None else self.resolve_exact_materials(q)
        comps = vein.get("components") or {}
        for role in ("primary", "secondary", "between", "sporadic"):
            c = comps.get(role)
            if c and c.get("material_key") in mat_hits:
                reasons.append(f"{ROLE_ZH[role]}:{c.get('zh_name') or c.get('material_key')}({c.get('material_key')})")

        # 2. Vein key / Chinese vein label match (only if not purely conflicting with an exact material like "铁" vs "黄铁").
        vkey = str(vein.get("key") or "").casefold()
        vzh = str(vein.get("zh_name") or "").casefold()
        venum = str(vein.get("enum_name") or "").casefold()
        # Avoid false positive: searching "铁" should not match a vein merely named "黄铁矿" unless it actually contains Iron.
        if q == vkey or needle == vzh or q == vzh or q == venum:
            reasons.insert(0, f"矿脉名:{vein.get('zh_name')}")
        elif not mat_hits:
            # When query is not an exact single material name, allow substring match on vein key/label.
            vein_needle = q.removesuffix("矿脉").removesuffix("矿").strip() or q
            if vein_needle and (vein_needle in vkey or vein_needle in vzh or vein_needle in venum):
                reasons.insert(0, f"矿脉名:{vein.get('zh_name')}")
        else:
            # Even with exact material match (e.g. "铜" -> Copper), also recognize vein named exactly "铜" or "ore.mix.copper".
            if vkey == f"ore.mix.{needle}" or vzh == needle:
                reasons.insert(0, f"矿脉名:{vein.get('zh_name')}")

        return reasons

    def summarize_vein(
        self,
        vein: dict[str, Any],
        dimension_id: int | None = None,
        dimension_name: str | None = None,
        match_reasons: list[str] | None = None,
    ) -> dict[str, Any]:
        comps = vein.get("components") or {}
        comp_brief = {}
        comp_parts = []
        for role in ("primary", "secondary", "between", "sporadic"):
            c = comps.get(role)
            if not c:
                continue
            comp_brief[role] = {
                "material_key": c.get("material_key"),
                "zh_name": c.get("zh_name"),
                "ore_harvest_level": c.get("ore_harvest_level"),
            }
            comp_parts.append(f"{ROLE_ZH[role]}:{c.get('zh_name')}")

        height = self.height_for_dimension(vein, dimension_id=dimension_id, dimension_name=dimension_name)
        overrides_compact = {
            k: {
                "dimension_id": ov.get("dimension_id"),
                "config_y": [ov.get("config_min_y"), ov.get("config_max_y")],
                "possible_y": [ov.get("possible_min_y"), ov.get("possible_max_y")],
            }
            for k, ov in (vein.get("dimension_height_overrides") or {}).items()
        }
        return {
            "key": vein["key"],
            "zh_name": vein.get("zh_name") or vein["key"],
            "match_reasons": match_reasons or [],
            "components_summary": " / ".join(comp_parts),
            "components": comp_brief,
            "height": height,
            "default_config_y": [
                (vein.get("default_height") or {}).get("config_min_y"),
                (vein.get("default_height") or {}).get("config_max_y"),
            ],
            "dimension_height_overrides": overrides_compact,
            "dimensions": [
                {
                    "name": d.get("dimension_name"),
                    "id": d.get("dimension_id"),
                    "follows_default_height": d.get("follows_default_height"),
                }
                for d in (vein.get("dimensions") or [])
            ],
            "weight": vein.get("weight"),
            "size": vein.get("size"),
            "processing_note": "表列为原矿成分，不承诺未经工艺核实的实际冶炼/加工锭产出。",
        }

    def lookup(
        self,
        query: str = "",
        dimension_id: int | None = None,
        dimension_name: str | None = None,
        limit: int = 8,
    ) -> dict[str, Any]:
        """Offline read-only ore vein knowledge query (by vein name or exact component material)."""
        limit = max(1, min(30, int(limit)))
        exact_mats = self.resolve_exact_materials(query) if query else set()
        results: list[tuple[int, dict[str, Any]]] = []

        for v in self.veins:
            if dimension_id is not None:
                if not any(d.get("dimension_id") == dimension_id for d in (v.get("dimensions") or [])):
                    continue
            elif dimension_name:
                dn_cf = dimension_name.strip().casefold()
                if not any(
                    str(d.get("dimension_name", "")).casefold() == dn_cf
                    or str(d.get("enum_name", "")).casefold() == dn_cf
                    for d in (v.get("dimensions") or [])
                ):
                    continue

            reasons = self.match_vein(v, query, exact_materials=exact_mats)
            if not reasons:
                continue

            # Rank vein-name / primary hits before secondary/between/sporadic hits.
            rank = 4
            if any(r.startswith("矿脉名:") for r in reasons):
                rank = 0
            elif any(r.startswith("主矿:") for r in reasons):
                rank = 1
            elif any(r.startswith("次矿:") for r in reasons):
                rank = 2
            elif any(r.startswith("夹层:") for r in reasons):
                rank = 3
            results.append((rank, self.summarize_vein(v, dimension_id=dimension_id, dimension_name=dimension_name, match_reasons=reasons)))

        results.sort(key=lambda pair: (pair[0], -(pair[1].get("weight") or 0), pair[1]["key"]))
        return {
            "ok": True,
            "catalog_loaded": True,
            "query": query,
            "resolved_materials": sorted(exact_mats),
            "dimension_id": dimension_id,
            "dimension_name": dimension_name,
            "total_matching": len(results),
            "veins": [item for _, item in results[:limit]],
            "source_jar": self.meta.get("gregtech_jar"),
            "warning": (self.meta.get("generation_formula") or {}).get("warning", ""),
        }

    def identify_ore_block(self, block_name: str | None, metadata: int) -> OreBlockIdentification:
        """Identify a world block using GTOreAdapter rules for new GTBlockOre, or vanilla ore fallback."""
        bname = str(block_name or "").strip()
        if not bname or bname == "minecraft:air":
            return OreBlockIdentification(False, True, "non_ore", bname, metadata, reason="air_or_empty")

        if bname == "gregtech:gt.blockores":
            return OreBlockIdentification(
                is_ore=True,
                known=False,
                kind="legacy_gt_ore",
                block_name=bname,
                metadata=metadata,
                reason="legacy_gt_tile_entity_ore_cannot_decode_from_meta_alone",
            )

        if bname in self.ore_blocks:
            if not isinstance(metadata, int) or metadata < 0 or metadata > 32767:
                return OreBlockIdentification(
                    is_ore=True,
                    known=False,
                    kind="invalid_gt_ore",
                    block_name=bname,
                    metadata=metadata,
                    reason="gt_ore_metadata_out_of_range",
                )
            material_id = metadata % 1000
            is_small = metadata >= 16000
            is_natural = (metadata % 16000) >= 8000
            stone_index = ((metadata % 16000) % 8000) // 1000

            block_def = self.ore_blocks[bname]
            stone_slots = block_def.get("stone_types") or []
            if stone_index < 0 or stone_index >= len(stone_slots) or stone_slots[stone_index] is None:
                return OreBlockIdentification(
                    is_ore=True,
                    known=False,
                    kind="invalid_gt_ore",
                    block_name=bname,
                    metadata=metadata,
                    material_id=material_id,
                    is_small=is_small,
                    is_natural=is_natural,
                    reason=f"invalid_stone_index:{stone_index}",
                )
            stone_info = stone_slots[stone_index]
            if not stone_info.get("enabled", True):
                return OreBlockIdentification(
                    is_ore=True,
                    known=False,
                    kind="invalid_gt_ore",
                    block_name=bname,
                    metadata=metadata,
                    material_id=material_id,
                    stone_type=stone_info.get("stone_type"),
                    is_small=is_small,
                    is_natural=is_natural,
                    reason="stone_type_disabled",
                )
            if stone_info.get("is_ice") and is_small:
                return OreBlockIdentification(
                    is_ore=True,
                    known=False,
                    kind="invalid_gt_ore",
                    block_name=bname,
                    metadata=metadata,
                    material_id=material_id,
                    stone_type=stone_info.get("stone_type"),
                    is_small=True,
                    is_natural=is_natural,
                    reason="ice_stone_disallows_small_ore",
                )

            mat_key = self.materials_by_id.get(material_id)
            if not mat_key or mat_key not in self.materials:
                return OreBlockIdentification(
                    is_ore=True,
                    known=False,
                    kind="unknown_ore",
                    block_name=bname,
                    metadata=metadata,
                    material_id=material_id,
                    stone_type=stone_info.get("stone_type"),
                    stone_zh=stone_info.get("zh_name"),
                    is_small=is_small,
                    is_natural=is_natural,
                    reason=f"unknown_gt_material_id:{material_id}",
                )
            mat = self.materials[mat_key]
            if not mat.get("generates_ore", False):
                return OreBlockIdentification(
                    is_ore=True,
                    known=False,
                    kind="invalid_gt_ore",
                    block_name=bname,
                    metadata=metadata,
                    material_key=mat_key,
                    material_id=material_id,
                    zh_name=mat.get("zh_name"),
                    stone_type=stone_info.get("stone_type"),
                    stone_zh=stone_info.get("zh_name"),
                    is_small=is_small,
                    is_natural=is_natural,
                    reason="material_does_not_generate_ore",
                )

            harvest_level = int(mat["small_ore_harvest_level"] if is_small else mat["ore_harvest_level"])
            stone_zh = str(stone_info.get("zh_name") or stone_info.get("stone_type"))
            mat_zh = str(mat.get("zh_name") or mat_key)
            display = f"小型{mat_zh}矿石({stone_zh})" if is_small else f"{mat_zh}矿石({stone_zh})"
            drop_hint = (
                "小矿掉落粉碎矿/小撮粉/宝石等随机产物，不作为主矿脉矿层证据"
                if is_small
                else "GT大矿按服务端 oreDropSystem 掉落原矿方块或粉碎矿（无精准采集/砸矿除外）"
            )
            return OreBlockIdentification(
                is_ore=True,
                known=True,
                kind="gt_small_ore" if is_small else "gt_ore",
                block_name=bname,
                metadata=metadata,
                material_key=mat_key,
                material_id=material_id,
                zh_name=display,
                stone_type=str(stone_info.get("stone_type")),
                stone_zh=stone_zh,
                is_small=is_small,
                is_natural=is_natural,
                counts_as_vein_evidence=not is_small,
                harvest_level=harvest_level,
                harvest_tool="pickaxe",
                expected_drop_hint=drop_hint,
                reason="gt_ore_adapter_verified",
            )

        if bname in VANILLA_ORES:
            vo = VANILLA_ORES[bname]
            return OreBlockIdentification(
                is_ore=True,
                known=True,
                kind="vanilla_ore",
                block_name=bname,
                metadata=metadata,
                material_key=vo["material_key"],
                zh_name=vo["zh_name"],
                stone_type="Stone" if bname != "minecraft:quartz_ore" else "Netherrack",
                stone_zh="石头" if bname != "minecraft:quartz_ore" else "地狱岩",
                is_small=False,
                is_natural=True,
                counts_as_vein_evidence=False,
                harvest_level=vo["harvest_level"],
                harvest_tool="pickaxe",
                expected_drop_hint=f"原版矿石({vo['drop_kind']})，实际采掘等级受 IguanaTweaks/服配置影响",
                reason="vanilla_ore",
            )

        if "ore" in bname.lower() and not bname.startswith("minecraft:"):
            return OreBlockIdentification(
                is_ore=True,
                known=False,
                kind="unknown_ore",
                block_name=bname,
                metadata=metadata,
                reason="other_mod_ore_unverified",
            )

        return OreBlockIdentification(False, True, "non_ore", bname, metadata, reason="not_an_ore")
