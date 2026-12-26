#!/usr/bin/env python3
"""Reactive background event watcher for Antigravity Live Workspace (zero LLM calls while idle)."""

from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path
from typing import Any

from brain.agent import attach_context, is_emergency_stop_message, normalize_chat_event_data, should_wake_on_chat
from brain.bridge_client import BridgeClient, BridgeError
from brain.config import BrainConfig
from brain.memory import MemoryStore


def _load_cursor(path: Path) -> int | None:
    if not path.is_file():
        return None
    try:
        return int(json.loads(path.read_text(encoding="utf-8")).get("seq"))
    except (ValueError, TypeError, json.JSONDecodeError, OSError):
        return None


def _save_cursor(path: Path, seq: int) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps({"seq": int(seq)}), encoding="utf-8")


def wait_next_event(
    config: BrainConfig,
    repo_root: Path,
    cursor_file: Path,
    mirror_notes: Path | None = None,
    max_wait_sec: float = 0.0,
    sleep_fn=time.sleep,
) -> dict[str, Any]:
    token_file = config.bridge_token_file if config.bridge_token_file.is_absolute() else (repo_root / config.bridge_token_file)
    memory_dir = config.memory_dir if config.memory_dir.is_absolute() else (repo_root / config.memory_dir)

    bridge = BridgeClient.from_token_file(token_file, wait_timeout_sec=30.0)
    memory = MemoryStore(memory_dir, mirror_notes_path=mirror_notes)
    owner_set = {p.lower() for p in config.owner_players}

    try:
        st = bridge.get_state()
        latest_now = int(st.get("latest_event_seq") or 0)
        saved = _load_cursor(cursor_file)
        # If MCC restarted (latest_now < saved), reset cursor cleanly.
        seq = saved if (saved is not None and saved <= latest_now) else latest_now
        _save_cursor(cursor_file, seq)

        deadline = (time.monotonic() + max_wait_sec) if max_wait_sec > 0 else None
        while True:
            payload = bridge.get_events(since=seq, limit=100)
            evs = payload.get("events") or []
            wake: list[dict[str, Any]] = []
            for ev in evs:
                ev_seq = int(ev.get("seq") or 0)
                if ev_seq > seq:
                    seq = ev_seq
                ev_type = str(ev.get("type") or "")
                data = ev.get("data") or {}
                if ev_type == "chat":
                    data = normalize_chat_event_data(data, config.bot_name)
                    if should_wake_on_chat(data, config):
                        sender = str(data.get("sender") or "")
                        msg = str(data.get("message") or "").strip()
                        is_owner = sender.lower() in owner_set
                        data = {**data, "is_owner": is_owner, "role": "owner" if is_owner else "player"}
                        memory.add_episode("chat", sender, msg)
                        ev = {**ev, "data": data}
                        if is_owner and is_emergency_stop_message(msg, config):
                            try:
                                bridge.move_stop()
                                bridge.block_stop()
                                bridge.chat_send("好，我先停住不动了。")
                            except BridgeError:
                                pass
                            ev = {**ev, "reflex": "emergency_stop_executed"}
                        wake.append(ev)
                elif ev_type == "health" and data.get("is_damage"):
                    hp = data.get("health")
                    try:
                        bridge.move_stop()
                        bridge.chat_send(f"哎呀我挨打了，现在血量 {hp}，先原地停住！")
                    except BridgeError:
                        pass
                    memory.add_episode("health", config.bot_name, f"受到伤害，当前血量 {hp}")
                    ev = {**ev, "reflex": "damage_stop_executed"}
                    wake.append(ev)
                elif ev_type == "quests" and int(data.get("pending_invites") or 0) > 0:
                    wake.append(ev)
                elif ev_type in ("disconnect", "vp_markers", "gtnh_team_invite"):
                    wake.append(ev)

            if evs:
                _save_cursor(cursor_file, seq)
            # Never consume a reminder on the same pass as a chat, stop or disconnect.
            if not wake:
                wake = memory.check_wakeups(bridge)
            if wake:
                attach_context(bridge, wake, config)
                memory.note_live_turn(wake)
                return {"ok": True, "cursor": seq, "events": wake}
            if deadline is not None and time.monotonic() >= deadline:
                return {"ok": True, "cursor": seq, "timed_out": True, "events": []}
            sleep_fn(config.poll_interval_sec)
    finally:
        memory.close()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Wait for the next wake-worthy GTNH game event.")
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parent.parent)
    parser.add_argument("--env", type=Path, default=None)
    parser.add_argument("--cursor-file", type=Path, default=None)
    parser.add_argument("--mirror-notes", type=Path, default=None)
    parser.add_argument("--timeout", type=float, default=0.0, help="0 means wait indefinitely until an event arrives.")
    args = parser.parse_args(argv)

    env_path = args.env if args.env is not None else (args.repo_root / "data" / "local" / "brain.env")
    cursor_file = args.cursor_file or (args.repo_root / ".research" / "stage0" / "manual" / "watcher-cursor.json")
    config = BrainConfig.load(env_file=env_path)

    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    try:
        res = wait_next_event(
            config=config,
            repo_root=args.repo_root,
            cursor_file=cursor_file,
            mirror_notes=args.mirror_notes,
            max_wait_sec=args.timeout,
        )
        print(json.dumps(res, ensure_ascii=False))
        return 0
    except BridgeError as exc:
        print(json.dumps({"ok": False, "error": "bridge_error", "detail": str(exc)}, ensure_ascii=False))
        return 1
    except KeyboardInterrupt:
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
