#!/usr/bin/env python3
"""CLI entrypoint for the GTNH Companion resident brain."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

from brain.agent import CompanionBrain
from brain.bridge_client import BridgeClient
from brain.config import BrainConfig
from brain.llm import create_llm_client
from brain.memory import MemoryStore
from brain.ore_catalog import OreVeinCatalog
from brain.quests import QuestCatalog


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Run the GTNH Companion resident brain.")
    parser.add_argument("--env", type=Path, default=Path("data/local/brain.env"), help="Path to local brain.env file.")
    parser.add_argument("--token-file", type=Path, default=None, help="Override MCC fml17-bridge.json token file.")
    parser.add_argument("--memory-dir", type=Path, default=None, help="Override memory directory.")
    parser.add_argument("--wait-bridge", type=float, default=30.0, help="Seconds to wait for MCC bridge startup.")
    parser.add_argument("--once-chat", type=str, default=None, help="Run a single owner chat turn and exit.")
    parser.add_argument("--no-game-chat", action="store_true", help="With --once-chat, print reply instead of sending in game.")
    args = parser.parse_args(argv)

    overrides: dict[str, str] = {}
    if args.token_file is not None:
        overrides["BRIDGE_TOKEN_FILE"] = str(args.token_file)
    if args.memory_dir is not None:
        overrides["MEMORY_DIR"] = str(args.memory_dir)

    config = BrainConfig.load(env_file=args.env, overrides=overrides)
    memory = MemoryStore(config.memory_dir)
    quest_catalog = QuestCatalog.load_optional(config.quest_catalog_path)
    if quest_catalog is not None:
        print(f"[brain] loaded Chinese quest catalog: {len(quest_catalog.chapters)} chapters, {len(quest_catalog.quests)} quests")
    ore_catalog, ore_status = OreVeinCatalog.load_optional(config.ore_vein_catalog_path)
    if ore_catalog is not None:
        print(f"[brain] loaded GT ore vein catalog: {len(ore_catalog.veins)} veins, {len(ore_catalog.materials)} materials")
    else:
        print(f"[brain] ore vein catalog unavailable ({ore_status}); mining/component lookup will degrade")
    try:
        bridge = BridgeClient.from_token_file(config.bridge_token_file, wait_timeout_sec=args.wait_bridge)
        llm = create_llm_client(config)
        brain = CompanionBrain(
            config=config,
            bridge=bridge,
            memory=memory,
            llm=llm,
            quest_catalog=quest_catalog,
            ore_catalog=ore_catalog,
        )

        if args.once_chat:
            owner = config.owner_players[0] if config.owner_players else "owner"
            reply = brain.handle_user_turn(
                f"玩家 {owner}（主人）在公屏说：{args.once_chat}",
                actor=owner,
                is_owner=True,
                send_to_chat=not args.no_game_chat,
            )
            print(f"[reply] {reply}")
            return 0

        brain.run_forever()
        return 0
    except KeyboardInterrupt:
        print("\n[brain] stopped by user.")
        return 0
    finally:
        memory.close()


if __name__ == "__main__":
    raise SystemExit(main())
