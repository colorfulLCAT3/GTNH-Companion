#!/usr/bin/env python3
"""Build a reproducible GTNH 2.9.3 GregTech ore vein & GTBlockOre material catalog from local mod jars."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

CATALOG_SCHEMA_VERSION = 1
DEFAULT_JAVAP = Path(shutil.which("javap") or "javap")
DEFAULT_GAME_DIR = Path(os.environ.get("GTNH_GAME_DIR") or "local-instance")
DEFAULT_OUTPUT = Path(__file__).resolve().parents[1] / "data/local/gtnh-2.9.3-zh_CN.veins.json"
DEFAULT_VP_LABELS = Path(__file__).resolve().parents[1] / "data/local/vp.zh_CN.json"
DEFAULT_ITEM_CATALOG = Path(__file__).resolve().parents[1] / "data/local/gtnh-2.9.3-zh_CN.catalog.json"

# Standard Minecraft / GTNH core dimension IDs verified from vanilla / Twilight Forest configs.
# Other dimensions are resolved from instance configs when present, otherwise explicitly kept null.
BASE_KNOWN_DIMENSION_IDS: dict[str, int] = {
    "Overworld": 0,
    "Nether": -1,
    "The End": 1,
    "EndAsteroids": 1,
    "EndAsteroid": 1,
    "Twilight Forest": 7,
}

# Host stone Chinese names for GTBlockOre stoneTypes slots.
STONE_TYPE_ZH: dict[str, str] = {
    "Stone": "石头",
    "Netherrack": "地狱岩",
    "Endstone": "末地石",
    "BlackGranite": "黑花岗岩",
    "RedGranite": "红花岗岩",
    "Marble": "大理石",
    "Basalt": "玄武岩",
    "Moon": "月球岩",
    "Mars": "火星岩",
    "Asteroid": "小行星岩",
    "Phobos": "火卫一岩",
    "Deimos": "火卫二岩",
    "Ceres": "谷神星岩",
    "Io": "木卫一岩",
    "Europa": "木卫二岩",
    "Ganymede": "木卫三岩",
    "Callisto": "木卫四岩",
    "Enceladus": "土卫二岩",
    "Titan": "土卫六岩",
    "Miranda": "天卫五岩",
    "Oberon": "天卫四岩",
    "Proteus": "海卫八岩",
    "Triton": "海卫一岩",
    "Pluto": "冥王星岩",
    "Venus": "金星岩",
    "Mercury": "水星岩",
    "Haumea": "妊神星岩",
    "MakeMake": "鸟神星岩",
    "AlphaCentauri": "半人马座岩",
    "TCetiE": "天仓五e岩",
    "VegaB": "织女星b岩",
    "BarnardaE": "巴纳德e岩",
    "BarnardaF": "巴纳德f岩",
    "Horus": "荷鲁斯岩",
    "AnubisAndMaahes": "阿努比斯岩",
    "PackedIce": "浮冰",
    "SethIce": "塞特冰",
    "SethClay": "塞特黏土",
    "Deepslate": "深板岩",
    "Tuff": "凝灰岩",
    "BlueIce": "蓝冰",
}

ICE_STONE_TYPES = frozenset({"PackedIce", "SethIce", "BlueIce"})

_INT_CONST_MAP = {
    "iconst_m1": -1,
    "iconst_0": 0,
    "iconst_1": 1,
    "iconst_2": 2,
    "iconst_3": 3,
    "iconst_4": 4,
    "iconst_5": 5,
}
_FLOAT_CONST_MAP = {
    "fconst_0": 0.0,
    "fconst_1": 1.0,
    "fconst_2": 2.0,
}

_PUSH_INT_RE = re.compile(r"^\s*\d+:\s+(iconst_m1|iconst_[0-5]|bipush|sipush|ldc(?:_w)?)\b(.*)$")
_PUSH_FLOAT_RE = re.compile(r"^\s*\d+:\s+(fconst_[0-2]|ldc(?:_w)?)\b(.*)$")
_LDC_STR_RE = re.compile(r"//\s*String\s+(.*)$")
_LDC_INT_RE = re.compile(r"//\s*int\s+(-?\d+)\b")
_LDC_FLOAT_RE = re.compile(r"//\s*float\s+(-?\d+(?:\.\d+)?)f?\b")
_GETSTATIC_RE = re.compile(r"^\s*\d+:\s+getstatic\s+#\d+\s+//\s*Field\s+([^:]+):(.*)$")
_PUTSTATIC_RE = re.compile(r"^\s*\d+:\s+putstatic\s+#\d+\s+//\s*Field\s+([^:]+):(.*)$")
_INVOKE_RE = re.compile(r"^\s*\d+:\s+invoke(?:virtual|special|static|interface)\s+#\d+\s+//\s*(?:Method|InterfaceMethod)\s+([^:]+):(.*)$")


def _parse_int_instruction(line: str) -> int | None:
    m = _PUSH_INT_RE.match(line)
    if not m:
        return None
    op, rest = m.group(1), m.group(2).strip()
    if op in _INT_CONST_MAP:
        return _INT_CONST_MAP[op]
    if op in ("bipush", "sipush"):
        tok = rest.split()[0] if rest else ""
        try:
            return int(tok)
        except ValueError:
            return None
    if op in ("ldc", "ldc_w"):
        im = _LDC_INT_RE.search(rest)
        if im:
            return int(im.group(1))
    return None


def _parse_float_instruction(line: str) -> float | None:
    m = _PUSH_FLOAT_RE.match(line)
    if not m:
        return None
    op, rest = m.group(1), m.group(2).strip()
    if op in _FLOAT_CONST_MAP:
        return _FLOAT_CONST_MAP[op]
    if op in ("ldc", "ldc_w"):
        fm = _LDC_FLOAT_RE.search(rest)
        if fm:
            return float(fm.group(1))
    return None


def _parse_ldc_string(line: str) -> str | None:
    if "ldc" not in line:
        return None
    m = _LDC_STR_RE.search(line)
    if not m:
        return None
    # javap emits Java escape sequences for special characters inside // String ...
    return m.group(1).strip()


def compute_possible_y_range(min_y: int, max_y: int) -> dict[str, int]:
    """Mirror WorldgenGTOreLayer.validateHeights and 9-layer regular overworld generation."""
    eff_max = max(max_y, min_y + 9)
    # WorldgenGTOreLayer: b = minY + random.nextInt(maxY - minY - 5), so b in [minY, eff_max - 6].
    # Nine attempt layers span b - 1 through b + 7.
    base_min = min_y
    base_max = eff_max - 6
    return {
        "config_min_y": min_y,
        "config_max_y": eff_max,
        "base_min_y": base_min,
        "base_max_y": base_max,
        "possible_min_y": base_min - 1,
        "possible_max_y": base_max + 7,
    }


def _extract_section(javap_text: str, marker: str) -> str:
    idx = javap_text.find(marker)
    return javap_text[idx:] if idx >= 0 else javap_text


def parse_dimension_defs(javap_text: str, extra_dim_ids: dict[str, int] | None = None) -> dict[str, dict[str, Any]]:
    """Parse galacticgreg.api.enums.DimensionDef <clinit> into enum_name -> metadata."""
    known_ids = dict(BASE_KNOWN_DIMENSION_IDS)
    if extra_dim_ids:
        known_ids.update(extra_dim_ids)

    clinit = _extract_section(javap_text, "static {};")
    result: dict[str, dict[str, Any]] = {}
    pending_strings: list[str] = []
    pending_dim_type = "Unknown"

    for line in clinit.splitlines():
        if "class galacticgreg/api/enums/DimensionDef" in line and "new " in line:
            pending_strings = []
            pending_dim_type = "Unknown"
            continue
        s = _parse_ldc_string(line)
        if s is not None:
            pending_strings.append(s)
            continue
        gs = _GETSTATIC_RE.match(line)
        if gs and "Enums$DimensionType." in gs.group(1):
            pending_dim_type = gs.group(1).rsplit(".", 1)[-1]
            continue
        ps = _PUTSTATIC_RE.match(line)
        if ps and "Lgalacticgreg/api/enums/DimensionDef;" in ps.group(2):
            enum_name = ps.group(1).rsplit(".", 1)[-1]
            dim_name = pending_strings[1] if len(pending_strings) >= 2 else (pending_strings[0] if pending_strings else enum_name)
            dim_id = known_ids.get(dim_name)
            if dim_id is None:
                dim_id = known_ids.get(enum_name)
            follows_default = pending_dim_type == "Planet" and dim_name not in ("EndAsteroids", "EndAsteroid", "Asteroids")
            result[enum_name] = {
                "enum_name": enum_name,
                "dimension_name": dim_name,
                "dimension_id": dim_id,
                "dimension_type": pending_dim_type,
                "follows_default_height": follows_default,
            }
            pending_strings = []
            pending_dim_type = "Unknown"
    return result


def parse_materials_id_map(javap_text: str) -> dict[str, int]:
    """Parse gregtech.api.enums.MaterialsIDMap constructor: r(int id, Materials mat)."""
    mapping: dict[str, int] = {}
    last_int: int | None = None
    last_mat: str | None = None
    for line in javap_text.splitlines():
        iv = _parse_int_instruction(line)
        if iv is not None:
            last_int = iv
            continue
        gs = _GETSTATIC_RE.match(line)
        if gs and "gregtech/api/enums/Materials." in gs.group(1):
            last_mat = gs.group(1).rsplit(".", 1)[-1]
            continue
        inv = _INVOKE_RE.match(line)
        if inv and inv.group(1).endswith(".r") or (inv and inv.group(1) == "r"):
            if last_int is not None and last_mat:
                mapping[last_mat] = last_int
            last_int = None
            last_mat = None
    return mapping


def parse_materials_init(javap_text: str) -> dict[str, dict[str, Any]]:
    """Parse gregtech.loaders.materials.MaterialsInit load*() methods for name, ore flag, and toolQuality."""
    # Map loadMethodName -> Materials field name from putstatic sites.
    method_to_field: dict[str, str] = {}
    last_load_fn: str | None = None
    for line in javap_text.splitlines():
        inv = _INVOKE_RE.match(line)
        if inv and inv.group(1).startswith("load") and "()Lgregtech/api/enums/Materials;" in inv.group(2):
            last_load_fn = inv.group(1)
            continue
        ps = _PUTSTATIC_RE.match(line)
        if ps and "gregtech/api/enums/Materials." in ps.group(1) and last_load_fn:
            field_name = ps.group(1).rsplit(".", 1)[-1]
            method_to_field[last_load_fn] = field_name
            last_load_fn = None

    materials: dict[str, dict[str, Any]] = {}
    cur_method: str | None = None
    cur: dict[str, Any] | None = None
    str_stack: list[str] = []
    int_stack: list[int] = []
    float_stack: list[float] = []

    def _flush() -> None:
        nonlocal cur_method, cur
        if cur_method and cur is not None:
            key = method_to_field.get(cur_method) or cur.get("name") or cur_method.removeprefix("load")
            if key:
                materials[key] = cur
        cur_method = None
        cur = None

    method_hdr_re = re.compile(r"^\s*(?:private|public|protected)?\s*static\s+gregtech\.api\.enums\.Materials\s+(load[A-Za-z0-9_]+)\(\);")

    for line in javap_text.splitlines():
        hm = method_hdr_re.match(line)
        if hm:
            _flush()
            cur_method = hm.group(1)
            cur = {
                "name": "",
                "default_local_name": "",
                "generates_ore": False,
                "tool_quality": 0,
                "tool_durability": 0,
                "tool_speed": 1.0,
            }
            str_stack.clear()
            int_stack.clear()
            float_stack.clear()
            continue

        if cur is None:
            continue

        s = _parse_ldc_string(line)
        if s is not None:
            str_stack.append(s)
            continue
        iv = _parse_int_instruction(line)
        if iv is not None:
            int_stack.append(iv)
            continue
        fv = _parse_float_instruction(line)
        if fv is not None:
            float_stack.append(fv)
            continue

        inv = _INVOKE_RE.match(line)
        if not inv:
            continue
        target = inv.group(1)
        if target.endswith("MaterialBuilder.setName") and str_stack:
            cur["name"] = str_stack.pop()
        elif target.endswith("MaterialBuilder.setDefaultLocalName") and str_stack:
            cur["default_local_name"] = str_stack.pop()
        elif target.endswith("MaterialBuilder.addOreItems"):
            cur["generates_ore"] = True
        elif target.endswith("MaterialBuilder.setMiningLevel") and int_stack:
            cur["tool_quality"] = int_stack.pop()
        elif target.endswith("MaterialBuilder.setTool") and len(int_stack) >= 2:
            # Verified from MaterialBuilder.setTool(int durability, int quality, float speed)
            quality = int_stack.pop()
            durability = int_stack.pop()
            speed = float_stack.pop() if float_stack else 1.0
            cur["tool_durability"] = durability
            cur["tool_quality"] = quality
            cur["tool_speed"] = speed
        elif target.endswith("MaterialBuilder.constructMaterial"):
            _flush()

    _flush()
    return materials


def parse_gt_ore_adapter(javap_text: str, gt_cfg: dict[str, Any] | None = None) -> dict[str, dict[str, Any]]:
    """Parse GTOreAdapter.init() to extract gregtech:gt.blockores2..7 stoneTypes slot tables."""
    cfg = gt_cfg or {}
    enabled_flags = {
        "BlackGranite": bool(cfg.get("enableBlackGraniteOres", True)),
        "RedGranite": bool(cfg.get("enableRedGraniteOres", True)),
        "Marble": bool(cfg.get("enableMarbleOres", True)),
        "Basalt": bool(cfg.get("enableBasaltOres", True)),
    }

    init_idx = javap_text.find("public void init();")
    section = javap_text[init_idx:] if init_idx >= 0 else javap_text
    end_idx = section.find("\n  public ", 20)
    if end_idx > 0:
        section = section[:end_idx]

    blocks: dict[str, dict[str, Any]] = {}
    cur_block_num: int | None = None
    cur_slots: dict[int, str] = {}
    last_slot_idx: int | None = None
    in_block = False

    for line in section.splitlines():
        if "class gregtech/common/blocks/GTBlockOre" in line and "new " in line:
            in_block = True
            cur_block_num = None
            cur_slots = {}
            last_slot_idx = None
            continue
        if not in_block:
            continue
        if "anewarray" in line and "StoneType" in line:
            last_slot_idx = None
            continue
        iv = _parse_int_instruction(line)
        if iv is not None:
            if cur_block_num is None:
                cur_block_num = iv
            else:
                last_slot_idx = iv
            continue
        gs = _GETSTATIC_RE.match(line)
        if gs and "gregtech/api/enums/StoneType." in gs.group(1) and last_slot_idx is not None:
            stone = gs.group(1).rsplit(".", 1)[-1]
            cur_slots[last_slot_idx] = stone
            continue
        inv = _INVOKE_RE.match(line)
        if inv and 'GTBlockOre."<init>"' in inv.group(1) and cur_block_num is not None:
            reg_name = f"gregtech:gt.blockores{cur_block_num}"
            max_slot = max(cur_slots.keys()) + 1 if cur_slots else 0
            stone_list = []
            for idx in range(max_slot):
                stone = cur_slots.get(idx)
                if stone is None:
                    stone_list.append(None)
                else:
                    stone_list.append(
                        {
                            "index": idx,
                            "stone_type": stone,
                            "zh_name": STONE_TYPE_ZH.get(stone, stone),
                            "enabled": enabled_flags.get(stone, True),
                            "is_ice": stone in ICE_STONE_TYPES,
                        }
                    )
            blocks[reg_name] = {
                "registry_name": reg_name,
                "block_index": cur_block_num,
                "stone_types": stone_list,
            }
            in_block = False
    return blocks


def parse_ore_mixes(javap_text: str, dim_defs: dict[str, dict[str, Any]]) -> list[dict[str, Any]]:
    """Parse gregtech.api.enums.OreMixes <clinit> into structured vein definitions."""
    clinit = _extract_section(javap_text, "static {};")
    veins: list[dict[str, Any]] = []

    cur: dict[str, Any] | None = None
    in_dim_array = False
    pending_dims: list[str] = []
    pending_strings: list[str] = []
    pending_ints: list[int] = []
    last_material: tuple[str, str] | None = None
    last_dim_enum: str | None = None
    pending_stone_cats: list[str] = []

    def _dim_entry(dim_key: str) -> dict[str, Any]:
        if dim_key in dim_defs:
            d = dim_defs[dim_key]
            return {
                "enum_name": d["enum_name"],
                "dimension_name": d["dimension_name"],
                "dimension_id": d["dimension_id"],
                "dimension_type": d["dimension_type"],
                "follows_default_height": d["follows_default_height"],
            }
        # Direct string dimension name (e.g., enableInDim("Overworld"))
        for d in dim_defs.values():
            if d["dimension_name"].lower() == dim_key.lower() or d["enum_name"].lower() == dim_key.lower():
                return {
                    "enum_name": d["enum_name"],
                    "dimension_name": d["dimension_name"],
                    "dimension_id": d["dimension_id"],
                    "dimension_type": d["dimension_type"],
                    "follows_default_height": d["follows_default_height"],
                }
        dim_id = BASE_KNOWN_DIMENSION_IDS.get(dim_key)
        return {
            "enum_name": dim_key,
            "dimension_name": dim_key,
            "dimension_id": dim_id,
            "dimension_type": "Unknown",
            "follows_default_height": dim_id in (0, -1, 7),
        }

    for line in clinit.splitlines():
        if "class gregtech/api/enums/OreMixes" in line and "new " in line:
            cur = {
                "enum_name": "",
                "key": "",
                "enabled_by_default": True,
                "min_y": 0,
                "max_y": 0,
                "weight": 0,
                "density": 0,
                "size": 0,
                "dimensions": [],
                "dimension_height_overrides": {},
                "components": {
                    "primary": None,
                    "secondary": None,
                    "between": None,
                    "sporadic": None,
                },
                "stone_categories": ["Stone"],
            }
            in_dim_array = False
            pending_dims = []
            pending_strings = []
            pending_ints = []
            last_material = None
            last_dim_enum = None
            pending_stone_cats = []
            continue

        if cur is None:
            continue

        if "anewarray" in line and ("DimensionDef" in line or "java/lang/String" in line):
            in_dim_array = True
            pending_dims = []
            continue

        s = _parse_ldc_string(line)
        if s is not None:
            if not cur["enum_name"]:
                cur["enum_name"] = s
            elif in_dim_array:
                pending_dims.append(s)
            else:
                pending_strings.append(s)
            continue

        iv = _parse_int_instruction(line)
        if iv is not None:
            if not in_dim_array:
                pending_ints.append(iv)
            continue

        gs = _GETSTATIC_RE.match(line)
        if gs:
            full_field = gs.group(1)
            field_type = gs.group(2)
            if "galacticgreg/api/enums/DimensionDef." in full_field:
                dim_enum = full_field.rsplit(".", 1)[-1]
                if in_dim_array:
                    pending_dims.append(dim_enum)
                else:
                    last_dim_enum = dim_enum
            elif "gregtech/api/enums/StoneCategory." in full_field:
                pending_stone_cats.append(full_field.rsplit(".", 1)[-1])
            elif any(
                full_field.startswith(p)
                for p in (
                    "gregtech/api/enums/Materials.",
                    "bartworks/",
                    "gtPlusPlus/",
                )
            ) or "IOreMaterial" in field_type or "Materials;" in field_type or "Werkstoff;" in field_type or "Material;" in field_type:
                owner, mat_name = full_field.rsplit(".", 1)
                last_material = (owner, mat_name)
            continue

        inv = _INVOKE_RE.match(line)
        if inv:
            method = inv.group(1)
            if method.endswith("OreMixBuilder.name") and pending_strings:
                cur["key"] = pending_strings.pop()
            elif method.endswith("OreMixBuilder.disabledByDefault"):
                cur["enabled_by_default"] = False
            elif method.endswith("OreMixBuilder.heightRange") and len(pending_ints) >= 2:
                max_y = pending_ints.pop()
                min_y = pending_ints.pop()
                cur["min_y"] = min_y
                cur["max_y"] = max_y
            elif method.endswith("OreMixBuilder.heightRangeOverride") and len(pending_ints) >= 2 and last_dim_enum:
                max_y = pending_ints.pop()
                min_y = pending_ints.pop()
                d_info = _dim_entry(last_dim_enum)
                cur["dimension_height_overrides"][d_info["dimension_name"]] = {
                    "enum_name": d_info["enum_name"],
                    "dimension_name": d_info["dimension_name"],
                    "dimension_id": d_info["dimension_id"],
                    **compute_possible_y_range(min_y, max_y),
                }
                last_dim_enum = None
            elif method.endswith("OreMixBuilder.weight") and pending_ints:
                cur["weight"] = pending_ints.pop()
            elif method.endswith("OreMixBuilder.density") and pending_ints:
                cur["density"] = pending_ints.pop()
            elif method.endswith("OreMixBuilder.size") and pending_ints:
                cur["size"] = pending_ints.pop()
            elif method.endswith("OreMixBuilder.enableInDim"):
                seen_names = {d["dimension_name"] for d in cur["dimensions"]}
                for d_key in pending_dims:
                    d_info = _dim_entry(d_key)
                    if d_info["dimension_name"] not in seen_names:
                        cur["dimensions"].append(d_info)
                        seen_names.add(d_info["dimension_name"])
                pending_dims = []
                in_dim_array = False
            elif method.endswith("OreMixBuilder.primary") and last_material:
                cur["components"]["primary"] = {"material_owner": last_material[0], "material_key": last_material[1]}
                last_material = None
            elif method.endswith("OreMixBuilder.secondary") and last_material:
                cur["components"]["secondary"] = {"material_owner": last_material[0], "material_key": last_material[1]}
                last_material = None
            elif method.endswith("OreMixBuilder.inBetween") and last_material:
                cur["components"]["between"] = {"material_owner": last_material[0], "material_key": last_material[1]}
                last_material = None
            elif method.endswith("OreMixBuilder.sporadic") and last_material:
                cur["components"]["sporadic"] = {"material_owner": last_material[0], "material_key": last_material[1]}
                last_material = None
            elif method.endswith("OreMixBuilder.stoneCategory") and pending_stone_cats:
                cur["stone_categories"] = list(dict.fromkeys(pending_stone_cats))
                pending_stone_cats = []
            continue

        ps = _PUTSTATIC_RE.match(line)
        if ps and "Lgregtech/api/enums/OreMixes;" in ps.group(2) and cur is not None:
            if not cur["enum_name"]:
                cur["enum_name"] = ps.group(1).rsplit(".", 1)[-1]
            if cur["key"]:
                cur["default_height"] = compute_possible_y_range(cur["min_y"], cur["max_y"])
                veins.append(cur)
            cur = None

    return veins


def _read_gt_cfg(game_dir: Path) -> dict[str, Any]:
    cfg_path = game_dir / "config/GregTech/GregTech.cfg"
    result: dict[str, Any] = {
        "activateHarvestLevelChange": False,
        "graniteHarvestLevel": 3,
        "maxHarvestLevel": 7,
        "enableBlackGraniteOres": True,
        "enableRedGraniteOres": True,
        "enableMarbleOres": True,
        "enableBasaltOres": True,
    }
    if not cfg_path.is_file():
        return result
    text = cfg_path.read_text(encoding="utf-8", errors="replace")
    for key in list(result.keys()):
        m = re.search(rf"[BI]:{re.escape(key)}\s*=\s*([^\r\n]+)", text)
        if m:
            val = m.group(1).strip()
            if isinstance(result[key], bool):
                result[key] = val.lower() == "true"
            else:
                try:
                    result[key] = int(val)
                except ValueError:
                    pass
    wg_path = game_dir / "config/GregTech/WorldGeneration.cfg"
    if wg_path.is_file():
        wg_text = wg_path.read_text(encoding="utf-8", errors="replace")
        for wg_key, out_key in (
            ("generateBlackGraniteOres", "enableBlackGraniteOres"),
            ("generateRedGraniteOres", "enableRedGraniteOres"),
            ("generateMarbleOres", "enableMarbleOres"),
            ("generateBasaltOres", "enableBasaltOres"),
        ):
            m = re.search(rf"B:{re.escape(wg_key)}\s*=\s*(true|false)", wg_text, re.IGNORECASE)
            if m:
                result[out_key] = m.group(1).lower() == "true"
    return result


def _read_instance_dimension_ids(game_dir: Path) -> dict[str, int]:
    """Read optional mod dimension IDs from local instance configs (never fabricating unknown IDs)."""
    found: dict[str, int] = dict(BASE_KNOWN_DIMENSION_IDS)
    tf_cfg = game_dir / "config/TwilightForest.cfg"
    if tf_cfg.is_file():
        m = re.search(r"I:dimensionID\s*=\s*(-?\d+)", tf_cfg.read_text(encoding="utf-8", errors="replace"))
        if m:
            found["Twilight Forest"] = int(m.group(1))
    gc_dir = game_dir / "config/Galacticraft"
    if gc_dir.is_dir():
        patterns = {
            "Moon": r"I:dimensionIDMoon\s*=\s*(-?\d+)",
            "Mars": r"I:dimensionIDMars\s*=\s*(-?\d+)",
            "Asteroids": r"I:dimensionIDAsteroids\s*=\s*(-?\d+)",
        }
        for cfg_file in gc_dir.glob("*.conf"):
            txt = cfg_file.read_text(encoding="utf-8", errors="replace")
            for name, pat in patterns.items():
                m = re.search(pat, txt)
                if m:
                    found[name] = int(m.group(1))
    return found


def _load_zh_translations(
    game_dir: Path,
    vp_labels_path: Path | None,
    item_catalog_path: Path | None,
    mat_id_map: dict[str, int],
) -> tuple[dict[str, str], dict[str, str]]:
    """Collect Chinese names for ore.mix.* veins and GT materials from local lang files and item catalog."""
    vein_zh: dict[str, str] = {}
    mat_zh: dict[str, str] = {}

    if vp_labels_path and vp_labels_path.is_file():
        try:
            raw = json.loads(vp_labels_path.read_text(encoding="utf-8"))
            if isinstance(raw, dict):
                vein_zh.update({str(k): str(v) for k, v in raw.items()})
        except (OSError, ValueError):
            pass

    lang_candidates = [
        game_dir / "config/txloader/load/VisualProspecting[gregtech]/lang/zh_CN.lang",
        game_dir / "config/txloader/load/GregTech[gregtech]/lang/zh_CN.lang",
        game_dir / "config/txloader/load/GregTech[bartworks]/lang/zh_CN.lang",
        game_dir / "config/txloader/load/GregTech[miscutils]/lang/zh_CN.lang",
        game_dir / "config/txloader/forceload/____gtnhoverridenames/lang/zh_CN.lang",
    ]
    for lp in lang_candidates:
        if not lp.is_file():
            continue
        for line in lp.read_text(encoding="utf-8-sig", errors="replace").splitlines():
            key, sep, val = line.partition("=")
            if not sep:
                continue
            key, val = key.strip(), val.strip()
            if not val:
                continue
            if key.startswith("ore.mix.") and key not in vein_zh:
                vein_zh[key] = val
            elif key.startswith("gtpp.material."):
                mkey = key[len("gtpp.material.") :]
                mat_zh[mkey.lower()] = val
            elif key.startswith("Material.") and "." not in key[len("Material.") :]:
                mkey = key[len("Material.") :]
                mat_zh.setdefault(mkey.lower(), val)
            elif key.startswith("bw.werkstoff.") and key.endswith(".name"):
                pass

    # Extract clean Chinese material names from already-verified GT item catalog (gt.metaitem.01 dust/ingot/crushed/gem).
    if item_catalog_path and item_catalog_path.is_file():
        try:
            cat = json.loads(item_catalog_path.read_text(encoding="utf-8"))
            entries = cat.get("entries") or []
            by_meta: dict[int, str] = {}
            for e in entries:
                reg = e.get("name") or e.get("registry_name")
                if reg == "gregtech:gt.metaitem.01":
                    dmg = e.get("damage")
                    dn = e.get("plain") or e.get("display_name") or e.get("nbt")
                    if isinstance(dmg, int) and isinstance(dn, str) and dn:
                        by_meta[dmg] = dn
            id_to_mat = {mid: name for name, mid in mat_id_map.items()}
            for mid, name in id_to_mat.items():
                if name.lower() in mat_zh:
                    continue
                # Prefer dust (2000 + id -> "<材>粉"), then crushed (5000 + id -> "粉碎<材>矿石"),
                # then ingot (11000 + id -> "<材>锭"), then gem (8000 + id).
                dust = by_meta.get(2000 + mid)
                if dust and dust.endswith("粉") and len(dust) > 1:
                    mat_zh[name.lower()] = dust[:-1]
                    continue
                if dust and len(dust) > 1 and any("\u4e00" <= ch <= "\u9fff" for ch in dust):
                    mat_zh[name.lower()] = dust
                    continue
                crushed = by_meta.get(5000 + mid)
                if crushed and crushed.startswith("粉碎") and crushed.endswith("矿石") and len(crushed) > 4:
                    mat_zh[name.lower()] = crushed[2:-2]
                    continue
                ingot = by_meta.get(11000 + mid)
                if ingot and ingot.endswith("锭") and len(ingot) > 1:
                    mat_zh[name.lower()] = ingot[:-1]
                    continue
                gem = by_meta.get(8000 + mid)
                if gem and len(gem) > 1:
                    mat_zh[name.lower()] = gem
        except (OSError, ValueError):
            pass

    return vein_zh, mat_zh


def _find_gregtech_jar(game_dir: Path) -> Path:
    mods_dir = game_dir / "mods"
    if not mods_dir.is_dir():
        raise FileNotFoundError(f"Mods directory not found: {mods_dir}")
    jars = sorted(mods_dir.glob("gregtech-*.jar"))
    if not jars:
        raise FileNotFoundError(f"No gregtech-*.jar found under {mods_dir}")
    return jars[0]


def _find_javap(explicit: Path | None) -> Path:
    if explicit and explicit.is_file():
        return explicit
    if DEFAULT_JAVAP.is_file():
        return DEFAULT_JAVAP
    found = shutil.which("javap")
    if found:
        return Path(found)
    raise FileNotFoundError("javap executable not found; pass --javap")


def _run_javap(javap_path: Path, jar_path: Path, class_name: str, tmp_dir: Path) -> str:
    tmp_dir.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ)
    env["TEMP"] = env["TMP"] = env["TMPDIR"] = str(tmp_dir)
    cmd = [
        str(javap_path),
        f"-J-Djava.io.tmpdir={tmp_dir}",
        "-J-XX:-UsePerfData",
        "-p",
        "-c",
        "-classpath",
        str(jar_path),
        class_name,
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", env=env, check=False)
    if proc.returncode != 0:
        raise RuntimeError(f"javap failed for {class_name}: {proc.stderr.strip()}")
    return proc.stdout


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def build_catalog_from_javap(
    *,
    ore_mixes_javap: str,
    dim_defs_javap: str,
    materials_id_javap: str,
    materials_init_javap: str,
    ore_adapter_javap: str,
    vein_zh: dict[str, str],
    mat_zh: dict[str, str],
    gt_cfg: dict[str, Any] | None = None,
    extra_dim_ids: dict[str, int] | None = None,
    source_meta: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """Pure deterministic builder from disassembled bytecode texts (easy to unit test offline)."""
    cfg = gt_cfg or {"activateHarvestLevelChange": False, "maxHarvestLevel": 7}
    max_harvest_level = int(cfg.get("maxHarvestLevel", 7))

    dim_defs = parse_dimension_defs(dim_defs_javap, extra_dim_ids=extra_dim_ids)
    mat_id_map = parse_materials_id_map(materials_id_javap)
    mat_init = parse_materials_init(materials_init_javap)
    ore_blocks = parse_gt_ore_adapter(ore_adapter_javap, gt_cfg=cfg)
    raw_veins = parse_ore_mixes(ore_mixes_javap, dim_defs)

    # Assemble canonical material dictionary.
    materials: dict[str, dict[str, Any]] = {}
    materials_by_id: dict[str, str] = {}
    missing_mat_zh: list[str] = []

    all_mat_names = sorted(set(mat_id_map.keys()) | set(mat_init.keys()))
    for name in all_mat_names:
        mid = mat_id_map.get(name)
        info = mat_init.get(name, {})
        en_name = info.get("default_local_name") or info.get("name") or name
        zh_name = mat_zh.get(name.lower()) or mat_zh.get(en_name.lower()) or ""
        tool_q = int(info.get("tool_quality", 0))
        gen_ore = bool(info.get("generates_ore", False))
        harvest_big = max(0, min(max_harvest_level, tool_q))
        harvest_small = max(0, min(max_harvest_level, tool_q - 1))
        if gen_ore and not zh_name:
            missing_mat_zh.append(name)
        materials[name] = {
            "key": name,
            "meta_id": mid,
            "en_name": en_name,
            "zh_name": zh_name or en_name,
            "has_zh": bool(zh_name),
            "generates_ore": gen_ore,
            "tool_quality": tool_q,
            "ore_harvest_level": harvest_big,
            "small_ore_harvest_level": harvest_small,
        }
        if mid is not None:
            materials_by_id[str(mid)] = name

    # Assemble veins with deduplication, conflict recording, and component enrichment.
    veins_by_key: dict[str, dict[str, Any]] = {}
    conflicts: list[dict[str, Any]] = []
    missing_vein_zh: list[str] = []
    missing_component_materials: list[str] = []

    for rv in raw_veins:
        key = rv["key"]
        if key in veins_by_key:
            conflicts.append({"kind": "duplicate_vein_key", "key": key, "enum_name": rv["enum_name"]})
            continue
        zh_label = vein_zh.get(key) or ""
        if not zh_label:
            missing_vein_zh.append(key)

        enriched_components: dict[str, dict[str, Any] | None] = {}
        for role in ("primary", "secondary", "between", "sporadic"):
            comp = rv["components"].get(role)
            if not comp:
                enriched_components[role] = None
                continue
            mkey = comp["material_key"]
            mowner = comp["material_owner"]
            if mkey in materials:
                m = materials[mkey]
                enriched_components[role] = {
                    "material_key": mkey,
                    "material_owner": mowner,
                    "meta_id": m["meta_id"],
                    "en_name": m["en_name"],
                    "zh_name": m["zh_name"],
                    "ore_harvest_level": m["ore_harvest_level"],
                }
            else:
                comp_zh = mat_zh.get(mkey.lower()) or mkey
                missing_component_materials.append(f"{mowner}.{mkey}")
                enriched_components[role] = {
                    "material_key": mkey,
                    "material_owner": mowner,
                    "meta_id": None,
                    "en_name": mkey,
                    "zh_name": comp_zh,
                    "ore_harvest_level": None,
                }

        dims_sorted = sorted(rv["dimensions"], key=lambda d: (d["dimension_id"] is None, d["dimension_id"] or 0, d["dimension_name"]))
        overrides_sorted = {k: rv["dimension_height_overrides"][k] for k in sorted(rv["dimension_height_overrides"])}

        veins_by_key[key] = {
            "key": key,
            "enum_name": rv["enum_name"],
            "zh_name": zh_label or key,
            "has_zh": bool(zh_label),
            "enabled_by_default": rv["enabled_by_default"],
            "weight": rv["weight"],
            "density": rv["density"],
            "size": rv["size"],
            "default_height": rv["default_height"],
            "dimensions": dims_sorted,
            "dimension_height_overrides": overrides_sorted,
            "components": enriched_components,
            "stone_categories": sorted(rv["stone_categories"]),
        }

    vein_list = [veins_by_key[k] for k in sorted(veins_by_key.keys())]
    unknown_dim_ids = sorted(
        d["dimension_name"] for d in dim_defs.values() if d["dimension_id"] is None
    )

    return {
        "schema_version": CATALOG_SCHEMA_VERSION,
        "meta": {
            "generated_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "language": "zh_CN",
            **(source_meta or {}),
            "gt_config": cfg,
            "generation_formula": {
                "regular_planet": "b = minY + nextInt(max(maxY, minY + 9) - minY - 5); 9 layers from b-1 to b+7 (secondary b-1..b+2, between b+2..b+5, primary b+4..b+7, sporadic throughout)",
                "warning": "Server configs may override heights or enabled dimensions; asteroid/non-standard dimensions may ignore default height ranges.",
            },
            "stats": {
                "total_veins": len(vein_list),
                "enabled_by_default_veins": sum(1 for v in vein_list if v["enabled_by_default"]),
                "overworld_veins": sum(1 for v in vein_list if any(d["dimension_id"] == 0 for d in v["dimensions"])),
                "veins_with_dim_height_overrides": sum(1 for v in vein_list if v["dimension_height_overrides"]),
                "total_gt_materials": len(materials),
                "gt_ore_materials": sum(1 for m in materials.values() if m["generates_ore"]),
                "gt_ore_blocks": len(ore_blocks),
                "missing_vein_zh_count": len(missing_vein_zh),
                "missing_ore_material_zh_count": len(missing_mat_zh),
                "non_gt_component_materials_count": len(set(missing_component_materials)),
                "unknown_dimension_id_count": len(unknown_dim_ids),
                "conflict_count": len(conflicts),
            },
            "missing_vein_zh": sorted(missing_vein_zh),
            "unknown_dimension_ids": unknown_dim_ids,
            "non_gt_component_materials": sorted(set(missing_component_materials)),
            "conflicts": conflicts,
        },
        "dimensions": {k: dim_defs[k] for k in sorted(dim_defs.keys())},
        "ore_blocks": {k: ore_blocks[k] for k in sorted(ore_blocks.keys())},
        "materials": materials,
        "materials_by_id": materials_by_id,
        "veins": vein_list,
    }


def build_from_game_dir(
    game_dir: Path,
    output_path: Path,
    vp_labels_path: Path | None = DEFAULT_VP_LABELS,
    item_catalog_path: Path | None = DEFAULT_ITEM_CATALOG,
    javap_path: Path | None = None,
    tmp_dir: Path | None = None,
) -> dict[str, Any]:
    gt_jar = _find_gregtech_jar(game_dir)
    javap = _find_javap(javap_path)
    work_tmp = tmp_dir or (Path(__file__).resolve().parents[1] / ".research/mining/tmp")
    work_tmp.mkdir(parents=True, exist_ok=True)

    ore_mixes_jp = _run_javap(javap, gt_jar, "gregtech.api.enums.OreMixes", work_tmp)
    dim_defs_jp = _run_javap(javap, gt_jar, "galacticgreg.api.enums.DimensionDef", work_tmp)
    mat_id_jp = _run_javap(javap, gt_jar, "gregtech.api.enums.MaterialsIDMap", work_tmp)
    mat_init_jp = _run_javap(javap, gt_jar, "gregtech.loaders.materials.MaterialsInit", work_tmp)
    ore_adapter_jp = _run_javap(javap, gt_jar, "gregtech.common.ores.GTOreAdapter", work_tmp)

    gt_cfg = _read_gt_cfg(game_dir)
    extra_dim_ids = _read_instance_dimension_ids(game_dir)
    mat_id_map = parse_materials_id_map(mat_id_jp)
    vein_zh, mat_zh = _load_zh_translations(game_dir, vp_labels_path, item_catalog_path, mat_id_map)

    catalog = build_catalog_from_javap(
        ore_mixes_javap=ore_mixes_jp,
        dim_defs_javap=dim_defs_jp,
        materials_id_javap=mat_id_jp,
        materials_init_javap=mat_init_jp,
        ore_adapter_javap=ore_adapter_jp,
        vein_zh=vein_zh,
        mat_zh=mat_zh,
        gt_cfg=gt_cfg,
        extra_dim_ids=extra_dim_ids,
        source_meta={
            "modpack_dir_name": game_dir.name,
            "gregtech_jar": gt_jar.name,
            "gregtech_sha256": _sha256_file(gt_jar),
            "vp_labels_used": bool(vp_labels_path and vp_labels_path.is_file()),
            "item_catalog_used": bool(item_catalog_path and item_catalog_path.is_file()),
        },
    )

    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(json.dumps(catalog, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return catalog


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Build GTNH GregTech ore vein & GTBlockOre catalog.")
    parser.add_argument("--game-dir", type=Path, default=DEFAULT_GAME_DIR)
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT)
    parser.add_argument("--vp-labels", type=Path, default=DEFAULT_VP_LABELS)
    parser.add_argument("--item-catalog", type=Path, default=DEFAULT_ITEM_CATALOG)
    parser.add_argument("--javap", type=Path, default=None)
    parser.add_argument("--tmp-dir", type=Path, default=None)
    args = parser.parse_args(argv)

    catalog = build_from_game_dir(
        game_dir=args.game_dir,
        output_path=args.output,
        vp_labels_path=args.vp_labels,
        item_catalog_path=args.item_catalog,
        javap_path=args.javap,
        tmp_dir=args.tmp_dir,
    )
    st = catalog["meta"]["stats"]
    print(f"Ore vein catalog written: {args.output}")
    print(
        f"Veins: total={st['total_veins']}, enabled={st['enabled_by_default_veins']}, "
        f"overworld={st['overworld_veins']}, dim_overrides={st['veins_with_dim_height_overrides']}, "
        f"missing_zh={st['missing_vein_zh_count']}, conflicts={st['conflict_count']}"
    )
    print(
        f"Materials: total={st['total_gt_materials']}, generates_ore={st['gt_ore_materials']}, "
        f"ore_blocks={st['gt_ore_blocks']}, unknown_dim_ids={st['unknown_dimension_id_count']}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
