"""Offline replay against a temporary memory and a loopback MCC substitute."""
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock

from brain.agent import CompanionBrain, chat_context
from brain.config import BrainConfig
from brain.llm import LLMReply, MockLLMAdapter
from brain.memory import MemoryStore
from brain.mcp_server import CompanionMcpServer
from brain.test_brain import _FakeBridgeServer
from brain.watch_events import wait_next_event


def chat(sender, message):
    raw = {"translate": "serverutilities.chat.format", "with": [
        {"text": "", "extra": [{"extra": ["<", sender, ">", " "], "text": ""},
                               {"extra": [message], "text": ""}]}]}
    return {"kind": "system", "raw_json": json.dumps(raw), "message": "serverutilities.chat.format"}


class WakeupTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.mem = MemoryStore(self.root / "mem")
        self.addCleanup(self.mem.close)
        self.w = self.mem.wakeups
        self.bridge = Mock()

    def plan(self, **args):
        return self.w.call("schedule_wakeup", {"reason": "核对矿点", **args}, now=100)

    def test_deadline_dedup_and_restart(self):
        first = self.plan(after_seconds=60)
        self.assertEqual(first["wakeup_id"], self.plan(after_seconds=60)["wakeup_id"])
        self.assertFalse(self.w.check(self.bridge, now=159))
        other = MemoryStore(self.root / "mem")
        self.addCleanup(other.close)
        self.assertEqual(other.check_wakeups(self.bridge, now=160)[0]["data"]["trigger"], "time")
        self.assertFalse(self.w.check(self.bridge, now=161))
        self.assertFalse(self.bridge.mock_calls)

    def test_explicit_timezone_and_cancel(self):
        wake = self.plan(at="1970-01-01T08:03:00+08:00")
        self.assertEqual(wake["due_utc"], "1970-01-01T00:03:00+00:00")
        self.w.call("cancel_wakeup", wake)
        self.assertFalse(self.w.check(self.bridge, now=300))
        for bad in [{}, {"condition": "exec"}, {"at": "2030-01-01"}, {"condition": "food_below"},
                    {"after_seconds": -1}, {"after_seconds": 10, "at": "2027-01-01T00:00:00Z"}]:
            with self.assertRaises(ValueError):
                self.plan(**bad)

    def test_proposal_is_not_authorized(self):
        task = self.mem.add_task("查清铜矿的位置")
        self.plan(task_id=task["id"], condition="landmark_known", target="铜矿")
        self.assertFalse(self.w.check(self.bridge, now=101))
        self.mem.save_landmark("铜矿", 0, 3, 50, 7)
        self.assertTrue(self.w.check(self.bridge, now=102))
        self.assertEqual(self.mem.get_task(task["id"])["status"], "proposal")
        self.plan(task_id=task["id"], after_seconds=90)
        self.mem.update_task_status(task["id"], "cancelled")
        self.assertFalse(self.w.rows())

    def test_conditions_share_state_and_do_not_loop(self):
        self.plan(condition="night")
        self.plan(condition="food_below", target="8")
        self.plan(condition="player_online", target="alex")
        self.plan(condition="player_returned", target="Alex")
        state = {"day_tick": 16000, "food": 7, "online_players": ["Alex", "Bot"]}
        self.bridge.get_state.return_value = state
        self.assertEqual(len(self.w.check(self.bridge, now=101)), 3)
        self.bridge.get_state.assert_called_once()
        with self.assertRaises(ValueError):
            self.plan(condition="night")
        state["online_players"] = ["Bot"]
        self.assertFalse(self.w.check(self.bridge, now=102))
        state["online_players"].append("Alex")
        self.assertEqual(self.w.check(self.bridge, now=103)[0]["data"]["trigger"], "player_returned")

    def test_quest_bag_and_nearby(self):
        self.plan(condition="bag_free_at_most", target="1")
        self.plan(condition="quest_completed", target="a-b-c")
        self.plan(condition="player_nearby", target="Alex")
        self.bridge.get_container.return_value = {"is_open": False}
        self.bridge.get_entities.return_value = {"entities": [{"kind": "player", "name": "alex", "distance": 25}]}
        self.bridge.get_bag.return_value = {"ready": True, "total_slots": 46, "items": [{"slot": s} for s in range(44)]}
        self.bridge.get_quests.return_value = {"synced": False, "completed_quest_ids": ["a-b-c"]}
        self.assertEqual(len(self.w.check(self.bridge, now=101)), 2)
        self.bridge.get_quests.return_value["synced"] = True
        self.assertEqual(self.w.check(self.bridge, now=102)[0]["data"]["trigger"], "quest_completed")

    def test_deadline_and_closed_window_are_not_output(self):
        self.plan(condition="container_output", target="7:2")
        self.plan(condition="day", after_seconds=60)
        self.bridge.get_container.return_value = {"is_open": True, "window_id": 8, "items": [{"slot": 2, "count": 3}]}
        self.bridge.get_state.return_value = {"day_tick": -1}
        self.assertEqual(self.w.check(self.bridge, now=110)[0]["data"]["trigger"], "window_lost")
        self.assertEqual(self.w.check(self.bridge, now=160)[0]["data"]["trigger"], "deadline")

    def test_watcher_context_permissions_and_pending_wakeup(self):
        srv = _FakeBridgeServer()
        self.addCleanup(srv.close)
        cfg = BrainConfig(owner_players=("Owner",), respond_to_non_owners=True,
                          bridge_token_file=srv.write_token_file(self.root / "bridge.json"),
                          memory_dir=self.root / "mem", poll_interval_sec=0.01)
        mcp = CompanionMcpServer(self.root, cfg)
        self.addCleanup(mcp.close)
        names = {t["name"] for t in mcp.handle_jsonrpc({"id": 1, "method": "tools/list"})["result"]["tools"]}
        self.assertTrue({"schedule_wakeup", "list_wakeups", "cancel_wakeup"} <= names)
        result = mcp.call_tool("schedule_wakeup", {"reason": "等地标", "condition": "landmark_known", "target": "矿"})
        self.assertTrue(result["ok"])
        self.mem.save_landmark("矿", 0, 0, 0, 0)
        cursor = self.root / "cursor.json"
        cursor.write_text('{"seq": 0}')
        srv.push_event("chat", chat("Owner", "先说的是铜矿"))
        srv.push_event("chat", chat("Alex", "有标记"))
        srv.push_event("chat", chat("MyCompanion", "@bot 别自己叫自己"))
        srv.push_event("chat", chat("Alex", "@bot 帮忙看看"))
        srv.push_event("chat", chat("Alex", "后发的句子"))
        def wait():
            return wait_next_event(cfg, self.root, cursor, max_wait_sec=1)["events"]
        events = wait()
        self.assertEqual(len(events), 1)
        self.assertFalse(events[0]["data"]["is_owner"])
        self.assertEqual([x["message"] for x in events[0]["context_only"]], ["先说的是铜矿", "有标记"])
        self.assertNotIn("先说的是铜矿", self.mem.build_context_summary())
        self.assertEqual(mcp.call_tool("record_proposal", {"title": "看铜矿"})["task"]["proposed_by"], "Alex")
        self.assertFalse(mcp.call_tool("authorize_task", {"title": "动工"})["ok"])
        self.assertFalse(mcp.call_tool("drop_item", {})["ok"])
        self.assertTrue(mcp.call_tool("get_situation", {})["ok"])
        self.assertEqual(wait()[0]["type"], "wakeup")
        self.assertFalse(mcp.call_tool("list_wakeups", {})["wakeups"])
        srv.push_event("chat", chat("Owner", "@bot 停"))
        self.assertEqual(wait()[0]["reflex"], "emergency_stop_executed")
        self.assertEqual(self.mem.live_turn(), ("Owner", True))
        self.plan(after_seconds=30)
        self.assertEqual(mcp.call_tool("wait_for_game_event", {"timeout_sec": 1})["events"][0]["type"], "wakeup")

    def test_context_boundaries(self):
        history = [{"seq": i, "type": "chat", "ts_utc": "2026-12-26T00:00:00Z",
                    "data": chat("Alex", str(i))} for i in range(1, 20)]
        ev = {"seq": 13, "ts_utc": "2026-12-26T00:02:00Z"}
        self.assertEqual([i["message"] for i in chat_context(None, ev, BrainConfig(), history)],
                         [str(i) for i in range(5, 13)])
        ev["ts_utc"] = "2026-12-26T00:02:01Z"
        self.assertEqual(chat_context(None, ev, BrainConfig(), history), [])

    def test_standalone_wakeup_quiet_and_once(self):
        self.plan(after_seconds=100)
        self.bridge.get_events.return_value = {"events": []}
        llm = MockLLMAdapter(lambda *_: LLMReply(text="已检查"))
        brain = CompanionBrain(BrainConfig(), self.bridge, self.mem, llm, log_fn=lambda _: None)
        self.assertEqual(brain.poll_once()[0]["type"], "wakeup")
        self.assertEqual(brain.poll_once(), [])
        self.assertEqual(len(llm.calls), 1)
        self.assertNotIn("authorize_task", llm.calls[0]["tools"])
        self.bridge.chat_send.assert_not_called()
