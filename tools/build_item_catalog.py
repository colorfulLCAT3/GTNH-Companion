#!/usr/bin/env python3
"""Convert a GTNH NEI ItemPanelDumper CSV export into a versioned UTF-8 item catalog."""

from __future__ import annotations

import argparse
import csv
import hashlib
import json
import os
import re
import struct
import sys
import unicodedata
import zipfile
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

CATALOG_SCHEMA_VERSION = 1
CATALOG_FORMAT = "gtnh-companion-item-catalog"
EXPECTED_HEADER = ["Item Name", "Item ID", "Item meta", "Has NBT", "Display Name"]

INT16_MIN = -32768
INT16_MAX = 32767
WILDCARD_DAMAGE = 32767

DEFAULT_MAX_BYTES = 128 * 1024 * 1024
DEFAULT_MAX_LINES = 1_000_000
MAX_REGISTRY_NAME_LEN = 256
MAX_RAW_DISPLAY_LEN = 512
MAX_SANITIZED_DISPLAY_LEN = 160
MAX_CONFLICT_SAMPLES = 3
MAX_DROP_SAMPLES = 10

_ANSI_RE = re.compile(
    r"\x1b(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\)|[@-Z\\-_])"
)
_MC_FORMAT_RE = re.compile(r"§[0-9a-fk-orA-FK-OR]")
_WHITESPACE_RE = re.compile(r"\s+")
_BIDI_CONTROLS = frozenset(
    {
        "\u061c",
        "\u200e",
        "\u200f",
        "\u202a",
        "\u202b",
        "\u202c",
        "\u202d",
        "\u202e",
        "\u2066",
        "\u2067",
        "\u2068",
        "\u2069",
    }
)


def sanitize_display_text(raw: str) -> str:
    """Strip ANSI escapes, Minecraft format codes, and control chars while keeping normal Unicode."""
    text = _ANSI_RE.sub("", raw)
    text = _MC_FORMAT_RE.sub("", text)
    text = text.replace("§", "")
    chars: list[str] = []
    for ch in text:
        if ch in ("\r", "\n", "\t"):
            chars.append(" ")
            continue
        if ch in _BIDI_CONTROLS:
            continue
        code = ord(ch)
        if code < 0x20 or code == 0x7F or 0x80 <= code <= 0x9F:
            continue
        if unicodedata.category(ch) == "Cc":
            continue
        chars.append(ch)
    cleaned = _WHITESPACE_RE.sub(" ", "".join(chars)).strip()
    if len(cleaned) > MAX_SANITIZED_DISPLAY_LEN:
        cleaned = cleaned[:MAX_SANITIZED_DISPLAY_LEN].rstrip()
    return cleaned


def _is_invalid_registry_name(name: str) -> bool:
    """Validate FML 1.7.10 registry names (internal ASCII spaces exist in mods like Natura/BiblioCraft)."""
    if not name or len(name) > MAX_REGISTRY_NAME_LEN or name != name.strip():
        return True
    for ch in name:
        code = ord(ch)
        if code < 0x20 or code == 0x7F or 0x80 <= code <= 0x9F or ch in _BIDI_CONTROLS:
            return True
    return False


def _parse_int(value: str) -> int | None:
    s = value.strip()
    if not s or (s[0] in "+-" and len(s) == 1):
        return None
    if not (s[0] in "+-" or s[0].isdigit()) or not all(c.isdigit() for c in s[1:]):
        return None
    return int(s)


def _parse_bool(value: str) -> bool | None:
    if value == "true":
        return True
    if value == "false":
        return False
    return None


def _try_parse_nei_row(line: str) -> tuple[list[str] | None, str | None, str | None]:
    """
    Parse one physical CSV line emitted by NEI DataDumper.

    Returns (fields_5, recovered_reason, error_reason).
    NEI DataDumper.concat has a known bug: `s.indexOf(',') > 0 || s.indexOf('"') > 0`
    skips quoting when a comma or quote appears only at index 0 of a field.
    """
    try:
        rows = list(csv.reader([line], strict=True))
    except csv.Error:
        # Check exact fingerprint of NEI unquoted leading quote at index 0 of Display Name.
        parts = line.split(",", 4)
        if len(parts) == 5:
            c0, c1, c2, c3, c4 = parts
            if (
                c0
                and _parse_int(c1) is not None
                and _parse_int(c2) is not None
                and _parse_bool(c3) is not None
                and c4.startswith('"')
                and "," not in c4[1:]
                and '"' not in c4[1:]
            ):
                return [c0, c1, c2, c3, c4], "nei_unquoted_leading_quote", None
        return None, None, "malformed_csv"

    if len(rows) != 1:
        return None, None, "malformed_csv"

    row = rows[0]
    if len(row) == 5:
        return row, None, None

    # Check exact fingerprint of NEI unquoted leading comma at index 0 of Display Name.
    if len(row) == 6 and row[4] == "":
        c0, c1, c2, c3 = row[0], row[1], row[2], row[3]
        tail = row[5]
        if (
            c0
            and _parse_int(c1) is not None
            and _parse_int(c2) is not None
            and _parse_bool(c3) is not None
            and "," not in tail
            and '"' not in tail
        ):
            return [c0, c1, c2, c3, "," + tail], "nei_unquoted_leading_comma", None

    return None, None, "malformed_columns"


def decode_bytes(raw: bytes, encoding: str) -> tuple[str, str]:
    """Decode raw file bytes using explicit encoding or strict utf-8-sig -> gb18030 auto mode."""
    if encoding.lower() == "auto":
        try:
            text = raw.decode("utf-8-sig")
            used = "utf-8-sig" if raw.startswith(b"\xef\xbb\xbf") else "utf-8"
            return text, used
        except UnicodeDecodeError:
            text = raw.decode("gb18030")
            return text, "gb18030"
    text = raw.decode(encoding)
    return text, encoding


def load_registry_item_rows(path: Path, encoding: str = "auto") -> dict[str, tuple[bool, str]]:
    """Read NEI dumps/item.csv (tools.dump.item) -> {registry_name: (has_block, java_class)}."""
    raw = path.read_bytes()
    text, _ = decode_bytes(raw, encoding)
    lines = text.splitlines()
    if not lines:
        raise ValueError(f"Empty registry item dump: {path}")
    header = next(csv.reader([lines[0]], strict=True))
    if not header or header[0] != "Name":
        raise ValueError(f"Unexpected item.csv header: {header!r}")
    has_block_idx = header.index("Has Block") if "Has Block" in header else -1
    class_idx = header.index("Class") if "Class" in header else -1
    rows: dict[str, tuple[bool, str]] = {}
    for line in lines[1:]:
        if not line.strip():
            continue
        try:
            row = next(csv.reader([line], strict=True))
        except csv.Error:
            continue
        if row and row[0] and not _is_invalid_registry_name(row[0]):
            has_block = (
                has_block_idx >= 0
                and has_block_idx < len(row)
                and row[has_block_idx].strip().lower() == "true"
            )
            cls_name = row[class_idx].strip() if 0 <= class_idx < len(row) else ""
            rows[row[0]] = (has_block, cls_name)
    return rows


def load_registry_item_names(path: Path, encoding: str = "auto") -> set[str]:
    """Read NEI dumps/item.csv (tools.dump.item) to extract registered item names for coverage analysis."""
    return set(load_registry_item_rows(path, encoding=encoding).keys())


VANILLA_DAMAGEABLE_BASES = {
    "net.minecraft.item.ItemTool",
    "net.minecraft.item.ItemPickaxe",
    "net.minecraft.item.ItemAxe",
    "net.minecraft.item.ItemSpade",
    "net.minecraft.item.ItemSword",
    "net.minecraft.item.ItemArmor",
    "net.minecraft.item.ItemHoe",
    "net.minecraft.item.ItemBow",
    "net.minecraft.item.ItemShears",
    "net.minecraft.item.ItemFlintAndSteel",
    "net.minecraft.item.ItemFishingRod",
    "net.minecraft.item.ItemCarrotOnAStick",
    "tconstruct.library.tools.ToolCore",
}

FORBIDDEN_SUBTYPE_BASES = {
    "gregtech.api.items.MetaBaseItem",
    "gregtech.api.items.MetaGeneratedItem",
    "gregtech.api.items.MetaGeneratedTool",
    "net.minecraft.item.ItemMultiTexture",
    "net.minecraft.item.ItemBlock",
}


def _parse_class_quick(data: bytes) -> tuple[str, str, set[str]] | None:
    if len(data) < 10 or data[:4] != b"\xca\xfe\xba\xbe":
        return None
    pos = 8
    cp_count = struct.unpack_from(">H", data, pos)[0]
    pos += 2
    utf8: dict[int, str] = {}
    cls_idx: dict[int, int] = {}
    nt_idx: dict[int, tuple[int, int]] = {}
    method_refs: list[tuple[int, int]] = []
    i = 1
    while i < cp_count:
        tag = data[pos]
        pos += 1
        if tag == 1:
            ln = struct.unpack_from(">H", data, pos)[0]
            pos += 2
            utf8[i] = data[pos : pos + ln].decode("utf-8", errors="replace")
            pos += ln
        elif tag in (3, 4):
            pos += 4
        elif tag in (5, 6):
            pos += 8
            i += 1
        elif tag == 7:
            cls_idx[i] = struct.unpack_from(">H", data, pos)[0]
            pos += 2
        elif tag == 8:
            pos += 2
        elif tag in (9, 10, 11):
            c, nt = struct.unpack_from(">HH", data, pos)
            pos += 4
            if tag == 10:
                method_refs.append((c, nt))
        elif tag == 12:
            n, d = struct.unpack_from(">HH", data, pos)
            pos += 4
            nt_idx[i] = (n, d)
        elif tag == 15:
            pos += 3
        elif tag == 16:
            pos += 2
        elif tag in (17, 18):
            pos += 4
        elif tag in (19, 20):
            pos += 2
        else:
            return None
        i += 1
    _, this_c, super_c = struct.unpack_from(">HHH", data, pos)
    this_name = utf8.get(cls_idx.get(this_c, 0), "").replace("/", ".")
    super_name = utf8.get(cls_idx.get(super_c, 0), "").replace("/", ".")
    mnames: set[str] = set()
    for _, nt in method_refs:
        if nt in nt_idx:
            mn = utf8.get(nt_idx[nt][0], "")
            if mn in ("func_77656_e", "setMaxDamage", "func_77627_a", "setHasSubtypes"):
                mnames.add(mn)
    return this_name, super_name, mnames


def detect_durability_items(
    registry_rows: dict[str, tuple[bool, str]],
    game_dir: Path,
    single_meta_zero_names: set[str],
) -> set[str]:
    """
    Statically inspect item Java class hierarchies in the GTNH instance jars to find
    single-meta (damage=0 only), non-block items that call setMaxDamage and do not use subtypes.
    """
    jars: list[Path] = []
    for jar in sorted(game_dir.glob("*.jar")):
        jars.append(jar)
    mods_dir = game_dir / "mods"
    if mods_dir.is_dir():
        for root, _, files in os.walk(mods_dir):
            for fn in sorted(files):
                if fn.endswith(".jar"):
                    jars.append(Path(root) / fn)

    class_loc: dict[str, tuple[Path, str]] = {}
    for jp in jars:
        try:
            with zipfile.ZipFile(jp) as zf:
                for name in zf.namelist():
                    if name.endswith(".class") and not name.startswith("META-INF/"):
                        cname = name[:-6].replace("/", ".")
                        if cname not in class_loc:
                            class_loc[cname] = (jp, name)
        except Exception:
            continue

    super_map: dict[str, str] = {}
    refs_map: dict[str, set[str]] = {}
    open_zips: dict[Path, zipfile.ZipFile] = {}

    def get_class_info(cname: str) -> tuple[str, set[str]]:
        if cname in super_map:
            return super_map[cname], refs_map[cname]
        loc = class_loc.get(cname)
        if loc is None:
            super_map[cname] = ""
            refs_map[cname] = set()
            return "", set()
        jp, entry_name = loc
        zf = open_zips.get(jp)
        if zf is None:
            zf = zipfile.ZipFile(jp)
            open_zips[jp] = zf
        parsed = _parse_class_quick(zf.read(entry_name))
        if parsed is None:
            super_map[cname] = ""
            refs_map[cname] = set()
            return "", set()
        _, sup, mrefs = parsed
        super_map[cname] = sup
        refs_map[cname] = mrefs
        return sup, mrefs

    durability_names: set[str] = set()
    try:
        for reg_name in sorted(single_meta_zero_names):
            info = registry_rows.get(reg_name)
            if info is None:
                continue
            has_block, cname = info
            if has_block or not cname:
                continue
            cur = cname
            seen: set[str] = set()
            has_max_dmg = False
            has_subtypes = False
            forbidden = False
            while cur and cur not in seen and cur != "java.lang.Object":
                seen.add(cur)
                if cur in FORBIDDEN_SUBTYPE_BASES:
                    forbidden = True
                    break
                if cur in VANILLA_DAMAGEABLE_BASES:
                    has_max_dmg = True
                sup, mrefs = get_class_info(cur)
                if "func_77656_e" in mrefs or "setMaxDamage" in mrefs:
                    has_max_dmg = True
                if "func_77627_a" in mrefs or "setHasSubtypes" in mrefs:
                    has_subtypes = True
                cur = sup
            if not forbidden and has_max_dmg and not has_subtypes:
                durability_names.add(reg_name)
    finally:
        for zf in open_zips.values():
            zf.close()

    return durability_names


def expand_gt_folded_entries(
    buckets: dict[tuple[str, int], dict[str, set[str]]],
    *,
    language: str,
) -> int:
    """
    Fill missing GregTech MetaGeneratedItem01 / gt.blockores entries hidden or folded by default in NEI,
    using MetaGeneratedItem01's verified 1000-stride OrePrefixes table and official zh_CN templates.
    Never overwrites any existing NEI-exported key.
    """
    if language.lower() != "zh_cn":
        return 0

    added = 0

    def add_if_missing(reg_name: str, damage: int, display_name: str) -> None:
        nonlocal added
        key = (reg_name, damage)
        if key in buckets:
            return
        clean = sanitize_display_text(display_name)
        if not clean:
            return
        buckets[key] = {"plain": {clean}, "nbt": set()}
        added += 1

    dust_entries: list[tuple[int, str]] = []
    ingot_entries: list[tuple[int, str]] = []
    for (reg_name, damage), bucket in list(buckets.items()):
        if reg_name != "gregtech:gt.metaitem.01":
            continue
        if len(bucket["plain"]) != 1:
            continue
        name_val = next(iter(bucket["plain"]))
        if 2000 <= damage <= 2999:
            dust_entries.append((damage - 2000, name_val))
        elif 11000 <= damage <= 11999:
            ingot_entries.append((damage - 11000, name_val))

    for mat_id, dust_name in sorted(dust_entries):
        if mat_id == 0:
            continue
        add_if_missing("gregtech:gt.metaitem.01", 0 + mat_id, f"小撮{dust_name}")
        add_if_missing("gregtech:gt.metaitem.01", 1000 + mat_id, f"小堆{dust_name}")
        add_if_missing("gregtech:gt.metaitem.01", 3000 + mat_id, f"含杂{dust_name}")
        add_if_missing("gregtech:gt.metaitem.01", 4000 + mat_id, f"洁净{dust_name}")
        if dust_name.endswith("粉") and len(dust_name) > 1:
            base = dust_name[:-1]
            add_if_missing("gregtech:gt.metaitem.01", 5000 + mat_id, f"粉碎的{base}矿石")
            add_if_missing("gregtech:gt.metaitem.01", 6000 + mat_id, f"洗净的{base}矿石")
            add_if_missing("gregtech:gt.metaitem.01", 7000 + mat_id, f"离心{base}矿石")
            add_if_missing("gregtech:gt.blockores", mat_id, f"{base}矿石")
            add_if_missing("gregtech:gt.blockores", 16000 + mat_id, f"贫瘠{base}矿石")

    for mat_id, ingot_name in sorted(ingot_entries):
        if mat_id == 0:
            continue
        add_if_missing("gregtech:gt.metaitem.01", 12000 + mat_id, f"热{ingot_name}")

    return added


def build_catalog(
    input_path: Path,
    *,
    modpack_name: str = "GTNH",
    modpack_version: str = "2.9.3",
    language: str = "zh_CN",
    encoding: str = "auto",
    max_bytes: int = DEFAULT_MAX_BYTES,
    max_lines: int = DEFAULT_MAX_LINES,
    generated_at_utc: str | None = None,
    registry_items_path: Path | None = None,
    game_dir: Path | None = None,
    expand_gt_prefixes: bool = False,
) -> tuple[dict[str, Any], dict[str, Any]]:
    """
    Convert an NEI ItemPanelDumper CSV file into a catalog dictionary and an inspection report.

    Returns (catalog_dict, report_dict).
    """
    stat = input_path.stat()
    if stat.st_size > max_bytes:
        raise ValueError(f"Input file exceeds size limit ({stat.st_size} > {max_bytes} bytes)")

    raw_bytes = input_path.read_bytes()
    sha256 = hashlib.sha256(raw_bytes).hexdigest()
    text, actual_encoding = decode_bytes(raw_bytes, encoding)
    lines = text.splitlines()

    if len(lines) > max_lines:
        raise ValueError(f"Input file exceeds line limit ({len(lines)} > {max_lines} lines)")
    if not lines:
        raise ValueError("Input CSV is empty")

    try:
        header = next(csv.reader([lines[0]], strict=True))
    except csv.Error as exc:
        raise ValueError(f"Invalid CSV header: {exc}") from exc
    if header != EXPECTED_HEADER:
        raise ValueError(f"Unexpected CSV header: {header!r} (expected {EXPECTED_HEADER!r})")

    # Map (registry_name, damage) -> {"plain": set[str], "nbt": set[str]}
    buckets: dict[tuple[str, int], dict[str, set[str]]] = {}
    seen_exact_rows: set[tuple[str, int, bool, str]] = set()

    raw_rows = 0
    accepted_rows = 0
    duplicate_rows_merged = 0
    nbt_rows = 0
    drop_reasons: Counter[str] = Counter()
    recovered_reasons: Counter[str] = Counter()
    drop_samples: list[dict[str, Any]] = []

    def record_drop(line_no: int, reason: str, preview: str) -> None:
        drop_reasons[reason] += 1
        if len(drop_samples) < MAX_DROP_SAMPLES:
            drop_samples.append(
                {"line": line_no, "reason": reason, "preview": sanitize_display_text(preview)[:80]}
            )

    for line_no, line in enumerate(lines[1:], start=2):
        if not line:
            continue
        raw_rows += 1
        row, recovered_reason, error_reason = _try_parse_nei_row(line)
        if error_reason is not None or row is None:
            record_drop(line_no, error_reason or "malformed_csv", line)
            continue
        if recovered_reason is not None:
            recovered_reasons[recovered_reason] += 1

        reg_name, item_id_str, meta_str, has_nbt_str, raw_display = row
        if _is_invalid_registry_name(reg_name):
            record_drop(line_no, "invalid_registry_name", line)
            continue
        if _parse_int(item_id_str) is None:
            record_drop(line_no, "invalid_item_id", line)
            continue
        damage = _parse_int(meta_str)
        if damage is None:
            record_drop(line_no, "invalid_damage", line)
            continue
        if damage == WILDCARD_DAMAGE:
            record_drop(line_no, "wildcard_damage", line)
            continue
        if damage < INT16_MIN or damage > INT16_MAX:
            record_drop(line_no, "damage_out_of_int16_range", line)
            continue
        has_nbt = _parse_bool(has_nbt_str)
        if has_nbt is None:
            record_drop(line_no, "invalid_has_nbt", line)
            continue
        if len(raw_display) > MAX_RAW_DISPLAY_LEN:
            record_drop(line_no, "display_name_too_long", line)
            continue
        display_name = sanitize_display_text(raw_display)
        if not display_name:
            record_drop(line_no, "empty_display_name", line)
            continue

        accepted_rows += 1
        if has_nbt:
            nbt_rows += 1

        row_sig = (reg_name, damage, has_nbt, display_name)
        if row_sig in seen_exact_rows:
            duplicate_rows_merged += 1
            continue
        seen_exact_rows.add(row_sig)

        key = (reg_name, damage)
        bucket = buckets.get(key)
        if bucket is None:
            bucket = {"plain": set(), "nbt": set()}
            buckets[key] = bucket
        bucket["nbt" if has_nbt else "plain"].add(display_name)

    derived_gt_entries = 0
    if expand_gt_prefixes:
        derived_gt_entries = expand_gt_folded_entries(buckets, language=language)

    damages_by_name: dict[str, set[int]] = {}
    for reg_name, dmg in buckets:
        damages_by_name.setdefault(reg_name, set()).add(dmg)
    single_meta_zero_names = {
        reg_name for reg_name, dmgs in damages_by_name.items() if dmgs == {0}
    }

    registry_rows: dict[str, tuple[bool, str]] | None = None
    durability_names: set[str] = set()
    if registry_items_path is not None:
        registry_rows = load_registry_item_rows(registry_items_path, encoding=encoding)
        if game_dir is not None and game_dir.is_dir():
            durability_names = detect_durability_items(
                registry_rows, game_dir, single_meta_zero_names
            )

    entries: list[dict[str, Any]] = []
    distinct_names: set[str] = set()
    exact_plain_entries = 0
    ambiguous_plain_keys = 0
    ambiguous_nbt_keys = 0
    nbt_only_single_keys = 0
    durability_items_marked = 0
    plain_conflict_examples: list[dict[str, Any]] = []
    nbt_conflict_examples: list[dict[str, Any]] = []

    for (reg_name, damage) in sorted(buckets.keys(), key=lambda pair: (pair[0], pair[1])):
        distinct_names.add(reg_name)
        bucket = buckets[(reg_name, damage)]
        plain_sorted = sorted(bucket["plain"])
        nbt_sorted = sorted(bucket["nbt"])

        entry: dict[str, Any] = {"name": reg_name, "damage": damage}
        if len(plain_sorted) == 1:
            entry["plain"] = plain_sorted[0]
            exact_plain_entries += 1
        elif len(plain_sorted) > 1:
            entry["plain_conflicts"] = len(plain_sorted)
            entry["plain_samples"] = plain_sorted[:MAX_CONFLICT_SAMPLES]
            ambiguous_plain_keys += 1
            if len(plain_conflict_examples) < 10:
                plain_conflict_examples.append(
                    {
                        "name": reg_name,
                        "damage": damage,
                        "count": len(plain_sorted),
                        "samples": plain_sorted[:MAX_CONFLICT_SAMPLES],
                    }
                )

        if len(nbt_sorted) == 1:
            entry["nbt"] = nbt_sorted[0]
            if not plain_sorted:
                nbt_only_single_keys += 1
        elif len(nbt_sorted) > 1:
            entry["nbt_conflicts"] = len(nbt_sorted)
            entry["nbt_samples"] = nbt_sorted[:MAX_CONFLICT_SAMPLES]
            ambiguous_nbt_keys += 1
            if len(nbt_conflict_examples) < 10:
                nbt_conflict_examples.append(
                    {
                        "name": reg_name,
                        "damage": damage,
                        "count": len(nbt_sorted),
                        "samples": nbt_sorted[:MAX_CONFLICT_SAMPLES],
                    }
                )

        if damage == 0 and reg_name in durability_names:
            entry["durability"] = True
            durability_items_marked += 1

        entries.append(entry)

    timestamp = generated_at_utc or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    dropped_rows = sum(drop_reasons.values())
    recovered_rows = sum(recovered_reasons.values())

    stats: dict[str, Any] = {
        "raw_rows": raw_rows,
        "accepted_rows": accepted_rows,
        "distinct_registry_names": len(distinct_names),
        "distinct_name_damage_pairs": len(entries),
        "exact_plain_entries": exact_plain_entries,
        "nbt_only_single_keys": nbt_only_single_keys,
        "ambiguous_plain_keys": ambiguous_plain_keys,
        "ambiguous_nbt_keys": ambiguous_nbt_keys,
        "derived_gt_entries": derived_gt_entries,
        "durability_items_marked": durability_items_marked,
        "duplicate_rows_merged": duplicate_rows_merged,
        "nbt_rows": nbt_rows,
        "recovered_rows": recovered_rows,
        "recovered_reasons": dict(sorted(recovered_reasons.items())),
        "dropped_rows": dropped_rows,
        "drop_reasons": dict(sorted(drop_reasons.items())),
    }

    catalog: dict[str, Any] = {
        "schema_version": CATALOG_SCHEMA_VERSION,
        "format": CATALOG_FORMAT,
        "generated_at_utc": timestamp,
        "modpack": {
            "name": modpack_name,
            "version": modpack_version,
            "language": language,
        },
        "source": {
            "kind": "nei-itempanel-csv",
            "filename": input_path.name,
            "sha256": sha256,
            "encoding": actual_encoding,
            "line_count": len(lines),
        },
        "stats": stats,
        "entries": entries,
    }

    report: dict[str, Any] = {
        "source_filename": input_path.name,
        "source_encoding": actual_encoding,
        "source_sha256": sha256,
        "stats": stats,
        "drop_samples": drop_samples,
        "plain_conflict_examples": plain_conflict_examples,
        "nbt_conflict_examples": nbt_conflict_examples,
    }

    if registry_rows is not None:
        registry_names = set(registry_rows.keys())
        covered = registry_names & distinct_names
        missing = sorted(registry_names - distinct_names)
        extra = sorted(distinct_names - registry_names)
        report["registry_coverage"] = {
            "registry_item_names": len(registry_names),
            "covered_in_itempanel": len(covered),
            "missing_from_itempanel": len(missing),
            "extra_in_itempanel": len(extra),
            "missing_samples": missing[:25],
        }

    return catalog, report


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Build a versioned UTF-8 GTNH item catalog from NEI itempanel.csv."
    )
    parser.add_argument("--input", required=True, type=Path, help="Path to NEI itempanel.csv")
    parser.add_argument("--output", required=True, type=Path, help="Path to output catalog JSON")
    parser.add_argument("--modpack-name", default="GTNH", help="Modpack name (default: GTNH)")
    parser.add_argument("--modpack-version", default="2.9.3", help="Modpack version (default: 2.9.3)")
    parser.add_argument("--language", default="zh_CN", help="Client language code (default: zh_CN)")
    parser.add_argument(
        "--encoding",
        default="auto",
        help="Input encoding: auto (strict utf-8 then gb18030), utf-8, gb18030, etc.",
    )
    parser.add_argument(
        "--registry-items",
        type=Path,
        default=None,
        help="Optional NEI dumps/item.csv path for registry name intersection coverage stats.",
    )
    parser.add_argument(
        "--game-dir",
        type=Path,
        default=None,
        help="Optional GTNH game instance directory used to statically verify durability items from item.csv classes.",
    )
    parser.add_argument(
        "--expand-gt-prefixes",
        action="store_true",
        help="Fill missing GT MetaGeneratedItem01/gt.blockores folded NEI variants from verified prefix templates.",
    )
    parser.add_argument(
        "--report",
        type=Path,
        default=None,
        help="Optional path to write detailed conversion report JSON.",
    )
    parser.add_argument("--pretty", action="store_true", help="Pretty-print catalog JSON.")
    args = parser.parse_args(argv)

    catalog, report = build_catalog(
        args.input,
        modpack_name=args.modpack_name,
        modpack_version=args.modpack_version,
        language=args.language,
        encoding=args.encoding,
        registry_items_path=args.registry_items,
        game_dir=args.game_dir,
        expand_gt_prefixes=args.expand_gt_prefixes,
    )

    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("w", encoding="utf-8", newline="\n") as handle:
        if args.pretty:
            json.dump(catalog, handle, ensure_ascii=False, indent=2)
        else:
            json.dump(catalog, handle, ensure_ascii=False, separators=(",", ":"))
        handle.write("\n")

    if args.report is not None:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        with args.report.open("w", encoding="utf-8", newline="\n") as handle:
            json.dump(report, handle, ensure_ascii=False, indent=2)
            handle.write("\n")

    stats = report["stats"]
    print(f"Catalog written: {args.output}")
    print(
        f"Source: {report['source_filename']} (encoding={report['source_encoding']}, "
        f"sha256={report['source_sha256'][:12]}...)"
    )
    print(
        f"Rows: raw={stats['raw_rows']}, accepted={stats['accepted_rows']}, "
        f"merged_dups={stats['duplicate_rows_merged']}, nbt_rows={stats['nbt_rows']}, "
        f"recovered={stats['recovered_rows']}, dropped={stats['dropped_rows']}"
    )
    print(
        f"Keys: distinct_names={stats['distinct_registry_names']}, "
        f"name+damage={stats['distinct_name_damage_pairs']}, "
        f"exact_plain={stats['exact_plain_entries']}, "
        f"nbt_only_single={stats['nbt_only_single_keys']}, "
        f"ambiguous_plain={stats['ambiguous_plain_keys']}, "
        f"ambiguous_nbt={stats['ambiguous_nbt_keys']}, "
        f"derived_gt={stats['derived_gt_entries']}, "
        f"durability_marked={stats['durability_items_marked']}"
    )
    if stats["drop_reasons"]:
        print(f"Drop reasons: {stats['drop_reasons']}")
    if stats["recovered_reasons"]:
        print(f"Recovered NEI quirks: {stats['recovered_reasons']}")
    if "registry_coverage" in report:
        cov = report["registry_coverage"]
        print(
            f"Registry coverage (vs item.csv): {cov['covered_in_itempanel']}/{cov['registry_item_names']} "
            f"names present in itempanel.csv ({cov['missing_from_itempanel']} missing)"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
