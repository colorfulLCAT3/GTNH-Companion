#!/usr/bin/env python3
"""Build a compact UTF-8 Chinese GTNH quest tree catalog from BetterQuesting DefaultQuests.json.gz and zh_CN.lang."""

from __future__ import annotations

import argparse
import base64
import gzip
import json
import re
import struct
import sys
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

QUEST_CATALOG_SCHEMA_VERSION = 1
QUEST_CATALOG_FORMAT = "gtnh-companion-quest-catalog"

_MC_FMT_RE = re.compile(r"§[0-9a-fk-orA-FK-OR]")
_BQ_TAG_RE = re.compile(r"\[/?(?:url|warn|note|quest|img)[^\]]*\]", re.IGNORECASE)
_WS_RE = re.compile(r"\s+")


def encode_uuid_pair(high: int, low: int) -> tuple[str, str]:
    """Convert BetterQuesting signed int64 (high, low) to (canonical_uuid, b64_lang_key)."""
    raw = struct.pack(">qq", int(high), int(low))
    canon = str(uuid.UUID(bytes=raw))
    b64 = base64.urlsafe_b64encode(raw).decode("ascii").rstrip("=")
    return canon, b64


def clean_quest_text(raw: str, max_len: int = 320) -> str:
    """Strip Minecraft formatting codes, BetterQuesting BB tags, and normalize whitespace."""
    if not raw:
        return ""
    text = raw.replace("%n", " ").replace("\\n", " ").replace("\r", " ").replace("\n", " ")
    text = _MC_FMT_RE.sub("", text)
    text = _BQ_TAG_RE.sub("", text)
    text = text.replace("§", "")
    text = _WS_RE.sub(" ", text).strip()
    if len(text) > max_len:
        text = text[: max_len - 1].rstrip() + "…"
    return text


def parse_lang_file(path: Path) -> dict[str, str]:
    """Parse a Minecraft 1.7.10 .lang key=value file."""
    translations: dict[str, str] = {}
    if not path.is_file():
        return translations
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        s = line.strip()
        if not s or s.startswith("#") or "=" not in s:
            continue
        k, v = s.split("=", 1)
        translations[k.strip()] = v.strip()
    return translations


def load_item_name_map(catalog_path: Path | None) -> dict[tuple[str, int], str]:
    """Load (registry_name, damage) -> Chinese display name from our offline item catalog."""
    mapping: dict[tuple[str, int], str] = {}
    if catalog_path is None or not catalog_path.is_file():
        return mapping
    data = json.loads(catalog_path.read_text(encoding="utf-8"))
    for entry in data.get("entries", []):
        name = entry.get("name")
        dmg = entry.get("damage")
        display = entry.get("plain") or entry.get("nbt")
        if name and isinstance(dmg, int) and display:
            mapping[(name, dmg)] = str(display)
    return mapping


def _format_item_req(item: dict[str, Any], item_names: dict[tuple[str, int], str]) -> str:
    reg_id = str(item.get("id:8") or "").strip()
    dmg = int(item.get("Damage:2", 0) or 0)
    count = int(item.get("Count:3", 1) or 1)
    ore = str(item.get("OreDict:8") or "").strip()

    label = item_names.get((reg_id, dmg))
    if not label and dmg == 32767:
        label = item_names.get((reg_id, 0))
    if not label:
        label = ore or reg_id or "unknown"
    return f"{label} x{count}" if count > 1 else label


def _extract_tasks(quest_obj: dict[str, Any], item_names: dict[tuple[str, int], str]) -> list[dict[str, Any]]:
    tasks_raw = quest_obj.get("tasks:9") or {}
    out: list[dict[str, Any]] = []
    for _, task in sorted(tasks_raw.items(), key=lambda kv: int(kv[0].split(":")[0]) if kv[0].split(":")[0].isdigit() else 0):
        tid = str(task.get("taskID:8") or "unknown")
        short_type = tid.split(":", 1)[-1]
        if short_type in ("retrieval", "optional_retrieval", "crafting"):
            req_items = task.get("requiredItems:9") or {}
            items_summary = [
                _format_item_req(it, item_names)
                for _, it in sorted(req_items.items(), key=lambda kv: int(kv[0].split(":")[0]) if kv[0].split(":")[0].isdigit() else 0)
            ]
            entry: dict[str, Any] = {"type": short_type, "items": items_summary}
            if task.get("consume:1"):
                entry["consume"] = True
            out.append(entry)
        elif short_type == "fluid":
            req_fluids = task.get("requiredFluids:9") or {}
            fluids = [
                f"{fl.get('FluidName:8', '?')} {fl.get('Amount:3', 0)}mB"
                for fl in req_fluids.values()
            ]
            out.append({"type": "fluid", "fluids": fluids})
        elif short_type == "hunt":
            out.append(
                {
                    "type": "hunt",
                    "target": str(task.get("target:8") or "?"),
                    "count": int(task.get("required:3", 1) or 1),
                }
            )
        elif short_type == "location":
            out.append(
                {
                    "type": "location",
                    "name": clean_quest_text(str(task.get("name:8") or ""), max_len=80),
                    "dimension": int(task.get("dimension:3", 0) or 0),
                }
            )
        elif short_type == "checkbox":
            out.append({"type": "checkbox"})
        else:
            out.append({"type": short_type})
    return out


def build_quest_catalog(
    default_quests_data: dict[str, Any],
    lang_map: dict[str, str],
    item_names: dict[tuple[str, int], str],
    modpack_version: str = "2.9.3",
    language: str = "zh_CN",
    generated_at_utc: str | None = None,
) -> dict[str, Any]:
    """Convert parsed DefaultQuests JSON + lang dict + item name map into compact catalog."""
    qdb = default_quests_data.get("questDatabase:9") or {}
    qlines = default_quests_data.get("questLines:9") or {}

    chapters: list[dict[str, Any]] = []
    quest_to_chapter: dict[str, str] = {}

    raw_lines = list(qlines.values())
    raw_lines.sort(key=lambda ln: (int(ln.get("order:3", 9999)), int(ln.get("questLineIDHigh:4", 0)), int(ln.get("questLineIDLow:4", 0))))

    for ln in raw_lines:
        line_uuid, line_b64 = encode_uuid_pair(ln.get("questLineIDHigh:4", 0), ln.get("questLineIDLow:4", 0))
        props = (ln.get("properties:10") or {}).get("betterquesting:10") or {}
        zh_name = lang_map.get(f"betterquesting.questline.{line_b64}.name")
        zh_desc = lang_map.get(f"betterquesting.questline.{line_b64}.desc")
        name = clean_quest_text(zh_name or str(props.get("name:8") or line_b64), max_len=100)
        desc = clean_quest_text(zh_desc or str(props.get("desc:8") or ""), max_len=240)

        q_entries = list((ln.get("quests:9") or {}).values())
        q_entries.sort(key=lambda e: (int(e.get("x:3", 0)), int(e.get("y:3", 0)), int(e.get("questIDLow:4", 0))))
        q_ids: list[str] = []
        for qe in q_entries:
            q_uuid, _ = encode_uuid_pair(qe.get("questIDHigh:4", 0), qe.get("questIDLow:4", 0))
            q_ids.append(q_uuid)
            quest_to_chapter.setdefault(q_uuid, line_uuid)

        chapters.append(
            {
                "id": line_uuid,
                "b64": line_b64,
                "order": int(ln.get("order:3", 0)),
                "name": name,
                "desc": desc,
                "visibility": str(props.get("visibility:8") or "NORMAL"),
                "quest_ids": q_ids,
            }
        )

    quests: dict[str, dict[str, Any]] = {}
    translated_quests = 0
    for q in qdb.values():
        q_uuid, q_b64 = encode_uuid_pair(q.get("questIDHigh:4", 0), q.get("questIDLow:4", 0))
        props = (q.get("properties:10") or {}).get("betterquesting:10") or {}
        zh_name = lang_map.get(f"betterquesting.quest.{q_b64}.name")
        zh_desc = lang_map.get(f"betterquesting.quest.{q_b64}.desc")
        if zh_name:
            translated_quests += 1

        name = clean_quest_text(zh_name or str(props.get("name:8") or q_b64), max_len=120)
        desc = clean_quest_text(zh_desc or str(props.get("desc:8") or ""), max_len=320)

        prereqs: list[str] = []
        for pr in (q.get("preRequisites:9") or {}).values():
            p_uuid, _ = encode_uuid_pair(pr.get("questIDHigh:4", 0), pr.get("questIDLow:4", 0))
            if p_uuid not in prereqs:
                prereqs.append(p_uuid)
        prereqs.sort()

        quests[q_uuid] = {
            "id": q_uuid,
            "b64": q_b64,
            "chapter_id": quest_to_chapter.get(q_uuid, ""),
            "name": name,
            "desc": desc,
            "prereqs": prereqs,
            "logic": str(props.get("questLogic:8") or "AND"),
            "visibility": str(props.get("visibility:8") or "NORMAL"),
            "is_main": bool(props.get("isMain:1", 0)),
            "repeat_time": int(props.get("repeatTime:3", -1)),
            "tasks": _extract_tasks(q, item_names),
        }

    # Sort quests deterministically by ID.
    ordered_quests = {k: quests[k] for k in sorted(quests.keys())}

    return {
        "schema_version": QUEST_CATALOG_SCHEMA_VERSION,
        "format": QUEST_CATALOG_FORMAT,
        "generated_at_utc": generated_at_utc or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "modpack": {"name": "GTNH", "version": modpack_version, "language": language},
        "stats": {
            "chapter_count": len(chapters),
            "quest_count": len(ordered_quests),
            "translated_quest_names": translated_quests,
        },
        "chapters": chapters,
        "quests": ordered_quests,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Build offline Chinese GTNH BetterQuesting catalog.")
    parser.add_argument("--game-dir", type=Path, required=True, help="GTNH instance directory.")
    parser.add_argument("--item-catalog", type=Path, default=None, help="Optional offline item catalog JSON for Chinese item names.")
    parser.add_argument("--output", type=Path, required=True, help="Output quest catalog JSON path.")
    parser.add_argument("--modpack-version", default="2.9.3")
    parser.add_argument("--language", default="zh_CN")
    args = parser.parse_args(argv)

    quests_gz = args.game_dir / "config" / "betterquesting" / "DefaultQuests.json.gz"
    if not quests_gz.is_file():
        print(f"ERROR: DefaultQuests.json.gz not found at {quests_gz}", file=sys.stderr)
        return 2

    lang_candidates = [
        args.game_dir / "config" / "txloader" / "forceload" / "betterquesting" / "lang" / f"{args.language}.lang",
        args.game_dir / "config" / "txloader" / "load" / "betterquesting" / "lang" / f"{args.language}.lang",
    ]
    lang_path = next((p for p in lang_candidates if p.is_file()), None)
    lang_map = parse_lang_file(lang_path) if lang_path else {}
    item_names = load_item_name_map(args.item_catalog)

    with gzip.open(quests_gz, "rt", encoding="utf-8") as f:
        default_quests = json.load(f)

    catalog = build_quest_catalog(
        default_quests,
        lang_map=lang_map,
        item_names=item_names,
        modpack_version=args.modpack_version,
        language=args.language,
    )

    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(catalog, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    st = catalog["stats"]
    print(
        f"Quest catalog written: {args.output} "
        f"(chapters={st['chapter_count']}, quests={st['quest_count']}, zh_names={st['translated_quest_names']}, "
        f"size={args.output.stat().st_size / 1024:.1f} KiB)"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
