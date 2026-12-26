"""Layered SQLite + Markdown memory for GTNH Companion (landmarks, chests, proposals vs authorized tasks)."""

from __future__ import annotations

import json
import sqlite3
from datetime import datetime, timezone
from pathlib import Path
from typing import Any
from brain.wakeups import Wakeups, describe

VALID_TASK_STATUSES = ("proposal", "authorized", "in_progress", "done", "cancelled")


def _utc_now() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


class MemoryStore:
    """Persistent teammate memory with explicit proposal-vs-authorization tracking."""

    def __init__(self, directory: Path, mirror_notes_path: Path | None = None):
        self.directory = Path(directory)
        self.directory.mkdir(parents=True, exist_ok=True)
        self.db_path = self.directory / "memory.db"
        self.notes_path = self.directory / "notes.md"
        self.mirror_notes_path = Path(mirror_notes_path) if mirror_notes_path is not None else None
        self._conn = sqlite3.connect(str(self.db_path), check_same_thread=False)
        self._conn.row_factory = sqlite3.Row
        self._conn.execute("PRAGMA foreign_keys=ON")
        self._init_schema()
        self.wakeups = Wakeups(self._conn)

    def close(self) -> None:
        self._conn.close()

    def _init_schema(self) -> None:
        self._conn.executescript(
            """
            CREATE TABLE IF NOT EXISTS landmarks (
                name TEXT PRIMARY KEY,
                dimension INTEGER NOT NULL,
                x INTEGER NOT NULL,
                y INTEGER NOT NULL,
                z INTEGER NOT NULL,
                note TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS chest_snapshots (
                pos_key TEXT PRIMARY KEY,
                dimension INTEGER NOT NULL,
                x INTEGER NOT NULL,
                y INTEGER NOT NULL,
                z INTEGER NOT NULL,
                title TEXT NOT NULL DEFAULT '',
                items_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS tasks (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                detail TEXT NOT NULL DEFAULT '',
                status TEXT NOT NULL,
                proposed_by TEXT NOT NULL DEFAULT '',
                authorized_by TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS episodes (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_utc TEXT NOT NULL,
                kind TEXT NOT NULL,
                speaker TEXT NOT NULL DEFAULT '',
                content TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS live_turn (
                id INTEGER PRIMARY KEY CHECK(id=1), actor TEXT NOT NULL, owner INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS mining_authorizations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                task_id INTEGER,
                authorized_by TEXT NOT NULL,
                server_key TEXT NOT NULL DEFAULT 'default',
                dimension INTEGER NOT NULL,
                zone_name TEXT NOT NULL DEFAULT '',
                bounds_json TEXT NOT NULL,
                allowed_actions_json TEXT NOT NULL,
                target_materials_json TEXT NOT NULL DEFAULT '[]',
                max_blocks INTEGER NOT NULL,
                max_harvest INTEGER NOT NULL,
                time_limit_sec INTEGER NOT NULL,
                deposit_chest_json TEXT,
                status TEXT NOT NULL DEFAULT 'active',
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS mining_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                auth_id INTEGER NOT NULL,
                server_key TEXT NOT NULL DEFAULT 'default',
                dimension INTEGER NOT NULL,
                status TEXT NOT NULL,
                phase TEXT NOT NULL DEFAULT 'init',
                blocks_broken INTEGER NOT NULL DEFAULT 0,
                blocks_without_pickup INTEGER NOT NULL DEFAULT 0,
                harvest_total INTEGER NOT NULL DEFAULT 0,
                harvest_json TEXT NOT NULL DEFAULT '{}',
                waypoints_json TEXT NOT NULL DEFAULT '[]',
                hazards_json TEXT NOT NULL DEFAULT '[]',
                deposited_json TEXT NOT NULL DEFAULT '{}',
                unloaded_reason TEXT NOT NULL DEFAULT '',
                last_reason TEXT NOT NULL DEFAULT '',
                started_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                ended_at TEXT
            );

            CREATE TABLE IF NOT EXISTS mine_sites (
                site_key TEXT PRIMARY KEY,
                server_key TEXT NOT NULL,
                dimension INTEGER NOT NULL,
                zone_name TEXT NOT NULL,
                vein_key TEXT NOT NULL DEFAULT '',
                entrance_json TEXT,
                observed_y_min INTEGER,
                observed_y_max INTEGER,
                waypoints_json TEXT NOT NULL DEFAULT '[]',
                safe_stands_json TEXT NOT NULL DEFAULT '[]',
                hazards_json TEXT NOT NULL DEFAULT '[]',
                last_harvest_json TEXT NOT NULL DEFAULT '{}',
                total_harvested INTEGER NOT NULL DEFAULT 0,
                notes TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL
            );
            """
        )
        self._conn.commit()

    # --- Landmarks ---
    def save_landmark(self, name: str, dimension: int, x: int, y: int, z: int, note: str = "") -> dict[str, Any]:
        clean_name = name.strip()
        if not clean_name:
            raise ValueError("Landmark name cannot be empty.")
        now = _utc_now()
        self._conn.execute(
            """
            INSERT INTO landmarks (name, dimension, x, y, z, note, updated_at)
            VALUES (?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(name) DO UPDATE SET
                dimension = excluded.dimension,
                x = excluded.x,
                y = excluded.y,
                z = excluded.z,
                note = excluded.note,
                updated_at = excluded.updated_at
            """,
            (clean_name, int(dimension), int(x), int(y), int(z), note.strip(), now),
        )
        self._conn.commit()
        self.export_markdown()
        return {"name": clean_name, "dimension": int(dimension), "x": int(x), "y": int(y), "z": int(z), "note": note.strip()}

    def get_landmark(self, name: str) -> dict[str, Any] | None:
        row = self._conn.execute(
            "SELECT * FROM landmarks WHERE lower(name) = lower(?)", (name.strip(),)
        ).fetchone()
        return dict(row) if row else None

    def list_landmarks(self) -> list[dict[str, Any]]:
        rows = self._conn.execute("SELECT * FROM landmarks ORDER BY updated_at DESC").fetchall()
        return [dict(r) for r in rows]

    # --- Chest Snapshots ---
    def save_chest_snapshot(
        self,
        dimension: int,
        x: int,
        y: int,
        z: int,
        title: str,
        items: list[dict[str, Any]],
    ) -> dict[str, Any]:
        pos_key = f"{int(dimension)}:{int(x)},{int(y)},{int(z)}"
        compact_items = [
            {
                "slot": it.get("slot"),
                "label": it.get("label") or it.get("display_name") or it.get("registry_name"),
                "registry_name": it.get("registry_name"),
                "damage": it.get("damage"),
                "count": it.get("count"),
            }
            for it in items
        ]
        now = _utc_now()
        self._conn.execute(
            """
            INSERT INTO chest_snapshots (pos_key, dimension, x, y, z, title, items_json, updated_at)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(pos_key) DO UPDATE SET
                title = excluded.title,
                items_json = excluded.items_json,
                updated_at = excluded.updated_at
            """,
            (pos_key, int(dimension), int(x), int(y), int(z), title.strip(), json.dumps(compact_items, ensure_ascii=False), now),
        )
        self._conn.commit()
        self.export_markdown()
        return {"pos_key": pos_key, "item_count": len(compact_items)}

    def search_chests(self, query: str) -> list[dict[str, Any]]:
        q = query.strip().lower()
        rows = self._conn.execute("SELECT * FROM chest_snapshots ORDER BY updated_at DESC").fetchall()
        matches: list[dict[str, Any]] = []
        for row in rows:
            items = json.loads(row["items_json"])
            hit_items = [
                it for it in items
                if not q
                or q in str(it.get("label", "")).lower()
                or q in str(it.get("registry_name", "")).lower()
            ]
            if hit_items or not q:
                matches.append(
                    {
                        "dimension": row["dimension"],
                        "x": row["x"],
                        "y": row["y"],
                        "z": row["z"],
                        "title": row["title"],
                        "updated_at": row["updated_at"],
                        "items": hit_items,
                    }
                )
        return matches

    # --- Tasks / Commitments (Proposal vs Authorization) ---
    def add_task(
        self,
        title: str,
        detail: str = "",
        status: str = "proposal",
        proposed_by: str = "",
        authorized_by: str = "",
    ) -> dict[str, Any]:
        if status not in VALID_TASK_STATUSES:
            raise ValueError(f"Invalid task status: {status}")
        if status in ("authorized", "in_progress") and not authorized_by:
            raise ValueError("Authorized or in_progress task must record authorized_by.")
        now = _utc_now()
        cur = self._conn.execute(
            """
            INSERT INTO tasks (title, detail, status, proposed_by, authorized_by, created_at, updated_at)
            VALUES (?, ?, ?, ?, ?, ?, ?)
            """,
            (title.strip(), detail.strip(), status, proposed_by.strip(), authorized_by.strip(), now, now),
        )
        self._conn.commit()
        self.export_markdown()
        return self.get_task(int(cur.lastrowid)) or {}

    def get_task(self, task_id: int) -> dict[str, Any] | None:
        row = self._conn.execute("SELECT * FROM tasks WHERE id = ?", (int(task_id),)).fetchone()
        return dict(row) if row else None

    def update_task_status(
        self,
        task_id: int,
        status: str,
        authorized_by: str | None = None,
        detail_append: str | None = None,
    ) -> dict[str, Any] | None:
        if status not in VALID_TASK_STATUSES:
            raise ValueError(f"Invalid task status: {status}")
        existing = self.get_task(task_id)
        if not existing:
            return None
        auth = authorized_by.strip() if authorized_by else existing["authorized_by"]
        if status in ("authorized", "in_progress") and not auth:
            raise ValueError("Cannot authorize task without authorized_by.")
        detail = existing["detail"]
        if detail_append:
            detail = f"{detail}\n{detail_append.strip()}".strip()
        now = _utc_now()
        self._conn.execute(
            "UPDATE tasks SET status = ?, authorized_by = ?, detail = ?, updated_at = ? WHERE id = ?",
            (status, auth, detail, now, int(task_id)),
        )
        self._conn.commit()
        self.export_markdown()
        return self.get_task(task_id)

    def list_tasks(self, include_closed: bool = False) -> list[dict[str, Any]]:
        if include_closed:
            rows = self._conn.execute("SELECT * FROM tasks ORDER BY id DESC").fetchall()
        else:
            rows = self._conn.execute(
                "SELECT * FROM tasks WHERE status IN ('proposal', 'authorized', 'in_progress') ORDER BY id DESC"
            ).fetchall()
        return [dict(r) for r in rows]

    # --- Episodes ---
    def note_live_turn(self, events):
        """Pass attribution from the separate Live watcher process to the MCP server."""
        senders = {e["data"]["sender"]: e["data"].get("is_owner", False)
                   for e in events if e.get("type") == "chat"}
        if senders:
            actor = next(iter(senders)) if len(senders) == 1 else "group"
            owner = len(senders) == 1 and all(senders.values())
        else:
            actor, owner = "companion", False
        with self._conn:
            self._conn.execute("INSERT OR REPLACE INTO live_turn VALUES (1,?,?)", (actor, int(owner)))

    def live_turn(self):
        row = self._conn.execute("SELECT actor,owner FROM live_turn WHERE id=1").fetchone()
        return (row[0], bool(row[1])) if row else None

    def check_wakeups(self, bridge, now=None):
        events = self.wakeups.check(bridge, now)
        if events:
            self.export_markdown()
        return events

    def add_episode(self, kind: str, speaker: str, content: str) -> None:
        self._conn.execute(
            "INSERT INTO episodes (ts_utc, kind, speaker, content) VALUES (?, ?, ?, ?)",
            (_utc_now(), kind.strip(), speaker.strip(), content.strip()[:500]),
        )
        # Keep table bounded to last 500 episodes.
        self._conn.execute(
            "DELETE FROM episodes WHERE id NOT IN (SELECT id FROM episodes ORDER BY id DESC LIMIT 500)"
        )
        self._conn.commit()

    def recent_episodes(self, limit: int = 12) -> list[dict[str, Any]]:
        rows = self._conn.execute(
            "SELECT * FROM episodes ORDER BY id DESC LIMIT ?", (max(1, min(50, int(limit))),)
        ).fetchall()
        return [dict(r) for r in reversed(rows)]

    # --- Mining Authorizations, Runs, and Observed Mine Sites ---
    def create_mining_authorization(
        self,
        *,
        authorized_by: str,
        dimension: int,
        bounds: dict[str, Any],
        max_blocks: int,
        max_harvest: int,
        time_limit_sec: int,
        expires_at: str,
        server_key: str = "default",
        zone_name: str = "",
        task_id: int | None = None,
        allowed_actions: list[str] | None = None,
        target_materials: list[str] | None = None,
        deposit_chest: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        if not authorized_by.strip():
            raise ValueError("authorized_by is required")
        now = _utc_now()
        actions = allowed_actions or ["mine_exposed_ores", "return_home", "deposit_to_chest"]
        cur = self._conn.execute(
            """
            INSERT INTO mining_authorizations (
                task_id, authorized_by, server_key, dimension, zone_name, bounds_json,
                allowed_actions_json, target_materials_json, max_blocks, max_harvest,
                time_limit_sec, deposit_chest_json, status, created_at, expires_at
            ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 'active', ?, ?)
            """,
            (
                task_id,
                authorized_by.strip(),
                server_key.strip() or "default",
                int(dimension),
                zone_name.strip(),
                json.dumps(bounds, ensure_ascii=False),
                json.dumps(actions, ensure_ascii=False),
                json.dumps(target_materials or [], ensure_ascii=False),
                int(max_blocks),
                int(max_harvest),
                int(time_limit_sec),
                json.dumps(deposit_chest, ensure_ascii=False) if deposit_chest is not None else None,
                now,
                expires_at,
            ),
        )
        self._conn.commit()
        self.export_markdown()
        return self.get_mining_authorization(int(cur.lastrowid)) or {}

    def get_mining_authorization(self, auth_id: int) -> dict[str, Any] | None:
        row = self._conn.execute("SELECT * FROM mining_authorizations WHERE id = ?", (int(auth_id),)).fetchone()
        if not row:
            return None
        d = dict(row)
        d["bounds"] = json.loads(d.pop("bounds_json"))
        d["allowed_actions"] = json.loads(d.pop("allowed_actions_json"))
        d["target_materials"] = json.loads(d.pop("target_materials_json"))
        cj = d.pop("deposit_chest_json")
        d["deposit_chest"] = json.loads(cj) if cj else None
        return d

    def list_mining_authorizations(self, active_only: bool = True) -> list[dict[str, Any]]:
        sql = "SELECT id FROM mining_authorizations"
        if active_only:
            sql += " WHERE status = 'active'"
        sql += " ORDER BY id DESC LIMIT 32"
        rows = self._conn.execute(sql).fetchall()
        out = []
        for r in rows:
            item = self.get_mining_authorization(int(r["id"]))
            if item:
                out.append(item)
        return out

    def revoke_mining_authorization(self, auth_id: int, status: str = "revoked") -> bool:
        with self._conn:
            changed = self._conn.execute(
                "UPDATE mining_authorizations SET status = ? WHERE id = ?",
                (status, int(auth_id)),
            ).rowcount
        if changed:
            self.export_markdown()
        return bool(changed)

    def create_mining_run(self, auth_id: int, server_key: str, dimension: int) -> dict[str, Any]:
        now = _utc_now()
        cur = self._conn.execute(
            """
            INSERT INTO mining_runs (
                auth_id, server_key, dimension, status, phase, started_at, updated_at
            ) VALUES (?, ?, ?, 'running', 'init', ?, ?)
            """,
            (int(auth_id), server_key.strip() or "default", int(dimension), now, now),
        )
        self._conn.commit()
        return self.get_mining_run(int(cur.lastrowid)) or {}

    def update_mining_run(self, run_id: int, **fields: Any) -> dict[str, Any] | None:
        mapping = {
            "status": "status",
            "phase": "phase",
            "blocks_broken": "blocks_broken",
            "blocks_without_pickup": "blocks_without_pickup",
            "harvest_total": "harvest_total",
            "unloaded_reason": "unloaded_reason",
            "last_reason": "last_reason",
            "ended_at": "ended_at",
        }
        json_mapping = {
            "harvest": "harvest_json",
            "waypoints": "waypoints_json",
            "hazards": "hazards_json",
            "deposited": "deposited_json",
        }
        sets: list[str] = ["updated_at = ?"]
        vals: list[Any] = [_utc_now()]
        for k, v in fields.items():
            if k in mapping:
                sets.append(f"{mapping[k]} = ?")
                vals.append(v)
            elif k in json_mapping:
                sets.append(f"{json_mapping[k]} = ?")
                vals.append(json.dumps(v, ensure_ascii=False))
        vals.append(int(run_id))
        with self._conn:
            self._conn.execute(f"UPDATE mining_runs SET {', '.join(sets)} WHERE id = ?", vals)
        return self.get_mining_run(run_id)

    def get_mining_run(self, run_id: int) -> dict[str, Any] | None:
        row = self._conn.execute("SELECT * FROM mining_runs WHERE id = ?", (int(run_id),)).fetchone()
        if not row:
            return None
        d = dict(row)
        d["harvest"] = json.loads(d.pop("harvest_json"))
        d["waypoints"] = json.loads(d.pop("waypoints_json"))
        d["hazards"] = json.loads(d.pop("hazards_json"))
        d["deposited"] = json.loads(d.pop("deposited_json"))
        return d

    def list_mining_runs(self, limit: int = 10) -> list[dict[str, Any]]:
        rows = self._conn.execute(
            "SELECT id FROM mining_runs ORDER BY id DESC LIMIT ?", (max(1, min(50, int(limit))),)
        ).fetchall()
        return [r for r in (self.get_mining_run(int(x["id"])) for x in rows) if r]

    def mark_stale_running_mining_runs(self, reason: str = "restarted_needs_recheck") -> int:
        now = _utc_now()
        with self._conn:
            changed = self._conn.execute(
                """
                UPDATE mining_runs
                SET status = 'paused_recheck', phase = 'recheck_required', last_reason = ?, updated_at = ?
                WHERE status = 'running'
                """,
                (reason, now),
            ).rowcount
        return int(changed)

    def save_mine_site(
        self,
        *,
        server_key: str,
        dimension: int,
        zone_name: str,
        vein_key: str = "",
        entrance: dict[str, int] | None = None,
        observed_y: int | None = None,
        waypoints: list[dict[str, int]] | None = None,
        safe_stands: list[dict[str, int]] | None = None,
        hazards: list[dict[str, Any]] | None = None,
        harvest_delta: dict[str, int] | None = None,
        notes: str = "",
    ) -> dict[str, Any]:
        skey = server_key.strip() or "default"
        zname = zone_name.strip() or f"dim{int(dimension)}_mine"
        site_key = f"{skey}:{int(dimension)}:{zname.lower()}"
        existing = self.get_mine_site(site_key)

        obs_min = existing.get("observed_y_min") if existing else None
        obs_max = existing.get("observed_y_max") if existing else None
        if observed_y is not None:
            oy = int(observed_y)
            obs_min = oy if obs_min is None else min(int(obs_min), oy)
            obs_max = oy if obs_max is None else max(int(obs_max), oy)

        merged_entrance = entrance if entrance is not None else (existing.get("entrance") if existing else None)
        merged_wp = waypoints if waypoints is not None else (existing.get("waypoints") if existing else [])
        merged_stands = safe_stands if safe_stands is not None else (existing.get("safe_stands") if existing else [])
        merged_hazards = list(existing.get("hazards") or []) if existing else []
        if hazards:
            for h in hazards:
                if h not in merged_hazards:
                    merged_hazards.append(h)
            merged_hazards = merged_hazards[-24:]
        added_total = sum(int(v) for v in (harvest_delta or {}).values() if int(v) > 0)
        total_harvested = int(existing.get("total_harvested") or 0) + added_total if existing else added_total
        last_harvest = harvest_delta if harvest_delta else (existing.get("last_harvest") if existing else {})
        merged_notes = notes.strip() or (existing.get("notes", "") if existing else "")
        merged_vein = vein_key.strip() or (existing.get("vein_key", "") if existing else "")
        now = _utc_now()

        self._conn.execute(
            """
            INSERT INTO mine_sites (
                site_key, server_key, dimension, zone_name, vein_key, entrance_json,
                observed_y_min, observed_y_max, waypoints_json, safe_stands_json,
                hazards_json, last_harvest_json, total_harvested, notes, updated_at
            ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(site_key) DO UPDATE SET
                vein_key = excluded.vein_key,
                entrance_json = excluded.entrance_json,
                observed_y_min = excluded.observed_y_min,
                observed_y_max = excluded.observed_y_max,
                waypoints_json = excluded.waypoints_json,
                safe_stands_json = excluded.safe_stands_json,
                hazards_json = excluded.hazards_json,
                last_harvest_json = excluded.last_harvest_json,
                total_harvested = excluded.total_harvested,
                notes = excluded.notes,
                updated_at = excluded.updated_at
            """,
            (
                site_key,
                skey,
                int(dimension),
                zname,
                merged_vein,
                json.dumps(merged_entrance, ensure_ascii=False) if merged_entrance else None,
                obs_min,
                obs_max,
                json.dumps(merged_wp[-32:], ensure_ascii=False),
                json.dumps(merged_stands[-16:], ensure_ascii=False),
                json.dumps(merged_hazards, ensure_ascii=False),
                json.dumps(last_harvest, ensure_ascii=False),
                total_harvested,
                merged_notes,
                now,
            ),
        )
        self._conn.commit()
        self.export_markdown()
        return self.get_mine_site(site_key) or {}

    def get_mine_site(self, site_key: str) -> dict[str, Any] | None:
        row = self._conn.execute("SELECT * FROM mine_sites WHERE site_key = ?", (site_key,)).fetchone()
        if not row:
            return None
        d = dict(row)
        ej = d.pop("entrance_json")
        d["entrance"] = json.loads(ej) if ej else None
        d["waypoints"] = json.loads(d.pop("waypoints_json"))
        d["safe_stands"] = json.loads(d.pop("safe_stands_json"))
        d["hazards"] = json.loads(d.pop("hazards_json"))
        d["last_harvest"] = json.loads(d.pop("last_harvest_json"))
        return d

    def list_mine_sites(self, server_key: str | None = None, dimension: int | None = None) -> list[dict[str, Any]]:
        clauses: list[str] = []
        params: list[Any] = []
        if server_key is not None:
            clauses.append("server_key = ?")
            params.append(server_key)
        if dimension is not None:
            clauses.append("dimension = ?")
            params.append(int(dimension))
        where = f" WHERE {' AND '.join(clauses)}" if clauses else ""
        rows = self._conn.execute(f"SELECT site_key FROM mine_sites{where} ORDER BY updated_at DESC LIMIT 32", params).fetchall()
        return [s for s in (self.get_mine_site(str(r["site_key"])) for r in rows) if s]

    # --- Prompt & Markdown Views ---
    def build_context_summary(self) -> str:
        lines: list[str] = []
        pending = self.wakeups.rows()
        if pending:
            lines.append("自主待办（提醒不授予行动权限）")
            lines.extend(describe(row) for row in pending[:10])
        landmarks = self.list_landmarks()[:12]
        if landmarks:
            lines.append("已知地标:")
            for lm in landmarks:
                note = f" ({lm['note']})" if lm["note"] else ""
                lines.append(f"- {lm['name']}: dim={lm['dimension']} ({lm['x']}, {lm['y']}, {lm['z']}){note}")

        tasks = self.list_tasks(include_closed=False)[:12]
        if tasks:
            lines.append("当前约定与任务（严格区分 proposal 提议 与 authorized 已授权）:")
            for t in tasks:
                auth = f", 授权人={t['authorized_by']}" if t["authorized_by"] else ""
                detail = f" - {t['detail']}" if t["detail"] else ""
                lines.append(f"- #{t['id']} [{t['status']}] {t['title']}{auth}{detail}")

        chests = self.search_chests("")[:6]
        if chests:
            lines.append("最近看过的箱子记录:")
            for ch in chests:
                top = ", ".join(f"{it.get('label')}x{it.get('count')}" for it in ch["items"][:8])
                more = f" 等{len(ch['items'])}格" if len(ch["items"]) > 8 else ""
                lines.append(f"- ({ch['x']},{ch['y']},{ch['z']}) [{ch['title'] or '箱子'}]: {top or '空'}{more}")

        sites = self.list_mine_sites()[:6]
        if sites:
            lines.append("已实地观测的矿场记录（与 VP 猜测高度分开）:")
            for s in sites:
                obs_y = f"实测Y={s['observed_y_min']}..{s['observed_y_max']}" if s["observed_y_min"] is not None else "暂无实测Y"
                ent = s.get("entrance")
                ent_s = f" 入口=({ent['x']},{ent['y']},{ent['z']})" if ent else ""
                lines.append(f"- [{s['server_key']}/dim={s['dimension']}] {s['zone_name']}: {obs_y}{ent_s} 累计收获={s['total_harvested']}")

        recent = self.recent_episodes(limit=10)
        if recent:
            lines.append("最近对话/事件:")
            for ep in recent:
                who = f"{ep['speaker']}: " if ep["speaker"] else ""
                lines.append(f"- [{ep['kind']}] {who}{ep['content']}")

        return "\n".join(lines) if lines else "暂无持久化记忆。"

    def export_markdown(self) -> None:
        lines = ["# GTNH Companion 记忆笔记", f"_更新时间 (UTC): {_utc_now()}_", ""]

        lines.append("## 约定与任务")
        tasks = self.list_tasks(include_closed=True)[:30]
        if not tasks:
            lines.append("- （暂无）")
        for t in tasks:
            auth = f" | 授权: {t['authorized_by']}" if t["authorized_by"] else ""
            prop = f" | 提出: {t['proposed_by']}" if t["proposed_by"] else ""
            lines.append(f"- **#{t['id']} [{t['status']}]** {t['title']}{prop}{auth}")
            if t["detail"]:
                lines.append(f"  - {t['detail']}")
        lines.append("")

        lines.append("## 自主待办（UTC，触发仅提醒）")
        lines.extend([describe(row) for row in self.wakeups.rows()] or ["- （暂无）"])
        lines.append("")
        lines.append("## 地标")
        landmarks = self.list_landmarks()
        if not landmarks:
            lines.append("- （暂无）")
        for lm in landmarks:
            note = f" - {lm['note']}" if lm["note"] else ""
            lines.append(f"- **{lm['name']}**: dim={lm['dimension']} `({lm['x']}, {lm['y']}, {lm['z']})`{note}")
        lines.append("")

        lines.append("## 箱子盘点")
        chests = self.search_chests("")
        if not chests:
            lines.append("- （暂无）")
        for ch in chests:
            lines.append(f"- **({ch['x']}, {ch['y']}, {ch['z']})** {ch['title'] or '箱子'} ({ch['updated_at']})")
            for it in ch["items"]:
                lines.append(f"  - Slot {it.get('slot')}: {it.get('label')} x{it.get('count')}")
        lines.append("")

        lines.append("## 实测矿场记录（观测数据，不混用推测高度）")
        sites = self.list_mine_sites()
        if not sites:
            lines.append("- （暂无）")
        for s in sites:
            obs_y = f"实测Y={s['observed_y_min']}..{s['observed_y_max']}" if s["observed_y_min"] is not None else "暂无实测Y"
            ent = s.get("entrance")
            ent_s = f" | 入口=({ent['x']},{ent['y']},{ent['z']})" if ent else ""
            lines.append(f"- **[{s['server_key']}/dim={s['dimension']}] {s['zone_name']}**: {obs_y}{ent_s} | 累计收获={s['total_harvested']} ({s['updated_at']})")
            if s.get("hazards"):
                lines.append(f"  - 危险点: {len(s['hazards'])} 处")
            if s.get("notes"):
                lines.append(f"  - 备注: {s['notes']}")

        content = "\n".join(lines) + "\n"
        self.notes_path.write_text(content, encoding="utf-8")
        if self.mirror_notes_path is not None:
            try:
                self.mirror_notes_path.parent.mkdir(parents=True, exist_ok=True)
                self.mirror_notes_path.write_text(content, encoding="utf-8")
            except OSError:
                pass
