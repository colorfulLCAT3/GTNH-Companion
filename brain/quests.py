"""Offline Chinese GTNH quest tree merged with live BetterQuesting progress from MCC."""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any


def is_quest_unlocked(quest: dict[str, Any], completed_ids: set[str]) -> bool:
    """Evaluate BetterQuesting prerequisite logic (AND / OR / XOR)."""
    prereqs = quest.get("prereqs") or []
    if not prereqs:
        return True
    done_count = sum(1 for p in prereqs if p in completed_ids)
    logic = str(quest.get("logic") or "AND").upper()
    if logic == "OR":
        return done_count >= 1
    if logic == "XOR":
        return done_count == 1
    return done_count == len(prereqs)


def format_task_summary(tasks: list[dict[str, Any]]) -> list[str]:
    parts: list[str] = []
    for t in tasks:
        t_type = t.get("type", "")
        if t_type in ("retrieval", "optional_retrieval", "crafting"):
            items = t.get("items") or []
            if items:
                prefix = "[可选]" if t_type == "optional_retrieval" else ("[合成]" if t_type == "crafting" else "")
                parts.append(f"{prefix}{', '.join(items[:6])}")
        elif t_type == "fluid":
            fluids = t.get("fluids") or []
            if fluids:
                parts.append(f"流体: {', '.join(fluids[:4])}")
        elif t_type == "hunt":
            parts.append(f"击杀 {t.get('target', '?')} x{t.get('count', 1)}")
        elif t_type == "location":
            parts.append(f"前往 {t.get('name') or '指定区域'} (dim={t.get('dimension', 0)})")
        elif t_type == "checkbox":
            parts.append("勾选确认")
    return parts


class QuestCatalog:
    """Read-only Chinese GTNH quest tree loaded once from data/local/gtnh-2.9.3-zh_CN.quests.json."""

    def __init__(self, data: dict[str, Any]):
        self.chapters: list[dict[str, Any]] = list(data.get("chapters") or [])
        self.quests: dict[str, dict[str, Any]] = dict(data.get("quests") or {})
        self.chapter_by_id: dict[str, dict[str, Any]] = {c["id"]: c for c in self.chapters}
        self.chapter_order: dict[str, int] = {c["id"]: idx for idx, c in enumerate(self.chapters)}

    @classmethod
    def load_optional(cls, path: Path | None) -> "QuestCatalog | None":
        if path is None or not path.is_file():
            return None
        raw = json.loads(path.read_text(encoding="utf-8"))
        if raw.get("format") != "gtnh-companion-quest-catalog":
            return None
        return cls(raw)

    def summarize_progress(
        self,
        live_quests: dict[str, Any],
        chapter_query: str = "",
        limit: int = 12,
    ) -> dict[str, Any]:
        completed_ids = set(live_quests.get("completed_quest_ids") or [])
        in_progress_ids = set(live_quests.get("in_progress_quest_ids") or [])
        q_filter = chapter_query.strip().lower()

        chapter_stats: list[dict[str, Any]] = []
        unlocked: list[tuple[tuple[int, int, int], dict[str, Any]]] = []

        for idx, ch in enumerate(self.chapters):
            qids = [qid for qid in ch.get("quest_ids", []) if qid in self.quests]
            if not qids:
                continue
            done_in_ch = sum(1 for qid in qids if qid in completed_ids)
            matches_filter = not q_filter or q_filter in ch["name"].lower()

            if done_in_ch > 0 or idx < 4 or (q_filter and matches_filter):
                chapter_stats.append(
                    {
                        "name": ch["name"],
                        "order": idx,
                        "completed": done_in_ch,
                        "total": len(qids),
                    }
                )

            if not matches_filter:
                continue

            for q_pos, qid in enumerate(qids):
                if qid in completed_ids:
                    continue
                q = self.quests[qid]
                if q.get("visibility") == "HIDDEN":
                    continue
                if not is_quest_unlocked(q, completed_ids):
                    continue
                # Prioritize chapters where progress is active, then earlier chapters, then main quests.
                in_active_ch = 0 if done_in_ch > 0 else 1
                in_prog = 0 if qid in in_progress_ids else 1
                main_rank = 0 if q.get("is_main") else 1
                sort_key = (in_active_ch, in_prog, idx * 1000 + main_rank * 500 + q_pos)
                unlocked.append(
                    (
                        sort_key,
                        {
                            "id": qid,
                            "name": q["name"],
                            "chapter": ch["name"],
                            "is_main": bool(q.get("is_main")),
                            "in_progress": qid in in_progress_ids,
                            "tasks": format_task_summary(q.get("tasks") or []),
                        },
                    )
                )

        unlocked.sort(key=lambda pair: pair[0])
        return {
            "ok": True,
            "synced": bool(live_quests.get("synced")),
            "party": live_quests.get("party"),
            "pending_invites": live_quests.get("pending_invites") or [],
            "completed_total": len(completed_ids),
            "quest_total": len(self.quests),
            "chapters": chapter_stats[:12],
            "unlocked_next": [item for _, item in unlocked[: max(1, min(30, int(limit)))]],
        }

    def search_quests(
        self,
        query: str,
        live_quests: dict[str, Any],
        limit: int = 6,
    ) -> dict[str, Any]:
        q_norm = query.strip().lower()
        if not q_norm:
            return {"ok": False, "error": "empty_query"}

        completed_ids = set(live_quests.get("completed_quest_ids") or [])
        in_progress_ids = set(live_quests.get("in_progress_quest_ids") or [])
        scored: list[tuple[tuple[int, int], dict[str, Any]]] = []

        for qid, q in self.quests.items():
            name_l = q["name"].lower()
            tasks_text = " ".join(format_task_summary(q.get("tasks") or [])).lower()
            desc_l = str(q.get("desc") or "").lower()

            score = 99
            if q_norm == name_l:
                score = 0
            elif q_norm in name_l:
                score = 1
            elif q_norm in tasks_text:
                score = 2
            elif q_norm in desc_l:
                score = 3
            else:
                continue

            ch = self.chapter_by_id.get(q.get("chapter_id", ""))
            ch_order = self.chapter_order.get(q.get("chapter_id", ""), 999)
            if qid in completed_ids:
                status = "completed"
                missing_prereqs: list[str] = []
            elif is_quest_unlocked(q, completed_ids):
                status = "in_progress" if qid in in_progress_ids else "unlocked"
                missing_prereqs = []
            else:
                status = "locked"
                missing_prereqs = [
                    self.quests[p]["name"] for p in (q.get("prereqs") or []) if p in self.quests and p not in completed_ids
                ][:5]

            scored.append(
                (
                    (score, ch_order),
                    {
                        "id": qid,
                        "name": q["name"],
                        "chapter": ch["name"] if ch else "未分类",
                        "status": status,
                        "is_main": bool(q.get("is_main")),
                        "tasks": format_task_summary(q.get("tasks") or []),
                        "missing_prereqs": missing_prereqs,
                        "desc": q.get("desc", ""),
                    },
                )
            )

        scored.sort(key=lambda pair: pair[0])
        return {
            "ok": True,
            "query": query,
            "synced": bool(live_quests.get("synced")),
            "matches": [item for _, item in scored[: max(1, min(15, int(limit)))]],
        }
