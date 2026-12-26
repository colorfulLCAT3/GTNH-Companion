#!/usr/bin/env python3
"""Pure-stdlib stdio MCP server exposing GTNH Companion game, quest, and memory tools to Antigravity."""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
from pathlib import Path
from typing import Any, TextIO

from brain.agent import attach_context, is_emergency_stop_message, normalize_chat_event_data, should_wake_on_chat
from brain.bridge_client import BridgeClient, BridgeError
from brain.config import BrainConfig
from brain.memory import MemoryStore
from brain import mining, veins, wakeups
from brain.ore_catalog import OreVeinCatalog
from brain.quests import QuestCatalog
from brain.skills import OWNER_TOOLS, SkillExecutor, split_chat_chunks

MCP_PROTOCOL_VERSION = "2024-11-05"


class CompanionMcpServer:
    """JSON-RPC 2.0 stdio MCP server backed by MCC's 127.0.0.1 bridge, SQLite memory, and Chinese quest tree."""

    def __init__(
        self,
        repo_root: Path,
        config: BrainConfig,
        mirror_notes_path: Path | None = None,
        sleep_fn=time.sleep,
    ):
        self.repo_root = Path(repo_root)
        self.config = config
        self._sleep = sleep_fn
        self._token_file = self._resolve_path(config.bridge_token_file)
        self._memory_dir = self._resolve_path(config.memory_dir)
        self._quest_path = self._resolve_path(config.quest_catalog_path)
        self._ore_vein_path = self._resolve_path(config.ore_vein_catalog_path)
        self.memory = MemoryStore(self._memory_dir, mirror_notes_path=mirror_notes_path)
        self.memory.export_markdown()
        self.quest_catalog = QuestCatalog.load_optional(self._quest_path)
        self.ore_catalog, self._ore_catalog_status = OreVeinCatalog.load_optional(self._ore_vein_path)
        self.mining_manager = mining.MiningTaskManager(
            memory=self.memory,
            ore_catalog=self.ore_catalog,
            owner_players=config.owner_players,
            allow_xray_config=config.mining_allow_xray,
            sleep_fn=sleep_fn,
        )
        self._owner_set = {p.lower() for p in config.owner_players}
        self._aliases = tuple(a.lower() for a in (config.bot_name, *config.bot_aliases) if a)
        self._last_event_seq = 0
        self._cursor_initialized = False

    def close(self) -> None:
        if self.mining_manager.is_running():
            self.mining_manager.stop_active_run(reason="mcp_shutdown")
        self.memory.close()

    def _resolve_path(self, p: Path) -> Path:
        return p if p.is_absolute() else (self.repo_root / p)

    def _open_bridge(self) -> BridgeClient:
        return BridgeClient.from_token_file(self._token_file, wait_timeout_sec=0.0, timeout_sec=5.0)

    def _build_executor(self) -> SkillExecutor:
        return SkillExecutor(
            self._open_bridge(),
            self.memory,
            quest_catalog=self.quest_catalog,
            ore_catalog=self.ore_catalog,
            mining_manager=self.mining_manager,
            owner_players=self.config.owner_players,
            allow_xray_config=self.config.mining_allow_xray,
            sleep_fn=self._sleep,
        )

    def list_tools(self) -> list[dict[str, Any]]:
        # Reuse SkillExecutor's exact tool definitions (without requiring an active bridge just to list schemas).
        dummy_exec = SkillExecutor(bridge=None, memory=self.memory, quest_catalog=self.quest_catalog)  # type: ignore[arg-type]
        tools: list[dict[str, Any]] = [
            {
                "name": t.name,
                "description": t.description,
                "inputSchema": t.parameters,
            }
            for t in dummy_exec.tool_specs()
        ]
        tools.extend(
            [
                {
                    "name": "say_in_chat",
                    "description": "在 GTNH 游戏公屏发言（自动清理格式、拦截斜杠命令并按 1.7.10 长度切分）。",
                    "inputSchema": {
                        "type": "object",
                        "properties": {
                            "text": {"type": "string", "description": "要发送到游戏公屏的简短中文内容"},
                        },
                        "required": ["text"],
                    },
                },
                {
                    "name": "poll_events",
                    "description": "非阻塞读取 MCC 控制桥自上次游标以来的新游戏事件（公屏聊天、掉血、移动/箱子/任务状态变化）。",
                    "inputSchema": {
                        "type": "object",
                        "properties": {
                            "since": {"type": "integer", "description": "可选起始事件序号；省略则使用当前游标"},
                            "limit": {"type": "integer", "description": "最多返回条数（默认 50）"},
                        },
                        "required": [],
                    },
                },
                {
                    "name": "wait_for_game_event",
                    "description": "短时等待玩家提及、待办到期、掉血或小队邀请。context_only 仅供理解语境，不能授权。",
                    "inputSchema": {
                        "type": "object",
                        "properties": {
                            "timeout_sec": {"type": "integer", "description": "最多等待秒数（1-45，默认 30）"},
                        },
                        "required": [],
                    },
                },
                {
                    "name": "get_memory_summary",
                    "description": "直接读取当前持久化记忆摘要（地标、箱子盘点、提议与已授权任务、近期对话），无需 MCC 在线。",
                    "inputSchema": {"type": "object", "properties": {}, "required": []},
                },
                {
                    "name": "get_unknown_packets",
                    "description": "查看 MCC 未知数据包黑匣子记录的所有未识别 1.7.10 插件信道与解码错误（含命中次数、字节长、hex 预览和 Base64 样本）。",
                    "inputSchema": {
                        "type": "object",
                        "properties": {
                            "channel": {"type": "string", "description": "可选信道名过滤关键词，如 visualprospecting 或 modularui2"},
                        },
                        "required": [],
                    },
                },
                {
                    "name": "inspect_unknown_packet",
                    "description": "对指定未知信道自动导出捕获样本、扫描本机 GTNH 2.9.3 mods jar 定位处理类并运行 javap 生成协议分析报告（写入 .research/unknown-packets/）。",
                    "inputSchema": {
                        "type": "object",
                        "properties": {
                            "channel": {"type": "string", "description": "要研究的未知信道名，如 visualprospecting 或 modularui2"},
                        },
                        "required": ["channel"],
                    },
                },
            ]
        )
        return tools

    def _is_owner(self, sender: str | None) -> bool:
        return bool(sender) and sender.lower() in self._owner_set

    def _should_wake_on_chat(self, data: dict[str, Any]) -> bool:
        return should_wake_on_chat(data, self.config)

    def _ensure_cursor(self, bridge: BridgeClient) -> None:
        if not self._cursor_initialized:
            st = bridge.get_state()
            self._last_event_seq = int(st.get("latest_event_seq") or 0)
            self._cursor_initialized = True

    def call_tool(self, name: str, arguments: dict[str, Any] | None) -> dict[str, Any]:
        args = arguments if isinstance(arguments, dict) else {}
        actor, is_owner = self.memory.live_turn() or ("local", True)
        if not is_owner and name in OWNER_TOOLS:
            return {"ok": False, "error": "owner_required", "actor": actor}

        # Pure offline tools that work even when MCC is offline.
        if name in wakeups.TOOLS:
            return SkillExecutor(None, self.memory).execute(name, args, actor=actor, is_owner=is_owner)
        if name == "get_memory_summary":
            return {
                "ok": True,
                "summary": self.memory.build_context_summary(),
                "notes_path": str(self.memory.notes_path),
                "quest_catalog_loaded": self.quest_catalog is not None,
                "ore_vein_catalog_loaded": self.ore_catalog is not None,
                "ore_vein_catalog_status": self._ore_catalog_status,
            }
        if name == "lookup_ore_vein":
            return veins.lookup_knowledge(args, catalog=self.ore_catalog)
        if name == "get_mining_status":
            rid = int(args["run_id"]) if args.get("run_id") is not None else None
            return self.mining_manager.get_status(run_id=rid)
        if name == "authorize_mining":
            dummy = SkillExecutor(
                bridge=None,  # type: ignore[arg-type]
                memory=self.memory,
                owner_players=self.config.owner_players,
            )
            return dummy._authorize_mining(args, actor)
        if name == "search_memory":
            q = str(args.get("query", "")).strip()
            return {
                "ok": True,
                "landmarks": self.memory.list_landmarks(),
                "chests": self.memory.search_chests(q),
                "tasks": self.memory.list_tasks(include_closed=False),
                "mine_sites": self.memory.list_mine_sites(),
                "mining_authorizations": self.memory.list_mining_authorizations(active_only=True),
            }
        if name == "record_proposal":
            task = self.memory.add_task(
                title=str(args.get("title", "")),
                detail=str(args.get("detail", "")),
                status="proposal",
                proposed_by=actor,
            )
            return {"ok": True, "task": task}
        if name == "authorize_task":
            dummy = SkillExecutor(bridge=None, memory=self.memory)  # type: ignore[arg-type]
            return dummy._authorize_task(args, actor)
        if name == "update_task_status":
            updated = self.memory.update_task_status(
                int(args["task_id"]),
                str(args["status"]),
                detail_append=str(args.get("note", "")) or None,
            )
            return {"ok": updated is not None, "task": updated}

        # Tools that can degrade gracefully to offline quest lookup if MCC is offline.
        if name == "search_quests":
            if self.quest_catalog is None:
                return {"ok": False, "error": "quest_catalog_not_loaded"}
            try:
                live = self._open_bridge().get_quests()
            except BridgeError:
                live = {"synced": False, "completed_quest_ids": [], "in_progress_quest_ids": []}
            return self.quest_catalog.search_quests(str(args.get("query", "")), live, limit=int(args.get("limit", 6)))

        if name == "inspect_unknown_packet":
            channel = str(args.get("channel") or "").strip()
            if not channel:
                return {"ok": False, "error": "missing_channel"}
            samples: list[dict[str, Any]] = []
            try:
                unknown = self._open_bridge().get_unknown_packets(channel=channel)
                for ch in unknown.get("channels") or []:
                    if str(ch.get("channel", "")).lower() == channel.lower() or not samples:
                        samples = list(ch.get("samples") or [])
                        if str(ch.get("channel", "")).lower() == channel.lower():
                            break
            except BridgeError:
                pass
            from tools.inspect_unknown_packet import research_unknown_channel
            return research_unknown_channel(
                channel=channel,
                samples=samples,
                output_dir=self.repo_root / ".research" / "unknown-packets",
            )

        # Tools requiring live MCC loopback bridge.
        try:
            bridge = self._open_bridge()
        except BridgeError as exc:
            return {
                "ok": False,
                "error": "mcc_bridge_offline",
                "detail": str(exc),
                "hint": "请先启动 MCC 并开启本地控制桥（例如运行 Live/start-mcc.ps1）。",
            }

        if name == "get_unknown_packets":
            ch = str(args.get("channel") or "").strip() or None
            return bridge.get_unknown_packets(channel=ch)

        if name == "say_in_chat":
            chunks = split_chat_chunks(str(args.get("text", "")))
            if not chunks:
                return {"ok": False, "error": "empty_text"}
            sent: list[str] = []
            for idx, chunk in enumerate(chunks):
                if idx > 0:
                    self._sleep(0.85)
                res = bridge.chat_send(chunk)
                if res.get("ok"):
                    sent.append(chunk)
            if sent:
                self.memory.add_episode("reply", self.config.bot_name, " ".join(sent))
            return {"ok": len(sent) > 0, "sent": sent}

        if name == "poll_events":
            if "since" in args and args["since"] is not None:
                since = int(args["since"])
            else:
                self._ensure_cursor(bridge)
                since = self._last_event_seq
            limit = max(1, min(100, int(args.get("limit", 50))))
            payload = bridge.get_events(since=since, limit=limit)
            evs = payload.get("events") or []
            norm_evs: list[dict[str, Any]] = []
            for ev in evs:
                seq = int(ev.get("seq") or 0)
                if seq > self._last_event_seq:
                    self._last_event_seq = seq
                    self._cursor_initialized = True
                if ev.get("type") == "chat" and isinstance(ev.get("data"), dict):
                    data = normalize_chat_event_data(ev["data"], self.config.bot_name)
                    if data.get("kind") == "player":
                        owner = self._is_owner(data.get("sender"))
                        data = {**data, "is_owner": owner, "role": "owner" if owner else "player"}
                    ev = {**ev, "data": data}
                norm_evs.append(ev)
            return {"ok": True, "cursor": self._last_event_seq, "latest_seq": payload.get("latest_seq"), "events": norm_evs}

        if name == "wait_for_game_event":
            timeout = max(1, min(45, int(args.get("timeout_sec", 30))))
            self._ensure_cursor(bridge)
            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline:
                payload = bridge.get_events(since=self._last_event_seq, limit=50)
                evs = payload.get("events") or []
                wake_events: list[dict[str, Any]] = []
                for ev in evs:
                    seq = int(ev.get("seq") or 0)
                    if seq > self._last_event_seq:
                        self._last_event_seq = seq
                    ev_type = str(ev.get("type") or "")
                    data = ev.get("data") or {}
                    if ev_type == "chat":
                        data = normalize_chat_event_data(data, self.config.bot_name)
                        if self._should_wake_on_chat(data):
                            sender = str(data.get("sender") or "")
                            owner = self._is_owner(sender)
                            data = {**data, "is_owner": owner, "role": "owner" if owner else "player"}
                            msg = str(data.get("message") or "").strip()
                            self.memory.add_episode("chat", sender, msg)
                            ev = {**ev, "data": data}
                            if self._is_owner(sender) and is_emergency_stop_message(msg, self.config):
                                if self.mining_manager.is_running():
                                    self.mining_manager.stop_active_run(bridge=bridge, reason="owner_chat_emergency_stop")
                                else:
                                    try:
                                        bridge.move_stop()
                                        bridge.block_stop()
                                    except BridgeError:
                                        pass
                                ev = {**ev, "reflex": "emergency_stop_executed"}
                            wake_events.append(ev)
                    elif ev_type == "health" and data.get("is_damage"):
                        if self.mining_manager.is_running():
                            self.mining_manager.stop_active_run(bridge=bridge, reason="damage_reflex")
                        else:
                            try:
                                bridge.move_stop()
                            except BridgeError:
                                pass
                        ev = {**ev, "reflex": "damage_stop_executed"}
                        wake_events.append(ev)
                    elif ev_type == "quests" and int(data.get("pending_invites") or 0) > 0:
                        wake_events.append(ev)
                    elif ev_type in ("disconnect", "vp_markers", "gtnh_team_invite"):
                        wake_events.append(ev)
                if not wake_events:
                    wake_events = self.memory.check_wakeups(bridge)
                if wake_events:
                    attach_context(bridge, wake_events, self.config)
                    self.memory.note_live_turn(wake_events)
                    return {"ok": True, "timed_out": False, "cursor": self._last_event_seq, "events": wake_events}
                self._sleep(self.config.poll_interval_sec)
            return {"ok": True, "timed_out": True, "cursor": self._last_event_seq, "events": []}

        executor = SkillExecutor(
            bridge,
            self.memory,
            quest_catalog=self.quest_catalog,
            ore_catalog=self.ore_catalog,
            mining_manager=self.mining_manager,
            owner_players=self.config.owner_players,
            allow_xray_config=self.config.mining_allow_xray,
            sleep_fn=self._sleep,
        )
        return executor.execute(name, args, actor=actor, is_owner=is_owner)

    def handle_jsonrpc(self, msg: dict[str, Any]) -> dict[str, Any] | None:
        method = str(msg.get("method") or "")
        req_id = msg.get("id")
        params = msg.get("params") or {}

        # Notifications have no id and expect no reply.
        if req_id is None:
            return None

        if method == "initialize":
            client_ver = str(params.get("protocolVersion") or MCP_PROTOCOL_VERSION)
            return {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "protocolVersion": client_ver,
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "gtnh-companion", "version": "0.1.0"},
                },
            }

        if method == "ping":
            return {"jsonrpc": "2.0", "id": req_id, "result": {}}

        if method == "tools/list":
            return {"jsonrpc": "2.0", "id": req_id, "result": {"tools": self.list_tools()}}

        if method == "tools/call":
            tool_name = str(params.get("name") or "")
            tool_args = params.get("arguments") or {}
            try:
                result = self.call_tool(tool_name, tool_args)
                is_err = not bool(result.get("ok", True))
                return {
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "result": {
                        "content": [{"type": "text", "text": json.dumps(result, ensure_ascii=False)}],
                        "isError": is_err,
                    },
                }
            except Exception as exc:
                return {
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "result": {
                        "content": [{"type": "text", "text": json.dumps({"ok": False, "error": str(exc)}, ensure_ascii=False)}],
                        "isError": True,
                    },
                }

        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "error": {"code": -32601, "message": f"Method not found: {method}"},
        }

    def serve_stdio(self, stdin: TextIO | None = None, stdout: TextIO | None = None) -> None:
        in_stream = stdin or sys.stdin
        out_stream = stdout or sys.stdout
        for raw_line in in_stream:
            line = raw_line.lstrip("\ufeff").strip()
            if not line:
                continue
            try:
                msg = json.loads(line)
            except json.JSONDecodeError as exc:
                err = {"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": f"Parse error: {exc}"}}
                out_stream.write(json.dumps(err, ensure_ascii=False) + "\n")
                out_stream.flush()
                continue

            if not isinstance(msg, dict):
                continue
            reply = self.handle_jsonrpc(msg)
            if reply is not None:
                out_stream.write(json.dumps(reply, ensure_ascii=False) + "\n")
                out_stream.flush()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="GTNH Companion stdio MCP server.")
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parent.parent)
    parser.add_argument("--env", type=Path, default=None)
    parser.add_argument("--mirror-notes", type=Path, default=None)
    args = parser.parse_args(argv)

    env_path = args.env if args.env is not None else (args.repo_root / "data" / "local" / "brain.env")
    mirror_raw = os.environ.get("GTNH_MIRROR_NOTES", "").strip()
    mirror_path = args.mirror_notes or (Path(mirror_raw) if mirror_raw else None)

    config = BrainConfig.load(env_file=env_path)
    server = CompanionMcpServer(repo_root=args.repo_root, config=config, mirror_notes_path=mirror_path)
    try:
        # Force UTF-8 on Windows stdio so Chinese tool output never mojibakes.
        if hasattr(sys.stdin, "reconfigure"):
            sys.stdin.reconfigure(encoding="utf-8")
        if hasattr(sys.stdout, "reconfigure"):
            sys.stdout.reconfigure(encoding="utf-8")
        server.serve_stdio()
        return 0
    finally:
        server.close()


if __name__ == "__main__":
    raise SystemExit(main())
