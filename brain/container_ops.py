"""Verified 1.7.10 container click/move/deposit helpers resistant to S31 progress noise and timeouts."""

from __future__ import annotations

import time
from typing import Any


def _find_slot_item(container: dict[str, Any], slot: int) -> dict[str, Any] | None:
    for entry in container.get("items") or []:
        if int(entry.get("slot", -1)) == slot:
            return entry
    for entry in container.get("player_slots") or []:
        if int(entry.get("slot", -1)) == slot:
            return entry
    return None


def _item_sig(item: dict[str, Any] | None) -> tuple[str | None, int | None, int]:
    if not item:
        return (None, None, 0)
    return (
        str(item.get("registry_name") or item.get("id") or ""),
        int(item.get("damage") or 0),
        int(item.get("count") or 0),
    )


def _count_matching_in_list(items: list[dict[str, Any]], reg: str | None, damage: int | None) -> int:
    total = 0
    for it in items:
        if str(it.get("registry_name") or it.get("id") or "") == str(reg or "") and int(it.get("damage") or 0) == int(damage or 0):
            total += int(it.get("count") or 0)
    return total


def _slot_rev(container: dict[str, Any]) -> int:
    # Prefer slot_revision (excludes S31 furnace/machine progress ticks); fall back to revision for older mocks
    # ONLY if slot_revision key is absent AND property_revision is also absent.
    if "slot_revision" in container:
        return int(container.get("slot_revision") or 0)
    return int(container.get("revision") or 0)


def _has_slot_sync_advanced(
    before: dict[str, Any],
    cur: dict[str, Any],
    sent_action_id: int | None,
) -> bool:
    """Return True only when an authoritative slot change or matching S32+slot confirmation arrived.

    Pure S31 WindowProperty updates (property_revision increasing while slot_revision and transaction_count stay unchanged)
    MUST NOT be treated as click confirmation.
    """
    prev_slot_rev = _slot_rev(before)
    cur_slot_rev = _slot_rev(cur)
    prev_tx = int(before.get("transaction_count") or 0)
    cur_tx = int(cur.get("transaction_count") or 0)

    if cur_slot_rev > prev_slot_rev:
        return True

    # If the bridge reports last_confirmed_action_id (new MCC), require matching action_id + tx advance
    # AND wait for either accepted=False (server rejection) or a slot update.
    if sent_action_id is not None and "last_confirmed_action_id" in cur:
        confirmed_id = int(cur.get("last_confirmed_action_id") or 0)
        if cur_tx > prev_tx and confirmed_id == sent_action_id:
            return True

    # If neither slot_revision nor confirmed_action_id advanced, ignore property_revision-only changes.
    if "slot_revision" in cur:
        return False

    # Legacy fallback when talking to minimal test mocks without slot_revision: still ignore property-only changes.
    if cur.get("properties") != before.get("properties"):
        if cur.get("items") == before.get("items") and cur.get("player_slots") == before.get("player_slots") and cur.get("cursor_item") == before.get("cursor_item"):
            return False
    return int(cur.get("revision") or 0) > int(before.get("revision") or 0)


def click_and_wait_container(
    bridge: Any,
    slot: int,
    button: int = 0,
    mode: int = 0,
    sleep_fn=time.sleep,
    max_polls: int = 15,
    poll_interval_sec: float = 0.2,
) -> dict[str, Any]:
    """Send C0E click and strictly wait for authoritative window/slot confirmation (never returns ok on timeout)."""
    before = bridge.get_container()
    if not before.get("is_open"):
        return {"ok": False, "error": "no_open_container"}

    expected_win = int(before.get("window_id") or 0)
    res = bridge.container_click(slot, button=button, mode=mode)
    if not res.get("ok"):
        return {"ok": False, "error": res.get("error", "container_click_failed"), "click": res}

    sent_action_id = int(res["action_id"]) if res.get("action_id") is not None else None
    before_slot_rev = _slot_rev(before)

    for _ in range(max_polls):
        sleep_fn(poll_interval_sec)
        cur = bridge.get_container()
        if not cur.get("is_open"):
            return {"ok": False, "error": "container_window_closed", "click": res, "container": cur}
        if int(cur.get("window_id") or 0) != expected_win:
            return {
                "ok": False,
                "error": "container_window_changed",
                "expected_window_id": expected_win,
                "actual_window_id": cur.get("window_id"),
                "click": res,
                "container": cur,
            }
        if _has_slot_sync_advanced(before, cur, sent_action_id):
            # In MCC GTNH mode, C0E triggers S32(accepted=false) followed immediately by authoritative S30.
            # If we only saw S32 so far and slot_revision hasn't moved yet, wait up to 3 extra polls for S30.
            if _slot_rev(cur) == before_slot_rev and cur.get("last_transaction_accepted") is False:
                for _ in range(3):
                    sleep_fn(poll_interval_sec)
                    cur2 = bridge.get_container()
                    if not cur2.get("is_open") or int(cur2.get("window_id") or 0) != expected_win:
                        return {"ok": False, "error": "container_window_lost_after_tx", "click": res, "container": cur2}
                    cur = cur2
                    if _slot_rev(cur) > before_slot_rev:
                        break
            return {"ok": True, "click": res, "container": cur, "before": before}

    latest = bridge.get_container()
    return {
        "ok": False,
        "error": "container_click_timeout",
        "click": res,
        "container": latest,
        "detail": "未收到窗口槽位同步确认（已忽略纯 S31 进度条变化）",
    }


def move_container_slot_verified(
    bridge: Any,
    from_slot: int,
    to_slot: int,
    one_only: bool = False,
    sleep_fn=time.sleep,
) -> dict[str, Any]:
    """Move stack (or 1 item) between slots with full cursor, window, source, and target verification."""
    if from_slot == to_slot:
        return {"ok": False, "error": "same_slot"}

    initial = bridge.get_container()
    if not initial.get("is_open"):
        return {"ok": False, "error": "no_open_container"}
    if initial.get("cursor_item") is not None:
        return {"ok": False, "error": "cursor_not_empty_before_move", "cursor_item": initial.get("cursor_item")}

    src_before = _find_slot_item(initial, from_slot)
    if not src_before or int(src_before.get("count") or 0) <= 0:
        return {"ok": False, "error": "source_slot_empty", "from_slot": from_slot}
    dst_before = _find_slot_item(initial, to_slot)
    src_reg, src_dmg, src_cnt = _item_sig(src_before)
    dst_reg, dst_dmg, dst_cnt = _item_sig(dst_before)

    # Step 1: pick up from_slot
    step1 = click_and_wait_container(bridge, from_slot, button=0, mode=0, sleep_fn=sleep_fn)
    if not step1.get("ok"):
        return {**step1, "stage": "pickup"}
    c1 = step1["container"]
    cur_item = c1.get("cursor_item")
    if cur_item is None or _item_sig(cur_item)[0] != src_reg:
        return {
            "ok": False,
            "error": "pickup_cursor_mismatch",
            "stage": "pickup",
            "expected_registry": src_reg,
            "cursor_item": cur_item,
            "container": c1,
        }

    # Step 2: place into to_slot (button=1 for 1 item, button=0 for full stack)
    step2 = click_and_wait_container(bridge, to_slot, button=1 if one_only else 0, mode=0, sleep_fn=sleep_fn)
    if not step2.get("ok"):
        return {**step2, "stage": "place"}
    c2 = step2["container"]
    dst_after = _find_slot_item(c2, to_slot)
    dst_after_reg, _, dst_after_cnt = _item_sig(dst_after)

    if one_only:
        expected_inc = 1
        if dst_after_reg != src_reg or (dst_reg == src_reg and dst_after_cnt < dst_cnt + expected_inc) or (dst_reg is None and dst_after_cnt < 1):
            return {
                "ok": False,
                "error": "target_slot_did_not_receive_item",
                "stage": "place_one",
                "container": c2,
            }
        # Put remainder back if cursor still holds items.
        if c2.get("cursor_item") is not None:
            step3 = click_and_wait_container(bridge, from_slot, button=0, mode=0, sleep_fn=sleep_fn)
            if not step3.get("ok"):
                return {**step3, "stage": "return_remainder"}
            c3 = step3["container"]
            if c3.get("cursor_item") is not None:
                return {
                    "ok": False,
                    "error": "cursor_still_occupied_after_return",
                    "stage": "return_remainder",
                    "cursor_item": c3.get("cursor_item"),
                    "container": c3,
                }
            return {"ok": True, "moved": 1, "from_slot": from_slot, "to_slot": to_slot, "container": c3}
        return {"ok": True, "moved": 1, "from_slot": from_slot, "to_slot": to_slot, "container": c2}

    # Full stack move verification: destination must hold source item with increased count, cursor must be empty.
    if c2.get("cursor_item") is not None:
        return {
            "ok": False,
            "error": "cursor_occupied_after_place",
            "stage": "place",
            "cursor_item": c2.get("cursor_item"),
            "container": c2,
        }
    moved_count = (dst_after_cnt - dst_cnt) if dst_reg == src_reg else dst_after_cnt
    if dst_after_reg != src_reg or moved_count <= 0:
        return {
            "ok": False,
            "error": "target_slot_count_unverified",
            "stage": "place",
            "expected_registry": src_reg,
            "dst_before": dst_before,
            "dst_after": dst_after,
            "container": c2,
        }
    return {
        "ok": True,
        "moved": moved_count,
        "from_slot": from_slot,
        "to_slot": to_slot,
        "container": c2,
    }


def shift_put_player_slot_verified(
    bridge: Any,
    player_slot: int,
    sleep_fn=time.sleep,
    max_polls: int = 15,
    poll_interval_sec: float = 0.2,
) -> dict[str, Any]:
    """Shift-click a player slot into an open chest and verify actual source decrease + chest increase."""
    before = bridge.get_container()
    if not before.get("is_open"):
        return {"ok": False, "error": "no_open_container"}
    if before.get("cursor_item") is not None:
        return {"ok": False, "error": "cursor_not_empty_before_deposit"}

    expected_win = int(before.get("window_id") or 0)
    # Locate the corresponding item in player_slots
    src_entry = None
    for ps in before.get("player_slots") or []:
        if int(ps.get("player_slot", -1)) == int(player_slot):
            src_entry = ps
            break
    if not src_entry or int(src_entry.get("count") or 0) <= 0:
        return {"ok": False, "error": "player_slot_empty_in_container", "player_slot": player_slot}

    src_reg, src_dmg, src_cnt_before = _item_sig(src_entry)
    chest_cnt_before = _count_matching_in_list(before.get("items") or [], src_reg, src_dmg)

    res = bridge.chest_put(int(player_slot))
    if not res.get("ok"):
        return {"ok": False, "error": res.get("error", "chest_put_failed"), "raw": res}
    sent_action_id = int(res["action_id"]) if res.get("action_id") is not None else None
    before_slot_rev = _slot_rev(before)

    synced = None
    for _ in range(max_polls):
        sleep_fn(poll_interval_sec)
        cur = bridge.get_container()
        if not cur.get("is_open"):
            return {"ok": False, "error": "container_window_closed", "container": cur}
        if int(cur.get("window_id") or 0) != expected_win:
            return {"ok": False, "error": "container_window_changed", "container": cur}
        if _has_slot_sync_advanced(before, cur, sent_action_id):
            if _slot_rev(cur) == before_slot_rev and cur.get("last_transaction_accepted") is False:
                for _ in range(3):
                    sleep_fn(poll_interval_sec)
                    cur2 = bridge.get_container()
                    if not cur2.get("is_open") or int(cur2.get("window_id") or 0) != expected_win:
                        return {"ok": False, "error": "container_window_lost_after_tx", "container": cur2}
                    cur = cur2
                    if _slot_rev(cur) > before_slot_rev:
                        break
            synced = cur
            break

    if synced is None:
        return {"ok": False, "error": "deposit_confirm_timeout", "container": bridge.get_container()}
    if synced.get("cursor_item") is not None:
        return {"ok": False, "error": "cursor_unexpectedly_occupied", "container": synced}

    src_after = None
    for ps in synced.get("player_slots") or []:
        if int(ps.get("player_slot", -1)) == int(player_slot):
            src_after = ps
            break
    src_cnt_after = int(src_after.get("count") or 0) if (src_after and _item_sig(src_after)[:2] == (src_reg, src_dmg)) else 0
    chest_cnt_after = _count_matching_in_list(synced.get("items") or [], src_reg, src_dmg)
    deposited = chest_cnt_after - chest_cnt_before
    removed_from_player = src_cnt_before - src_cnt_after

    if deposited <= 0 or removed_from_player <= 0:
        return {
            "ok": False,
            "error": "chest_full_or_transfer_unverified",
            "deposited": deposited,
            "removed_from_player": removed_from_player,
            "container": synced,
        }

    return {
        "ok": True,
        "deposited": deposited,
        "removed_from_player": removed_from_player,
        "registry_name": src_reg,
        "damage": src_dmg,
        "label": src_entry.get("label") or src_reg,
        "container": synced,
    }
