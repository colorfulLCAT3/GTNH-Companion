"""Build a private VP translation index from the instance's installed language pack."""
import argparse
import json
from pathlib import Path


def build(game_dir, output):
    lang = game_dir / "config/txloader/load/VisualProspecting[gregtech]/lang/zh_CN.lang"
    names = {}
    for line in lang.read_text(encoding="utf-8-sig").splitlines():
        key, sep, value = line.partition("=")
        if sep and key.startswith("ore.mix.") and value.strip():
            names[key.strip()] = value.strip()
    if not names:
        raise ValueError("No VP ore.mix.* translations found")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(names, ensure_ascii=False, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(f"VP labels: {len(names)}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--game-dir", type=Path, required=True)
    parser.add_argument("--output", type=Path, default=Path(__file__).resolve().parents[1] / "data/local/vp.zh_CN.json")
    args = parser.parse_args()
    build(args.game_dir, args.output)
