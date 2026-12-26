import unittest
from unittest.mock import Mock, patch

from brain import veins
from brain.mcp_server import CompanionMcpServer
from brain.config import BrainConfig
from brain.test_brain import _FakeBridgeServer
from brain.watch_events import wait_next_event
from pathlib import Path
import tempfile
from brain.skills import SkillExecutor


def marker(x=0, dim=0, name="ore.mix.copper", depleted=False):
    return dict(name=name, dimension=dim, depleted=depleted, origin="team", x=x, z=0)


class VeinTests(unittest.TestCase):
    def setUp(self):
        self.bridge = Mock()
        self.bridge.get_state.return_value = {"position": {"x": 3, "z": 4, "dimension": 0}}
        self.executor = SkillExecutor(self.bridge, None)

    def search(self, **kwargs):
        with patch("brain.veins.labels", return_value={"ore.mix.copper": "铜"}):
            return self.executor.execute("find_ore_veins", kwargs, "Alex", False)

    def test_paginated_same_dimension_first_and_localization(self):
        self.assertIn(veins.SPEC, self.executor.tool_specs())
        self.bridge.get_veins.side_effect = [
            dict(ok=True, revision=4, total=5, offset=0, veins=[marker(dim=1), marker(120)]),
            dict(ok=True, revision=4, total=5, offset=2,
                 veins=[marker(), marker(depleted=True), marker(name="ore.mix.other")])]
        out = self.search(query="铜矿脉")
        self.assertEqual(out["matching"], 3)
        self.assertEqual(out["veins"][0]["label"], "铜")
        self.assertEqual(out["veins"][0]["horizontal_distance"], 5)
        self.assertIsNone(out["veins"][-1]["horizontal_distance"])
        self.assertNotIn("y", out["veins"][0])

    def test_depleted_and_unknown_label(self):
        self.bridge.get_veins.return_value = dict(ok=True, total=2, offset=0, revision=4, veins=[
            marker(dim=-1, depleted=True, name="ore.mix.test"), marker()])
        result = self.search(dimension=-1, include_depleted=True)
        self.assertEqual(result["matching"], 1)
        self.assertEqual(result["veins"][0]["label"], "ore.mix.test")

    def test_world_id_alone_is_not_team_sync(self):
        self.bridge.get_veins.return_value = dict(ok=True, total=0, offset=0, revision=0, veins=[],
                                                 packets_received=1, team_batches=0, world_seen=True)
        self.assertEqual(self.search()["status"], "no_markers_received")

    def test_no_mixed_snapshots(self):
        self.bridge.get_veins.side_effect = [
            dict(ok=True, revision=4, total=2, offset=0, veins=[marker()]),
            dict(ok=True, revision=5, total=2, offset=1, veins=[marker(200)])]
        self.assertFalse(self.search()["ok"])

    def test_live_invite_and_first_markers_wake_and_register_tool(self):
        srv = _FakeBridgeServer()
        self.addCleanup(srv.close)
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            cfg = BrainConfig(bridge_token_file=srv.write_token_file(root / "token.json"), memory_dir=root / "mem")
            cursor = root / "cursor.json"
            cursor.write_text('{"seq": 0}')
            srv.push_event("gtnh_team_invite", {"sender": "Alex", "accept_queued": True})
            srv.push_event("vp_markers", {"count": 2})
            events = wait_next_event(cfg, root, cursor, max_wait_sec=1)["events"]
            self.assertEqual([e["type"] for e in events], ["gtnh_team_invite", "vp_markers"])
            mcp = CompanionMcpServer(root, cfg)
            try:
                tools = mcp.handle_jsonrpc({"id": 1, "method": "tools/list"})["result"]["tools"]
                self.assertIn("find_ore_veins", [t["name"] for t in tools])
            finally:
                mcp.close()
