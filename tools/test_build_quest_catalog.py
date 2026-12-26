#!/usr/bin/env python3
"""Unit tests for tools/build_quest_catalog.py."""

from __future__ import annotations

import unittest

from build_quest_catalog import build_quest_catalog, clean_quest_text, encode_uuid_pair


class BuildQuestCatalogTests(unittest.TestCase):
    def test_uuid_encoding_matches_betterquesting_lang_keys(self) -> None:
        canon0, b64_0 = encode_uuid_pair(0, 0)
        self.assertEqual(canon0, "00000000-0000-0000-0000-000000000000")
        self.assertEqual(b64_0, "AAAAAAAAAAAAAAAAAAAAAA")

        canon1, b64_1 = encode_uuid_pair(0, 1)
        self.assertEqual(canon1, "00000000-0000-0000-0000-000000000001")
        self.assertEqual(b64_1, "AAAAAAAAAAAAAAAAAAAAAQ")

    def test_builds_chinese_quest_graph_with_item_names(self) -> None:
        raw_dq = {
            "questLines:9": {
                "0:10": {
                    "questLineIDHigh:4": 0,
                    "questLineIDLow:4": 0,
                    "order:3": 0,
                    "properties:10": {"betterquesting:10": {"name:8": "And So, It Begins", "desc:8": "Tier 0"}},
                    "quests:9": {
                        "0:10": {"questIDHigh:4": 0, "questIDLow:4": 0, "x:3": 0, "y:3": 0},
                        "1:10": {"questIDHigh:4": 0, "questIDLow:4": 1, "x:3": 32, "y:3": 0},
                    },
                }
            },
            "questDatabase:9": {
                "0:10": {
                    "questIDHigh:4": 0,
                    "questIDLow:4": 0,
                    "properties:10": {"betterquesting:10": {"name:8": "First Night", "isMain:1": 1}},
                    "tasks:9": {"0:10": {"taskID:8": "bq_standard:checkbox"}},
                },
                "1:10": {
                    "questIDHigh:4": 0,
                    "questIDLow:4": 1,
                    "preRequisites:9": {"0:10": {"questIDHigh:4": 0, "questIDLow:4": 0}},
                    "properties:10": {"betterquesting:10": {"name:8": "Where's the Flint?", "questLogic:8": "AND"}},
                    "tasks:9": {
                        "0:10": {
                            "taskID:8": "bq_standard:retrieval",
                            "requiredItems:9": {
                                "0:10": {"id:8": "minecraft:gravel", "Damage:2": 0, "Count:3": 4},
                            },
                        }
                    },
                },
            },
        }
        lang = {
            "betterquesting.questline.AAAAAAAAAAAAAAAAAAAAAA.name": "由此开始",
            "betterquesting.quest.AAAAAAAAAAAAAAAAAAAAAA.name": "§9§l你的第一个夜晚",
            "betterquesting.quest.AAAAAAAAAAAAAAAAAAAAAQ.name": "§9§l燧石在哪儿？",
            "betterquesting.quest.AAAAAAAAAAAAAAAAAAAAAQ.desc": "收集沙砾合成燧石%n[url]https://example.com[/url]",
        }
        item_names = {("minecraft:gravel", 0): "沙砾"}

        cat = build_quest_catalog(raw_dq, lang, item_names, generated_at_utc="2026-12-26T00:00:00Z")
        self.assertEqual(cat["stats"]["chapter_count"], 1)
        self.assertEqual(cat["stats"]["quest_count"], 2)
        self.assertEqual(cat["stats"]["translated_quest_names"], 2)
        self.assertEqual(cat["chapters"][0]["name"], "由此开始")

        q1 = cat["quests"]["00000000-0000-0000-0000-000000000001"]
        self.assertEqual(q1["name"], "燧石在哪儿？")
        self.assertEqual(q1["prereqs"], ["00000000-0000-0000-0000-000000000000"])
        self.assertEqual(q1["tasks"][0]["items"], ["沙砾 x4"])
        self.assertNotIn("§", clean_quest_text("§9§l你好"))


if __name__ == "__main__":
    unittest.main()
