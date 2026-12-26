#!/usr/bin/env python3
"""Unit tests for tools/build_item_catalog.py."""

from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from build_item_catalog import (
    CATALOG_FORMAT,
    CATALOG_SCHEMA_VERSION,
    build_catalog,
    main,
    sanitize_display_text,
)


class BuildItemCatalogTests(unittest.TestCase):
    def _write_csv(self, directory: Path, content: str, name: str = "itempanel.csv", encoding: str = "utf-8") -> Path:
        path = directory / name
        path.write_bytes(content.encode(encoding))
        return path

    def test_sample_fixture_converts_deterministically(self) -> None:
        fixture = Path(__file__).parent / "fixtures" / "sample_itempanel.csv"
        cat1, rep1 = build_catalog(fixture, generated_at_utc="2026-12-26T00:00:00Z")
        cat2, _ = build_catalog(fixture, generated_at_utc="2026-12-26T00:00:00Z")

        self.assertEqual(cat1, cat2)
        self.assertEqual(cat1["schema_version"], CATALOG_SCHEMA_VERSION)
        self.assertEqual(cat1["format"], CATALOG_FORMAT)
        self.assertEqual(cat1["stats"]["dropped_rows"], 0)
        self.assertEqual(rep1["stats"]["distinct_registry_names"], 8)
        self.assertEqual(rep1["stats"]["distinct_name_damage_pairs"], 11)

        by_key = {(e["name"], e["damage"]): e for e in cat1["entries"]}
        self.assertEqual(by_key[("BiomesOPlenty:logs4", 3)]["plain"], "桃花心木原木")
        self.assertEqual(by_key[("minecraft:gravel", 0)]["plain"], "沙砾")
        self.assertEqual(by_key[("mod:comma_item", 0)]["plain"], '电池, 16V "高能"')
        self.assertEqual(by_key[("mod:cell", 0)]["plain"], "空单元")
        self.assertEqual(by_key[("mod:cell", 0)]["nbt_conflicts"], 2)
        self.assertEqual(by_key[("mod:crystal", 0)]["nbt"], "能量水晶")
        self.assertNotIn("plain", by_key[("mod:crystal", 0)])

    def test_duplicates_merged_and_conflicts_never_overwrite(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            csv_path = self._write_csv(
                Path(tmp),
                "\n".join(
                    [
                        "Item Name,Item ID,Item meta,Has NBT,Display Name",
                        "minecraft:gravel,13,0,false,沙砾",
                        "minecraft:gravel,999,0,false,沙砾",
                        "mod:dup_conflict,10,1,false,名称甲",
                        "mod:dup_conflict,10,1,false,名称乙",
                        "mod:nbt_only_conflict,11,2,true,铁锤",
                        "mod:nbt_only_conflict,11,2,true,钢锤",
                    ]
                )
                + "\n",
            )
            catalog, _ = build_catalog(csv_path, generated_at_utc="2026-12-26T00:00:00Z")
            stats = catalog["stats"]
            self.assertEqual(stats["duplicate_rows_merged"], 1)
            self.assertEqual(stats["ambiguous_plain_keys"], 1)
            self.assertEqual(stats["ambiguous_nbt_keys"], 1)

            by_key = {(e["name"], e["damage"]): e for e in catalog["entries"]}
            self.assertEqual(by_key[("minecraft:gravel", 0)]["plain"], "沙砾")
            self.assertNotIn("plain", by_key[("mod:dup_conflict", 1)])
            self.assertEqual(by_key[("mod:dup_conflict", 1)]["plain_conflicts"], 2)
            self.assertNotIn("nbt", by_key[("mod:nbt_only_conflict", 2)])
            self.assertEqual(by_key[("mod:nbt_only_conflict", 2)]["nbt_conflicts"], 2)

    def test_nei_concat_leading_comma_and_quote_quirks_and_malformed_rows(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            csv_path = self._write_csv(
                Path(tmp),
                "\n".join(
                    [
                        "Item Name,Item ID,Item meta,Has NBT,Display Name",
                        # NEI indexOf(',') > 0 bug: leading comma without other commas/quotes
                        "mod:lead_comma,100,0,false,,前缀逗号",
                        # NEI indexOf('"') > 0 bug: leading quote without other quotes/commas
                        'mod:lead_quote,101,0,false,"前缀引号',
                        # Subsequent valid row must not be swallowed by unclosed leading quote!
                        "minecraft:stone,1,0,false,石头",
                        # Truly malformed extra columns must be dropped, not misaligned
                        "mod:bad_cols,102,0,false,a,b,c",
                        # Wildcard damage 32767 must be dropped
                        "mod:wild,103,32767,false,任意物品",
                        # Out of signed int16 range must be dropped
                        "mod:high_meta,104,40000,false,超范围",
                        # Invalid boolean must be dropped
                        "mod:bad_bool,105,0,maybe,坏布尔",
                        # Orphaned newline continuation must be dropped
                        "残余换行内容",
                    ]
                )
                + "\n",
            )
            catalog, _ = build_catalog(csv_path, generated_at_utc="2026-12-26T00:00:00Z")
            stats = catalog["stats"]
            self.assertEqual(stats["recovered_rows"], 2)
            self.assertEqual(stats["recovered_reasons"]["nei_unquoted_leading_comma"], 1)
            self.assertEqual(stats["recovered_reasons"]["nei_unquoted_leading_quote"], 1)
            self.assertEqual(stats["dropped_rows"], 5)
            self.assertEqual(stats["drop_reasons"]["malformed_columns"], 2)
            self.assertEqual(stats["drop_reasons"]["wildcard_damage"], 1)
            self.assertEqual(stats["drop_reasons"]["damage_out_of_int16_range"], 1)
            self.assertEqual(stats["drop_reasons"]["invalid_has_nbt"], 1)

            by_key = {(e["name"], e["damage"]): e for e in catalog["entries"]}
            self.assertEqual(by_key[("mod:lead_comma", 0)]["plain"], ",前缀逗号")
            self.assertEqual(by_key[("mod:lead_quote", 0)]["plain"], '"前缀引号')
            self.assertEqual(by_key[("minecraft:stone", 0)]["plain"], "石头")

    def test_sanitizes_ansi_format_codes_and_control_chars_while_keeping_chinese(self) -> None:
        dirty = "\x1b[31m§c§l桃花心木\t原木\r\n\u202e\x00§r"
        self.assertEqual(sanitize_display_text(dirty), "桃花心木 原木")

    def test_gb18030_auto_detection_and_case_sensitivity(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            csv_path = self._write_csv(
                Path(tmp),
                "Item Name,Item ID,Item meta,Has NBT,Display Name\n"
                "Mod:Item,1,0,false,大写物品\n"
                "mod:item,2,0,false,小写物品\n"
                "Natura:Rare Tree,3,0,false,枫树原木\n"
                " Natura:LeadingSpace,4,0,false,应丢弃\n",
                encoding="gb18030",
            )
            catalog, _ = build_catalog(csv_path, encoding="auto", generated_at_utc="2026-12-26T00:00:00Z")
            self.assertEqual(catalog["source"]["encoding"], "gb18030")
            self.assertEqual(len(catalog["entries"]), 3)
            self.assertEqual(catalog["stats"]["drop_reasons"], {"invalid_registry_name": 1})
            by_key = {(e["name"], e["damage"]): e["plain"] for e in catalog["entries"]}
            self.assertEqual(by_key[("Mod:Item", 0)], "大写物品")
            self.assertEqual(by_key[("mod:item", 0)], "小写物品")
            self.assertEqual(by_key[("Natura:Rare Tree", 0)], "枫树原木")

    def test_registry_coverage_comparison_and_cli_output(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_dir = Path(tmp)
            panel_csv = self._write_csv(
                tmp_dir,
                "Item Name,Item ID,Item meta,Has NBT,Display Name\n"
                "minecraft:gravel,13,0,false,沙砾\n",
            )
            item_csv = self._write_csv(
                tmp_dir,
                "Name,ID,Has Block,Mod,Class,Display Name\n"
                "minecraft:gravel,13,true,Minecraft,net.minecraft.item.ItemBlock,沙砾\n"
                "questbook:ItemQuestBook,6286,false,questbook,bq.ItemQuestBook,任务书\n",
                name="item.csv",
            )
            out_json = tmp_dir / "catalog.json"
            report_json = tmp_dir / "report.json"

            code = main(
                [
                    "--input",
                    str(panel_csv),
                    "--output",
                    str(out_json),
                    "--registry-items",
                    str(item_csv),
                    "--report",
                    str(report_json),
                ]
            )
            self.assertEqual(code, 0)
            written = json.loads(out_json.read_text(encoding="utf-8"))
            report = json.loads(report_json.read_text(encoding="utf-8"))
            self.assertEqual(written["entries"][0]["plain"], "沙砾")
            self.assertEqual(report["registry_coverage"]["registry_item_names"], 2)
            self.assertEqual(report["registry_coverage"]["covered_in_itempanel"], 1)
            self.assertEqual(report["registry_coverage"]["missing_samples"], ["questbook:ItemQuestBook"])

    def test_expands_missing_gt_prefixes_without_overwriting_real_entries(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_dir = Path(tmp)
            panel_csv = self._write_csv(
                tmp_dir,
                "Item Name,Item ID,Item meta,Has NBT,Display Name\n"
                "gregtech:gt.metaitem.01,7685,2805,false,黏土粉\n"
                "gregtech:gt.metaitem.01,7685,11305,false,钢锭\n"
                "gregtech:gt.metaitem.01,7685,1805,false,保留实导出名\n",
            )
            catalog, report = build_catalog(panel_csv, language="zh_CN", expand_gt_prefixes=True)
            by_key = {(e["name"], e["damage"]): e.get("plain") for e in catalog["entries"]}
            # Never overwrites existing NEI row
            self.assertEqual(by_key[("gregtech:gt.metaitem.01", 1805)], "保留实导出名")
            # Derives missing tiny/impure/pure/crushed/ore/hot-ingot
            self.assertEqual(by_key[("gregtech:gt.metaitem.01", 805)], "小撮黏土粉")
            self.assertEqual(by_key[("gregtech:gt.metaitem.01", 3805)], "含杂黏土粉")
            self.assertEqual(by_key[("gregtech:gt.metaitem.01", 4805)], "洁净黏土粉")
            self.assertEqual(by_key[("gregtech:gt.metaitem.01", 5805)], "粉碎的黏土矿石")
            self.assertEqual(by_key[("gregtech:gt.metaitem.01", 12305)], "热钢锭")
            self.assertEqual(by_key[("gregtech:gt.blockores", 805)], "黏土矿石")
            self.assertGreater(report["stats"]["derived_gt_entries"], 0)


if __name__ == "__main__":
    unittest.main()
