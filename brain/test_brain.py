#!/usr/bin/env python3
"""Offline unit tests for the GTNH Companion resident brain."""

from __future__ import annotations

import json
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, urlparse

from brain.agent import CompanionBrain
from brain.bridge_client import BridgeClient, BridgeError
from brain.config import BrainConfig
from brain.llm import (
    GeminiNativeAdapter,
    LLMReply,
    MockLLMAdapter,
    OpenAICompatibleAdapter,
    ToolCall,
    ToolSpec,
)
from brain.memory import MemoryStore
from brain.mcp_server import CompanionMcpServer
from brain.quests import QuestCatalog
from brain.skills import split_chat_chunks
from brain.watch_events import wait_next_event


class _FakeBridgeServer:
    """In-process authenticated loopback mock of MCC's Fml17Bridge."""

    def __init__(self, token: str = "unit-test-token"):
        self.token = token
        self.sent_chats: list[str] = []
        self.move_stops = 0
        self.block_stops = 0
        self.chest_open_calls = 0
        self.chest_close_calls = 0
        self.block_use_calls: list[tuple[int, int, int]] = []
        self.container_clicks: list[tuple[int, int, int]] = []
        self.leave_bed_calls = 0
        self.accepted_party_ids: list[int] = []
        self.container_open = False
        self.container_rev = 0
        self.container_slot_rev = 0
        self.container_tx = 0
        self.container_last_action = 0
        self.container_cursor: dict[str, Any] | None = None
        self.container_items: list[dict[str, Any]] = [
            {"slot": 21, "label": "砖模板 [worn]", "display_name": "砖模板", "registry_name": "dreamcraft:WoodenBrickForm", "count": 1, "damage": 191},
            {"slot": 22, "label": "小堆黏土粉", "display_name": "小堆黏土粉", "registry_name": "gregtech:gt.metaitem.01", "count": 1, "damage": 1805},
        ]
        self.container_player_slots: list[dict[str, Any]] = [
            {"slot": 54, "player_slot": 36, "label": "煤炭", "display_name": "煤炭", "registry_name": "minecraft:coal", "count": 8, "damage": 0}
        ]
        self.events: list[dict[str, Any]] = []
        self._seq = 0

        server_self = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, format: str, *args: Any) -> None:
                return

            def _send(self, code: int, obj: dict[str, Any]) -> None:
                raw = json.dumps(obj, ensure_ascii=False).encode("utf-8")
                self.send_response(code)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def _check_auth(self) -> bool:
                if self.headers.get("Authorization") != f"Bearer {server_self.token}":
                    self._send(401, {"ok": False, "error": "unauthorized"})
                    return False
                return True

            def do_GET(self) -> None:
                if not self._check_auth():
                    return
                parsed = urlparse(self.path)
                qs = parse_qs(parsed.query)
                if parsed.path == "/v1/state":
                    self._send(
                        200,
                        {
                            "ok": True,
                            "player": "MyCompanion",
                            "connected": True,
                            "actions_enabled": True,
                            "health": 20.0,
                            "food": 20,
                            "latest_event_seq": server_self._seq,
                            "position": {"dimension": 0, "x": 10.5, "feet_y": 64.0, "z": -5.5},
                            "movement": {"status": "Completed", "rubberbands": 0},
                        },
                    )
                elif parsed.path == "/v1/bag":
                    self._send(
                        200,
                        {
                            "ok": True,
                            "ready": True,
                            "revision": 1,
                            "items": [
                                {"slot": 36, "label": "任务书", "display_name": "任务书", "registry_name": "questbook:ItemQuestBook", "count": 1, "damage": 0},
                                {"slot": 37, "label": "沙砾", "display_name": "沙砾", "registry_name": "minecraft:gravel", "count": 1, "damage": 0},
                            ],
                        },
                    )
                elif parsed.path == "/v1/container":
                    self._send(
                        200,
                        {
                            "ok": True,
                            "is_open": server_self.container_open,
                            "window_id": 1 if server_self.container_open else 0,
                            "title": "箱子",
                            "container_slots": 27 if server_self.container_open else 0,
                            "total_slots": 63 if server_self.container_open else 0,
                            "revision": server_self.container_rev,
                            "slot_revision": server_self.container_slot_rev,
                            "transaction_count": server_self.container_tx,
                            "last_confirmed_action_id": server_self.container_last_action,
                            "last_transaction_accepted": True,
                            "properties": {"0": 1600, "2": 100} if server_self.container_open else {},
                            "cursor_item": dict(server_self.container_cursor) if server_self.container_cursor else None,
                            "items": [dict(x) for x in server_self.container_items] if server_self.container_open else [],
                            "player_slots": [dict(x) for x in server_self.container_player_slots] if server_self.container_open else [],
                        },
                    )
                elif parsed.path == "/v1/entities":
                    self._send(200, {"ok": True, "count": 1, "entities": [{"entity_id": 7, "kind": "player", "name": "SampleOwner", "x": 12.0, "y": 64.0, "z": -5.0, "distance": 1.5}]})
                elif parsed.path == "/v1/world/find":
                    self._send(
                        200,
                        {
                            "ok": True,
                            "count": 1,
                            "blocks": [{"x": 11, "y": 64, "z": -5, "name": "minecraft:chest", "distance": 1.2}],
                        },
                    )
                elif parsed.path == "/v1/events":
                    since = int((qs.get("since") or ["0"])[0])
                    evs = [e for e in server_self.events if e["seq"] > since]
                    self._send(200, {"ok": True, "latest_seq": server_self._seq, "events": evs})
                elif parsed.path == "/v1/quests":
                    self._send(
                        200,
                        {
                            "ok": True,
                            "enabled": True,
                            "synced": True,
                            "completed_count": 1,
                            "claimed_count": 1,
                            "in_progress_count": 0,
                            "party": {"party_id": 7, "name": "星门小队", "members": [{"uuid": "u1", "name": "SampleOwner", "status": "OWNER"}]},
                            "pending_invites": [{"party_id": 9, "party_name": "测试队", "expiry_ms": 999999}],
                            "completed_quest_ids": ["00000000-0000-0000-0000-000000000000"],
                            "claimed_quest_ids": ["00000000-0000-0000-0000-000000000000"],
                            "in_progress_quest_ids": [],
                        },
                    )
                elif parsed.path == "/v1/packets/unknown":
                    self._send(
                        200,
                        {
                            "ok": True,
                            "enabled": True,
                            "count": 1,
                            "dropped_channels": 0,
                            "channels": [
                                {
                                    "channel": "visualprospecting",
                                    "kind": "plugin_channel",
                                    "hits": 3,
                                    "samples": [{"total_bytes": 4, "truncated": False, "discriminator": 1, "hex_preview": "01aabbcc", "base64": "Aau7zA=="}],
                                }
                            ],
                        },
                    )
                else:
                    self._send(404, {"ok": False, "error": "not_found"})

            def do_POST(self) -> None:
                if not self._check_auth():
                    return
                length = int(self.headers.get("Content-Length") or 0)
                body = json.loads(self.rfile.read(length).decode("utf-8")) if length > 0 else {}
                if self.path == "/v1/chat/send":
                    text = str(body.get("text", ""))
                    if text.startswith("/"):
                        self._send(403, {"ok": False, "error": "slash_commands_blocked"})
                        return
                    server_self.sent_chats.append(text)
                    self._send(200, {"ok": True, "text": text})
                elif self.path == "/v1/move/stop":
                    server_self.move_stops += 1
                    self._send(200, {"ok": True})
                elif self.path == "/v1/block/stop":
                    server_self.block_stops += 1
                    self._send(200, {"ok": True, "cancelled": False})
                elif self.path == "/v1/chest/open":
                    server_self.chest_open_calls += 1
                    server_self.container_open = True
                    server_self.container_rev += 1
                    self._send(200, {"ok": True})
                elif self.path == "/v1/chest/close":
                    server_self.chest_close_calls += 1
                    server_self.container_open = False
                    self._send(200, {"ok": True, "closed": True})
                elif self.path == "/v1/block/use":
                    x, y, z = int(body["x"]), int(body["y"]), int(body["z"])
                    server_self.block_use_calls.append((x, y, z))
                    server_self.container_open = True
                    server_self.container_rev += 1
                    self._send(200, {"ok": True, "x": x, "y": y, "z": z, "face": 1})
                elif self.path == "/v1/container/click":
                    slot, btn, mode = int(body["slot"]), int(body.get("button", 0)), int(body.get("mode", 0))
                    server_self.container_clicks.append((slot, btn, mode))
                    server_self.container_rev += 1
                    server_self.container_slot_rev += 1
                    server_self.container_tx += 1
                    server_self.container_last_action = server_self.container_tx
                    # Simulate authentic pickup / place state transition on cursor & slots.
                    if mode == 0 and btn == 0:
                        if server_self.container_cursor is None:
                            for lst in (server_self.container_items, server_self.container_player_slots):
                                hit = next((i for i, x in enumerate(lst) if x["slot"] == slot), None)
                                if hit is not None:
                                    server_self.container_cursor = lst.pop(hit)
                                    break
                        else:
                            placed = dict(server_self.container_cursor, slot=slot)
                            if slot < 27:
                                server_self.container_items.append(placed)
                            else:
                                server_self.container_player_slots.append(placed)
                            server_self.container_cursor = None
                    self._send(200, {"ok": True, "slot": slot, "button": btn, "mode": mode, "action_id": server_self.container_last_action})
                elif self.path == "/v1/player/leave-bed":
                    server_self.leave_bed_calls += 1
                    self._send(200, {"ok": True})
                elif self.path == "/v1/move/approach":
                    self._send(200, {"ok": True, "steps": 5})
                elif self.path == "/v1/quests/accept-invite":
                    pid = int(body.get("party_id", 9))
                    server_self.accepted_party_ids.append(pid)
                    self._send(200, {"ok": True, "party_id": pid})
                elif parsed.path == "/v1/packets/unknown":
                    self._send(
                        200,
                        {
                            "ok": True,
                            "enabled": True,
                            "count": 1,
                            "dropped_channels": 0,
                            "channels": [
                                {
                                    "channel": "visualprospecting",
                                    "kind": "plugin_channel",
                                    "hits": 3,
                                    "samples": [{"total_bytes": 4, "truncated": False, "discriminator": 1, "hex_preview": "01aabbcc", "base64": "Aau7zA=="}],
                                }
                            ],
                        },
                    )
                else:
                    self._send(200, {"ok": True})

        self._httpd = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self._httpd.server_address[1]
        self._thread = threading.Thread(target=self._httpd.serve_forever, daemon=True)
        self._thread.start()

    def push_event(self, ev_type: str, data: dict[str, Any]) -> int:
        self._seq += 1
        self.events.append({"seq": self._seq, "ts_utc": "2026-12-26T00:00:00Z", "type": ev_type, "data": data})
        return self._seq

    def write_token_file(self, path: Path) -> Path:
        path.write_text(
            json.dumps({"host": "127.0.0.1", "port": self.port, "token": self.token, "player": "MyCompanion"}),
            encoding="utf-8",
        )
        return path

    def close(self) -> None:
        self._httpd.shutdown()
        self._httpd.server_close()


class BrainTests(unittest.TestCase):
    def test_config_loads_env_file_for_deepseek_and_gemini(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            env_path = Path(tmp) / "brain.env"
            env_path.write_text(
                "\n".join(
                    [
                        "# comment",
                        "LLM_PROVIDER=gemini",
                        "LLM_MODEL=gemini-2.5-flash",
                        "LLM_API_KEY=fake-key-123",
                        "OWNER_PLAYERS=SampleOwner,Alice",
                    ]
                ),
                encoding="utf-8",
            )
            cfg = BrainConfig.load(env_file=env_path)
            self.assertEqual(cfg.provider, "gemini")
            self.assertEqual(cfg.model, "gemini-2.5-flash")
            self.assertEqual(cfg.base_url, "https://generativelanguage.googleapis.com/v1beta")
            self.assertEqual(cfg.owner_players, ("SampleOwner", "Alice"))

            ds_cfg = BrainConfig.load(overrides={"LLM_PROVIDER": "deepseek", "LLM_MODEL": "deepseek-chat"})
            self.assertEqual(ds_cfg.provider, "openai_compatible")
            self.assertEqual(ds_cfg.base_url, "https://api.deepseek.com/v1")

    def test_memory_enforces_proposal_vs_authorization_and_exports_markdown(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            mem = MemoryStore(Path(tmp))
            try:
                with self.assertRaises(ValueError):
                    mem.add_task(title="擅自搬家", status="authorized", authorized_by="")

                prop = mem.add_task(title="明天把基地搬到海边", detail="等确认海岸位置", status="proposal", proposed_by="SampleOwner")
                self.assertEqual(prop["status"], "proposal")
                self.assertEqual(prop["authorized_by"], "")

                auth = mem.update_task_status(prop["id"], "authorized", authorized_by="SampleOwner")
                self.assertIsNotNone(auth)
                self.assertEqual(auth["status"], "authorized")
                self.assertEqual(auth["authorized_by"], "SampleOwner")

                mem.save_landmark("Home", 0, 101, 64, -20, note="主基地")
                self.assertEqual(mem.get_landmark("home")["x"], 101)

                mem.save_chest_snapshot(0, 105, 64, -20, "木箱", [{"slot": 22, "label": "小堆黏土粉", "count": 1}])
                hits = mem.search_chests("黏土粉")
                self.assertEqual(len(hits), 1)

                notes = mem.notes_path.read_text(encoding="utf-8")
                self.assertIn("明天把基地搬到海边", notes)
                self.assertIn("小堆黏土粉", notes)
                self.assertIn("Home", notes)
            finally:
                mem.close()

    def test_openai_and_gemini_payload_and_response_adapters(self) -> None:
        tools = [ToolSpec(name="get_situation", description="查看状态", parameters={"type": "object", "properties": {}})]
        messages = [
            {"role": "user", "content": "看下背包"},
            {"role": "assistant", "content": "", "tool_calls": (ToolCall("c1", "get_situation", {}),)},
            {"role": "tool", "tool_call_id": "c1", "name": "get_situation", "content": '{"ok": true}'},
        ]

        oai = OpenAICompatibleAdapter(BrainConfig(provider="openai_compatible", model="deepseek-chat"))
        oai_payload = oai.build_payload("sys", messages, tools)
        self.assertEqual(oai_payload["messages"][0]["role"], "system")
        self.assertEqual(oai_payload["tools"][0]["function"]["name"], "get_situation")
        oai_reply = oai.parse_response(
            {
                "choices": [
                    {
                        "finish_reason": "tool_calls",
                        "message": {
                            "content": "",
                            "tool_calls": [{"id": "call_9", "function": {"name": "find_blocks", "arguments": '{"query":"chest"}'}}],
                        },
                    }
                ]
            }
        )
        self.assertEqual(len(oai_reply.tool_calls), 1)
        self.assertEqual(oai_reply.tool_calls[0].arguments["query"], "chest")

        gem = GeminiNativeAdapter(BrainConfig(provider="gemini", model="gemini-2.5-flash"))
        gem_payload = gem.build_payload("sys", messages, tools)
        self.assertEqual(gem_payload["systemInstruction"]["parts"][0]["text"], "sys")
        self.assertEqual(gem_payload["contents"][-1]["role"], "user")
        self.assertIn("functionResponse", gem_payload["contents"][-1]["parts"][0])
        gem_reply = gem.parse_response(
            {
                "candidates": [
                    {
                        "finishReason": "STOP",
                        "content": {
                            "parts": [
                                {"text": "我去看看"},
                                {"functionCall": {"name": "inspect_nearest_chest", "args": {"radius": 16}}},
                            ]
                        },
                    }
                ]
            }
        )
        self.assertEqual(gem_reply.text, "我去看看")
        self.assertEqual(gem_reply.tool_calls[0].name, "inspect_nearest_chest")

    def test_split_chat_chunks_blocks_leading_slash_and_bounds_length(self) -> None:
        self.assertEqual(split_chat_chunks("/op me"), ["op me"])
        chunks = split_chat_chunks("第一句很长" * 25 + "。第二句内容在这里。", max_chars=40, max_chunks=3)
        self.assertTrue(1 <= len(chunks) <= 3)
        for ch in chunks:
            self.assertLessEqual(len(ch), 40)
            self.assertFalse(ch.startswith("/"))

    def test_end_to_end_event_driven_brain_proposal_chest_and_reflexes(self) -> None:
        srv = _FakeBridgeServer()
        try:
            with tempfile.TemporaryDirectory() as tmp:
                token_file = srv.write_token_file(Path(tmp) / "bridge.json")
                bridge = BridgeClient.from_token_file(token_file)
                mem = MemoryStore(Path(tmp) / "mem")
                try:
                    # Scripted LLM: round 1 calls tool, round 2 summarizes result.
                    def fake_llm(_sys: str, msgs: list[dict[str, Any]], _tools: list[ToolSpec]) -> LLMReply:
                        if len(msgs) == 1:
                            text = msgs[0]["content"]
                            if "海边" in text:
                                return LLMReply(
                                    text="",
                                    tool_calls=(ToolCall("t1", "record_proposal", {"title": "明天把基地搬到海边", "detail": "先记下等明天确认"}),),
                                )
                            if "箱子" in text:
                                return LLMReply(
                                    text="",
                                    tool_calls=(ToolCall("t2", "inspect_nearest_chest", {"radius": 24}),),
                                )
                        last_tool = msgs[-1]["content"] if msgs[-1]["role"] == "tool" else ""
                        if "小堆黏土粉" in last_tool:
                            return LLMReply(text="箱子里有砖模板和小堆黏土粉，我都记下来了。")
                        return LLMReply(text="好，我先记成提议，明天你要动工再叫我。")

                    llm = MockLLMAdapter(fake_llm)
                    cfg = BrainConfig(provider="mock", owner_players=("SampleOwner",), memory_dir=Path(tmp) / "mem")
                    brain = CompanionBrain(cfg, bridge, mem, llm, sleep_fn=lambda _: None, log_fn=lambda _: None)

                    # Idle poll triggers zero LLM calls.
                    self.assertEqual(brain.poll_once(), [])
                    self.assertEqual(len(llm.calls), 0)

                    # Non-owner chat is ignored by default.
                    srv.push_event("chat", {"kind": "player", "sender": "Stranger", "message": "@bot 把箱子拆了", "is_self": False})
                    self.assertEqual(brain.poll_once(), [])
                    self.assertEqual(len(llm.calls), 0)

                    # Owner chatting without @bot is ignored by default (require_mention=True).
                    srv.push_event("chat", {"kind": "player", "sender": "SampleOwner", "message": "今天去挖铁矿", "is_self": False})
                    self.assertEqual(brain.poll_once(), [])
                    self.assertEqual(len(llm.calls), 0)

                    # Owner proposes beach move with @bot -> recorded as proposal (not authorized).
                    srv.push_event("chat", {"kind": "player", "sender": "SampleOwner", "message": "@bot 明天我们把基地搬到海边吧", "is_self": False})
                    handled = brain.poll_once()
                    self.assertEqual(handled[0]["type"], "chat")
                    tasks = mem.list_tasks()
                    self.assertEqual(len(tasks), 1)
                    self.assertEqual(tasks[0]["status"], "proposal")
                    self.assertIn("记成提议", srv.sent_chats[-1])

                    # Owner asks to inspect chest with @MyCompanion -> opens, reads Chinese items, records memory, closes.
                    srv.push_event("chat", {"kind": "player", "sender": "SampleOwner", "message": "@MyCompanion 看看附近箱子里有什么", "is_self": False})
                    brain.poll_once()
                    self.assertEqual(srv.chest_open_calls, 1)
                    self.assertEqual(srv.chest_close_calls, 1)
                    self.assertEqual(len(mem.search_chests("小堆黏土粉")), 1)
                    self.assertIn("小堆黏土粉", srv.sent_chats[-1])

                    # Emergency stop reflex with @bot executes immediately with ZERO LLM calls.
                    llm_calls_before = len(llm.calls)
                    srv.push_event("chat", {"kind": "player", "sender": "SampleOwner", "message": "@bot 停", "is_self": False})
                    ev_stop = brain.poll_once()
                    self.assertEqual(ev_stop[0]["type"], "emergency_stop")
                    self.assertEqual(srv.move_stops, 1)
                    self.assertEqual(len(llm.calls), llm_calls_before)

                    # Damage reflex immediately stops movement and warns in chat with ZERO LLM calls.
                    srv.push_event("health", {"health": 14.0, "delta": -6.0, "is_damage": True})
                    ev_dmg = brain.poll_once()
                    self.assertEqual(ev_dmg[0]["type"], "damage_reflex")
                    self.assertEqual(srv.move_stops, 2)
                    self.assertEqual(len(llm.calls), llm_calls_before)
                    self.assertIn("14.0", srv.sent_chats[-1])
                finally:
                    mem.close()
        finally:
            srv.close()

    def test_quest_catalog_merges_live_progress_and_gates_party_invite(self) -> None:
        sample_cat = QuestCatalog(
            {
                "format": "gtnh-companion-quest-catalog",
                "chapters": [
                    {
                        "id": "ch0",
                        "name": "由此开始",
                        "quest_ids": [
                            "00000000-0000-0000-0000-000000000000",
                            "00000000-0000-0000-0000-000000000001",
                            "00000000-0000-0000-0000-000000000002",
                        ],
                    }
                ],
                "quests": {
                    "00000000-0000-0000-0000-000000000000": {
                        "id": "00000000-0000-0000-0000-000000000000",
                        "chapter_id": "ch0",
                        "name": "你的第一个夜晚",
                        "desc": "活过第一晚",
                        "prereqs": [],
                        "logic": "AND",
                        "is_main": True,
                        "tasks": [{"type": "checkbox"}],
                    },
                    "00000000-0000-0000-0000-000000000001": {
                        "id": "00000000-0000-0000-0000-000000000001",
                        "chapter_id": "ch0",
                        "name": "燧石在哪儿？",
                        "desc": "用沙砾合成燧石",
                        "prereqs": ["00000000-0000-0000-0000-000000000000"],
                        "logic": "AND",
                        "is_main": True,
                        "tasks": [{"type": "retrieval", "items": ["沙砾 x4"]}],
                    },
                    "00000000-0000-0000-0000-000000000002": {
                        "id": "00000000-0000-0000-0000-000000000002",
                        "chapter_id": "ch0",
                        "name": "青铜蒸汽高炉",
                        "desc": "先做燧石",
                        "prereqs": ["00000000-0000-0000-0000-000000000001"],
                        "logic": "AND",
                        "is_main": True,
                        "tasks": [{"type": "retrieval", "items": ["青铜板 x8"]}],
                    },
                },
            }
        )

        srv = _FakeBridgeServer()
        try:
            with tempfile.TemporaryDirectory() as tmp:
                token_file = srv.write_token_file(Path(tmp) / "bridge.json")
                bridge = BridgeClient.from_token_file(token_file)
                mem = MemoryStore(Path(tmp) / "mem")
                try:
                    llm = MockLLMAdapter(lambda _s, _m, _t: LLMReply(text="ok"))
                    brain = CompanionBrain(BrainConfig(provider="mock"), bridge, mem, llm, quest_catalog=sample_cat, sleep_fn=lambda _: None, log_fn=lambda _: None)

                    prog = brain.skills.execute("get_quest_progress", {}, actor="SampleOwner", is_owner=True)
                    self.assertTrue(prog["ok"])
                    self.assertEqual(prog["completed_total"], 1)
                    self.assertEqual(len(prog["unlocked_next"]), 1)
                    self.assertEqual(prog["unlocked_next"][0]["name"], "燧石在哪儿？")
                    self.assertEqual(prog["unlocked_next"][0]["tasks"], ["沙砾 x4"])

                    search = brain.skills.execute("search_quests", {"query": "高炉"}, actor="SampleOwner", is_owner=True)
                    self.assertEqual(search["matches"][0]["status"], "locked")
                    self.assertEqual(search["matches"][0]["missing_prereqs"], ["燧石在哪儿？"])

                    denied = brain.skills.execute("accept_party_invite", {}, actor="Stranger", is_owner=False)
                    self.assertFalse(denied["ok"])
                    self.assertEqual(srv.accepted_party_ids, [])

                    accepted = brain.skills.execute("accept_party_invite", {}, actor="SampleOwner", is_owner=True)
                    self.assertTrue(accepted["ok"])
                    self.assertEqual(srv.accepted_party_ids, [9])
                finally:
                    mem.close()
        finally:
            srv.close()

    def test_mcp_server_jsonrpc_and_reactive_event_watcher(self) -> None:
        srv = _FakeBridgeServer()
        try:
            with tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                token_file = srv.write_token_file(root / "bridge.json")
                mirror_notes = root / "live" / "notes.md"
                cfg = BrainConfig(
                    provider="mock",
                    owner_players=("SampleOwner",),
                    bridge_token_file=token_file,
                    memory_dir=root / "mem",
                    quest_catalog_path=root / "missing-quests.json",
                    poll_interval_sec=0.01,
                )
                mcp = CompanionMcpServer(repo_root=root, config=cfg, mirror_notes_path=mirror_notes, sleep_fn=lambda _: None)
                try:
                    init_resp = mcp.handle_jsonrpc({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}})
                    self.assertEqual(init_resp["result"]["serverInfo"]["name"], "gtnh-companion")

                    list_resp = mcp.handle_jsonrpc({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})
                    names = {t["name"] for t in list_resp["result"]["tools"]}
                    self.assertIn("get_situation", names)
                    self.assertIn("get_quest_progress", names)
                    self.assertIn("say_in_chat", names)
                    self.assertIn("wait_for_game_event", names)

                    prop_resp = mcp.handle_jsonrpc(
                        {
                            "jsonrpc": "2.0",
                            "id": 3,
                            "method": "tools/call",
                            "params": {"name": "record_proposal", "arguments": {"title": "明天搬去海边", "detail": "待确认"}},
                        }
                    )
                    self.assertFalse(prop_resp["result"]["isError"])
                    self.assertTrue(mirror_notes.is_file())
                    self.assertIn("明天搬去海边", mirror_notes.read_text(encoding="utf-8"))

                    chat_resp = mcp.handle_jsonrpc(
                        {
                            "jsonrpc": "2.0",
                            "id": 4,
                            "method": "tools/call",
                            "params": {"name": "say_in_chat", "arguments": {"text": "收到，我先去看看箱子"}},
                        }
                    )
                    self.assertFalse(chat_resp["result"]["isError"])
                    self.assertEqual(srv.sent_chats[-1], "收到，我先去看看箱子")

                    # Test reactive event watcher + @bot mention filter + instant emergency stop reflex.
                    cursor_file = root / "cursor.json"
                    srv.push_event(
                        "chat",
                        {
                            "kind": "system",
                            "sender": None,
                            "message": "serverutilities.chat.format",
                            "raw_json": '{"translate":"serverutilities.chat.format","with":[{"extra":[{"extra":["<","SampleOwner",">"," "],"text":""},{"extra":["跟别人聊天不带at"],"text":""}],"text":""}]}',
                            "is_self": False,
                        },
                    )
                    srv.push_event(
                        "chat",
                        {
                            "kind": "system",
                            "sender": None,
                            "message": "serverutilities.chat.format",
                            "raw_json": '{"translate":"serverutilities.chat.format","with":[{"extra":[{"extra":["<","SampleOwner",">"," "],"text":""},{"extra":["@bot 停"],"text":""}],"text":""}]}',
                            "is_self": False,
                        },
                    )
                    # Set cursor to 0 so watcher skips seq 1 (no @bot) and wakes on seq 2 (@bot 停).
                    cursor_file.write_text('{"seq": 0}', encoding="utf-8")
                    watched = wait_next_event(
                        config=cfg,
                        repo_root=root,
                        cursor_file=cursor_file,
                        mirror_notes=mirror_notes,
                        max_wait_sec=2.0,
                        sleep_fn=lambda _: None,
                    )
                    self.assertTrue(watched["ok"])
                    self.assertEqual(len(watched["events"]), 1)
                    self.assertEqual(watched["events"][0]["data"]["sender"], "SampleOwner")
                    self.assertEqual(watched["events"][0]["data"]["message"], "@bot 停")
                    self.assertEqual(watched["events"][0]["reflex"], "emergency_stop_executed")
                    self.assertGreaterEqual(srv.move_stops, 1)

                    # Universal block interact (bed/lever), leave_bed, generic container open + move_slot + close.
                    inter = mcp.call_tool("interact_block", {"x": 11, "y": 64, "z": -5})
                    self.assertTrue(inter["ok"])
                    self.assertIn((11, 64, -5), srv.block_use_calls)

                    lb = mcp.call_tool("leave_bed", {})
                    self.assertTrue(lb["ok"])
                    self.assertEqual(srv.leave_bed_calls, 1)

                    opened = mcp.call_tool("open_block_container", {"x": 11, "y": 64, "z": -5})
                    self.assertTrue(opened["ok"])
                    self.assertEqual(opened["properties"]["0"], 1600)

                    moved = mcp.call_tool("move_container_slot", {"from_slot": 54, "to_slot": 1, "one_only": False})
                    self.assertTrue(moved["ok"])
                    self.assertEqual(srv.container_clicks, [(54, 0, 0), (1, 0, 0)])

                    closed = mcp.call_tool("close_container", {})
                    self.assertTrue(closed["ok"])

                    unk = mcp.call_tool("get_unknown_packets", {})
                    self.assertTrue(unk["ok"])
                    self.assertEqual(unk["channels"][0]["channel"], "visualprospecting")
                finally:
                    mcp.close()
        finally:
            srv.close()


if __name__ == "__main__":
    unittest.main()
