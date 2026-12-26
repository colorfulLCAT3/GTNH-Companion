"""Loopback HTTP+JSON client for MCC's Fml17Bridge (always bypasses system proxies)."""

from __future__ import annotations

import json
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any


class BridgeError(RuntimeError):
    """Raised when the MCC loopback bridge is unreachable or returns an HTTP error."""

    def __init__(self, message: str, status_code: int | None = None, payload: dict[str, Any] | None = None):
        super().__init__(message)
        self.status_code = status_code
        self.payload = payload or {}


@dataclass(frozen=True)
class BridgeEndpoint:
    host: str
    port: int
    token: str
    player: str = ""
    pid: int | None = None


class BridgeClient:
    """Authenticated HTTP+JSON client for MCC's 127.0.0.1 Fml17Bridge."""

    def __init__(self, endpoint: BridgeEndpoint, timeout_sec: float = 5.0):
        if endpoint.host not in ("127.0.0.1", "localhost"):
            raise ValueError(f"Refusing non-loopback bridge host: {endpoint.host}")
        self.endpoint = endpoint
        self.timeout_sec = timeout_sec
        self._base_url = f"http://{endpoint.host}:{endpoint.port}"
        # Explicitly disable proxies so local Clash/v2ray env vars never hijack 127.0.0.1 calls.
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    @classmethod
    def from_token_file(cls, path: Path, wait_timeout_sec: float = 0.0, timeout_sec: float = 5.0) -> "BridgeClient":
        deadline = time.monotonic() + max(0.0, wait_timeout_sec)
        last_err: Exception | None = None
        while True:
            try:
                raw = json.loads(path.read_text(encoding="utf-8"))
                ep = BridgeEndpoint(
                    host=str(raw["host"]),
                    port=int(raw["port"]),
                    token=str(raw["token"]),
                    player=str(raw.get("player", "")),
                    pid=int(raw["pid"]) if raw.get("pid") is not None else None,
                )
                return cls(ep, timeout_sec=timeout_sec)
            except (FileNotFoundError, KeyError, ValueError, json.JSONDecodeError) as exc:
                last_err = exc
                if time.monotonic() >= deadline:
                    raise BridgeError(f"Cannot load bridge token file {path}: {last_err}") from last_err
                time.sleep(0.25)

    def _request(
        self,
        method: str,
        path: str,
        query: dict[str, Any] | None = None,
        body: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        url = self._base_url + path
        if query:
            qs = urllib.parse.urlencode({k: v for k, v in query.items() if v is not None})
            if qs:
                url = f"{url}?{qs}"

        data: bytes | None = None
        headers = {"Authorization": f"Bearer {self.endpoint.token}"}
        if body is not None:
            data = json.dumps(body, ensure_ascii=False).encode("utf-8")
            headers["Content-Type"] = "application/json; charset=utf-8"

        req = urllib.request.Request(url, data=data, headers=headers, method=method)
        try:
            with self._opener.open(req, timeout=self.timeout_sec) as resp:
                raw = resp.read().decode("utf-8")
                return json.loads(raw)
        except urllib.error.HTTPError as exc:
            err_body = exc.read().decode("utf-8", errors="replace")
            try:
                parsed = json.loads(err_body)
            except json.JSONDecodeError:
                parsed = {"ok": False, "error": err_body}
            raise BridgeError(
                f"Bridge {method} {path} returned HTTP {exc.code}: {parsed.get('error', err_body)}",
                status_code=exc.code,
                payload=parsed,
            ) from exc
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            raise BridgeError(f"Bridge {method} {path} failed: {exc}") from exc

    # --- Read endpoints ---
    def get_state(self) -> dict[str, Any]:
        return self._request("GET", "/v1/state")

    def get_bag(self) -> dict[str, Any]:
        return self._request("GET", "/v1/bag")

    def get_container(self) -> dict[str, Any]:
        return self._request("GET", "/v1/container")

    def get_entities(self, radius: float = 32.0, kind: str = "all") -> dict[str, Any]:
        return self._request("GET", "/v1/entities", query={"radius": radius, "kind": kind})

    def find_blocks(self, query: str, radius: int = 24, limit: int = 16) -> dict[str, Any]:
        return self._request("GET", "/v1/world/find", query={"query": query, "radius": radius, "limit": limit})

    def block_at(self, x: int, y: int, z: int) -> dict[str, Any]:
        return self._request("GET", "/v1/world/at", query={"x": x, "y": y, "z": z})

    def world_box(
        self,
        x0: int,
        y0: int,
        z0: int,
        x1: int,
        y1: int,
        z1: int,
        include_air: bool = False,
    ) -> dict[str, Any]:
        return self._request(
            "GET",
            "/v1/world/box",
            query={
                "x0": int(x0),
                "y0": int(y0),
                "z0": int(z0),
                "x1": int(x1),
                "y1": int(y1),
                "z1": int(z1),
                "include_air": "true" if include_air else "false",
            },
        )

    def get_events(self, since: int = 0, limit: int = 100) -> dict[str, Any]:
        return self._request("GET", "/v1/events", query={"since": since, "limit": limit})

    def get_quests(self) -> dict[str, Any]:
        return self._request("GET", "/v1/quests")

    def get_veins(self, offset: int = 0, limit: int = 1024) -> dict[str, Any]:
        return self._request("GET", "/v1/veins", query={"offset": offset, "limit": limit})

    def get_unknown_packets(self, channel: str | None = None) -> dict[str, Any]:
        return self._request("GET", "/v1/packets/unknown", query={"channel": channel} if channel else None)

    def clear_unknown_packets(self) -> dict[str, Any]:
        return self._request("POST", "/v1/packets/clear", body={})

    # --- Action endpoints ---
    def move_go(self, x: int, y: int, z: int) -> dict[str, Any]:
        return self._request("POST", "/v1/move/go", body={"x": int(x), "y": int(y), "z": int(z)})

    def move_to(self, x: int, y: int, z: int) -> dict[str, Any]:
        return self._request("POST", "/v1/move/to", body={"x": int(x), "y": int(y), "z": int(z)})

    def move_approach(self, x: int, y: int, z: int, radius: int = 2) -> dict[str, Any]:
        return self._request(
            "POST", "/v1/move/approach", body={"x": int(x), "y": int(y), "z": int(z), "radius": int(radius)}
        )

    def move_stop(self) -> dict[str, Any]:
        return self._request("POST", "/v1/move/stop", body={})

    def block_use(self, x: int, y: int, z: int, slot: int | None = None) -> dict[str, Any]:
        body: dict[str, Any] = {"x": int(x), "y": int(y), "z": int(z)}
        if slot is not None:
            body["slot"] = int(slot)
        return self._request("POST", "/v1/block/use", body=body)

    def get_world_tile(self, x: int | None = None, y: int | None = None, z: int | None = None) -> dict[str, Any]:
        query = {}
        if x is not None and y is not None and z is not None:
            query = {"x": int(x), "y": int(y), "z": int(z)}
        return self._request("GET", "/v1/world/tile", query=query or None)

    def smeltery_select_fluid(self, x: int, y: int, z: int, fluid_id: int, shift: bool = False) -> dict[str, Any]:
        return self._request(
            "POST",
            "/v1/smeltery/select_fluid",
            body={"x": int(x), "y": int(y), "z": int(z), "fluid_id": int(fluid_id), "shift": bool(shift)},
        )

    def block_place(self, x: int, y: int, z: int, slot: int) -> dict[str, Any]:
        return self._request(
            "POST", "/v1/block/place", body={"x": int(x), "y": int(y), "z": int(z), "slot": int(slot)}
        )

    def block_break(
        self,
        x: int,
        y: int,
        z: int,
        duration_ms: int = 1500,
        slot: int | None = None,
        force: bool = False,
    ) -> dict[str, Any]:
        payload: dict[str, Any] = {
            "x": int(x),
            "y": int(y),
            "z": int(z),
            "duration_ms": int(duration_ms),
            "force": bool(force),
        }
        if slot is not None:
            payload["slot"] = int(slot)
        return self._request("POST", "/v1/block/break", body=payload)

    def block_stop(self) -> dict[str, Any]:
        return self._request("POST", "/v1/block/stop", body={})

    def chest_open(
        self, x: int | None = None, y: int | None = None, z: int | None = None, radius: int = 4
    ) -> dict[str, Any]:
        if x is not None and y is not None and z is not None:
            return self._request("POST", "/v1/chest/open", body={"x": int(x), "y": int(y), "z": int(z)})
        return self._request("POST", "/v1/chest/open", body={"radius": int(radius)})

    def chest_put(self, player_slot: int) -> dict[str, Any]:
        return self._request("POST", "/v1/chest/put", body={"player_slot": int(player_slot)})

    def chest_take(self, container_slot: int) -> dict[str, Any]:
        return self._request("POST", "/v1/chest/take", body={"container_slot": int(container_slot)})

    def chest_close(self) -> dict[str, Any]:
        return self._request("POST", "/v1/chest/close", body={})

    def container_click(self, slot: int, button: int = 0, mode: int = 0) -> dict[str, Any]:
        return self._request(
            "POST",
            "/v1/container/click",
            body={"slot": int(slot), "button": int(button), "mode": int(mode)},
        )

    def leave_bed(self) -> dict[str, Any]:
        return self._request("POST", "/v1/player/leave-bed", body={})

    def use_item(self, slot: int, hold_ms: int = 1700) -> dict[str, Any]:
        return self._request("POST", "/v1/player/use-item", body={"slot": int(slot), "hold_ms": int(hold_ms)})

    def respawn(self) -> dict[str, Any]:
        return self._request("POST", "/v1/player/respawn", body={})

    def attack_entity(self, entity_id: int) -> dict[str, Any]:
        return self._request("POST", "/v1/player/attack", body={"entity_id": int(entity_id)})

    def bag_drop(self, slot: int, drop_all: bool = True) -> dict[str, Any]:
        return self._request("POST", "/v1/bag/drop", body={"slot": int(slot), "all": bool(drop_all)})

    def chat_send(self, text: str) -> dict[str, Any]:
        return self._request("POST", "/v1/chat/send", body={"text": text})

    def accept_quest_invite(self, party_id: int | None = None) -> dict[str, Any]:
        body: dict[str, Any] = {} if party_id is None else {"party_id": int(party_id)}
        return self._request("POST", "/v1/quests/accept-invite", body=body)

    def request_quest_sync(self) -> dict[str, Any]:
        return self._request("POST", "/v1/quests/sync", body={})
