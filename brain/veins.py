"""VisualProspecting live vein search + offline GregTech ore vein knowledge lookup."""

from __future__ import annotations

import json
import math
from functools import lru_cache
from pathlib import Path
from typing import Any

from brain.llm import ToolSpec
from brain.ore_catalog import OreVeinCatalog

SPEC = ToolSpec(
    "find_ore_veins",
    "查本次连接收到的 VisualProspecting 矿脉标记，含同队历史和实时发现。支持按矿脉名查，也支持按成分反查（如查'铁矿石'可命中含 Iron 的铜脉/磁铁脉，不会误把黄铁矿当铁）。"
    "默认未标枯竭、同维度优先。只有中心 X/Z，没有实测 Y、发现人或实际剩余量（附带的 GT 配置高度仅为参考）。空结果不代表无矿。别对外泄露队伍坐标。",
    {
        "type": "object",
        "properties": {
            "query": {"type": "string", "description": "中文矿脉名、成分材料名（如 铁/铜/黄铜矿/Iron）或 ore.mix.* 键，留空列出附近矿脉"},
            "dimension": {"type": "integer", "description": "可选维度 ID，如主世界 0"},
            "include_depleted": {"type": "boolean", "description": "包含标记枯竭的矿脉"},
            "limit": {"type": "integer", "description": "1 到 30，默认 6"},
        },
    },
)

LOOKUP_SPEC = ToolSpec(
    "lookup_ore_vein",
    "纯离线只读查 GTNH 2.9.3 矿脉生成知识（不需进服）：支持按矿脉名或成分材料精确反查，返回主/次/夹层/零星原矿、默认配置高度、常规 9 层可能出现 Y 范围、维度高度覆盖和注意事项。不编造实服矿点。",
    {
        "type": "object",
        "properties": {
            "query": {"type": "string", "description": "矿脉名（如 铜/煤/ore.mix.copper）或材料名（如 铁/黄铜矿/Iron），留空列出矿脉"},
            "dimension": {"type": "integer", "description": "可选维度 ID（如主世界 0，下界 -1，暮色森林 7）"},
            "dimension_name": {"type": "string", "description": "可选维度英文名（如 Overworld, Twilight Forest, Moon）"},
            "limit": {"type": "integer", "description": "1 到 30，默认 8"},
        },
    },
)


@lru_cache(maxsize=1)
def labels() -> dict[str, str]:
    try:
        data = json.loads((Path(__file__).resolve().parents[1] / "data/local/vp.zh_CN.json").read_text("utf-8"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


@lru_cache(maxsize=1)
def vein_catalog() -> tuple[OreVeinCatalog | None, str]:
    path = Path(__file__).resolve().parents[1] / "data/local/gtnh-2.9.3-zh_CN.veins.json"
    return OreVeinCatalog.load_optional(path)


def lookup_knowledge(args: dict[str, Any], catalog: OreVeinCatalog | None = None) -> dict[str, Any]:
    """Offline read-only ore vein knowledge query (degrades cleanly if catalog missing)."""
    status = "loaded"
    if catalog is None:
        catalog, status = vein_catalog()
    if catalog is None:
        return {
            "ok": False,
            "catalog_loaded": False,
            "error": status,
            "hint": "请先运行 python -B tools/build_ore_vein_catalog.py 生成 data/local/gtnh-2.9.3-zh_CN.veins.json。",
        }
    query = str(args.get("query") or "").strip()
    dim = int(args["dimension"]) if args.get("dimension") is not None else None
    dim_name = str(args.get("dimension_name") or "").strip() or None
    limit = min(30, max(1, int(args.get("limit", 8))))
    return catalog.lookup(query=query, dimension_id=dim, dimension_name=dim_name, limit=limit)


def search(bridge: Any, args: dict[str, Any], catalog: OreVeinCatalog | None = None) -> dict[str, Any]:
    query_raw = str(args.get("query") or "").strip()
    query = query_raw.casefold()
    needle = query.removesuffix("矿脉").removesuffix("矿").strip() or query
    dimension = args.get("dimension")
    limit = min(30, max(1, int(args.get("limit", 6))))
    names = labels()
    cat_status = "loaded"
    if catalog is None:
        catalog, cat_status = vein_catalog()
    exact_mats = catalog.resolve_exact_materials(query_raw) if (catalog is not None and query_raw) else set()

    pos = bridge.get_state().get("position") or {}
    page = bridge.get_veins()
    if not page.get("ok") or "veins" not in page:
        return {"ok": False, "error": page.get("error", "vp_unavailable")}
    status = {k: v for k, v in page.items() if k not in ("veins", "offset")}
    matches: list[dict[str, Any]] = []
    offset = 0
    while True:
        if page.get("revision") != status.get("revision") or page.get("offset") != offset:
            return {"ok": False, "error": "vp_index_changed_retry"}
        for row in page["veins"]:
            if dimension is not None and row["dimension"] != int(dimension):
                continue
            if row["depleted"] and not args.get("include_depleted"):
                continue
            vkey = str(row["name"])
            label = names.get(vkey, vkey)
            vein_info = catalog.veins_by_key.get(vkey) if catalog is not None else None

            match_reasons: list[str] = []
            if query_raw:
                if vein_info is not None and catalog is not None:
                    match_reasons = catalog.match_vein(vein_info, query_raw, exact_materials=exact_mats)
                    # Preserve backward compatibility for custom/synthetic VP labels when catalog has no match.
                    if not match_reasons and not exact_mats:
                        if needle in vkey.casefold() or needle in label.casefold():
                            match_reasons = [f"矿脉名:{label}"]
                    elif not match_reasons and label.casefold() == needle:
                        match_reasons = [f"矿脉名:{label}"]
                else:
                    if needle in vkey.casefold() or needle in label.casefold():
                        match_reasons = [f"矿脉名:{label}"]
                if not match_reasons:
                    continue

            distance = None
            if row["dimension"] == pos.get("dimension") and pos.get("x") is not None and pos.get("z") is not None:
                distance = round(math.hypot(row["x"] - pos["x"], row["z"] - pos["z"]), 1)

            entry: dict[str, Any] = dict(row, label=label, horizontal_distance=distance)
            if match_reasons:
                entry["match_reasons"] = match_reasons
            if vein_info is not None and catalog is not None:
                h = catalog.height_for_dimension(vein_info, dimension_id=int(row["dimension"]))
                comps = vein_info.get("components") or {}
                comp_parts = [
                    f"{role_zh}:{(comps[r].get('zh_name') or comps[r].get('material_key'))}"
                    for r, role_zh in (("primary", "主"), ("secondary", "次"), ("between", "夹"), ("sporadic", "零"))
                    if comps.get(r)
                ]
                entry["components_summary"] = " ".join(comp_parts)
                entry["gt_config_y"] = [h.get("config_min_y"), h.get("config_max_y")]
                entry["gt_possible_y"] = (
                    [h.get("possible_min_y"), h.get("possible_max_y")]
                    if h.get("possible_min_y") is not None
                    else None
                )
                entry["height_is_override"] = bool(h.get("is_override"))
                entry["follows_default_height"] = h.get("follows_default_height")
            elif catalog is not None:
                entry["catalog_note"] = "unknown_vein_key_in_catalog"

            matches.append(entry)
        offset += len(page["veins"])
        if offset >= status["total"]:
            break
        if not page["veins"] or offset >= 65536:
            return {"ok": False, "error": "vp_incomplete_page"}
        page = bridge.get_veins(offset=offset)

    matches.sort(
        key=lambda v: (
            v["horizontal_distance"] is None,
            v["horizontal_distance"] or 0,
            v["dimension"],
            v["x"],
            v["z"],
        )
    )
    if status["total"]:
        view = "markers_received"
    elif status.get("invalid") or status.get("unknown_type") is not None:
        view = "decode_incomplete"
    elif status.get("packets_received"):
        view = "no_markers_received"
    else:
        view = "no_vp_packets"
    return dict(
        status,
        status=view,
        matching=len(matches),
        veins=matches[:limit],
        current_dimension=pos.get("dimension"),
        labels_loaded=bool(names),
        vein_catalog_loaded=catalog is not None,
        vein_catalog_status=cat_status,
        resolved_materials=sorted(exact_mats),
    )
