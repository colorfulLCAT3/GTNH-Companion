#!/usr/bin/env python3
"""Locate GTNH 2.9.3 mod jars/classes handling an unknown plugin channel and write a javap research report."""

from __future__ import annotations

import argparse
import json
import os
import shutil
import re
import subprocess
import sys
import zipfile
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

DEFAULT_GAME_DIR = Path(os.environ.get("GTNH_GAME_DIR") or "local-instance")
DEFAULT_JAVAP = Path(shutil.which("javap") or "javap")
_SAFE_NAME_RE = re.compile(r"[^A-Za-z0-9._-]+")
_NET_KEYWORDS = ("network", "packet", "channel", "handler", "sync", "message", "gui", "net")


def sanitize_filename(name: str) -> str:
    cleaned = _SAFE_NAME_RE.sub("_", name.strip()).strip("._")
    return cleaned[:80] or "unknown"


def _class_priority(class_path: str) -> tuple[int, str]:
    lower = class_path.lower()
    score = 0 if any(k in lower for k in _NET_KEYWORDS) else 1
    if "$" in class_path:
        score += 1
    return (score, class_path)


def find_channel_classes(
    mods_dir: Path,
    channel: str,
    max_jars: int = 4,
    max_classes_per_jar: int = 8,
) -> list[dict[str, Any]]:
    """Scan mod jars for classes referencing the channel string in bytecode/constant pool."""
    needle = channel.encode("utf-8")
    if not needle or not mods_dir.is_dir():
        return []

    matches: list[dict[str, Any]] = []
    ch_lower = channel.lower()
    jars = sorted(mods_dir.glob("*.jar"), key=lambda p: (0 if ch_lower in p.name.lower() else 1, p.name.lower()))
    for jar_path in jars:
        try:
            with zipfile.ZipFile(jar_path, "r") as zf:
                hit_classes: list[str] = []
                for entry in zf.namelist():
                    if not entry.endswith(".class") or entry.startswith("META-INF/"):
                        continue
                    try:
                        data = zf.read(entry)
                    except (KeyError, zipfile.BadZipFile, OSError):
                        continue
                    if needle in data:
                        hit_classes.append(entry[:-6].replace("/", "."))
                if hit_classes:
                    hit_classes.sort(key=_class_priority)
                    matches.append(
                        {
                            "jar": jar_path.name,
                            "jar_path": str(jar_path),
                            "classes": hit_classes[:max_classes_per_jar],
                            "total_hit_classes": len(hit_classes),
                        }
                    )
                    if len(matches) >= max_jars:
                        break
        except (zipfile.BadZipFile, OSError):
            continue
    return matches


def disassemble_classes(
    jar_path: Path,
    class_names: list[str],
    javap_path: Path,
    tmp_dir: Path,
    max_chars: int = 40000,
) -> str:
    if not class_names or not javap_path.is_file() or not jar_path.is_file():
        return ""
    tmp_dir.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ)
    env["TEMP"] = env["TMP"] = env["TMPDIR"] = str(tmp_dir)
    cmd = [
        str(javap_path),
        f"-J-Djava.io.tmpdir={tmp_dir}",
        "-J-XX:-UsePerfData",
        "-p",
        "-c",
        "-classpath",
        str(jar_path),
        *class_names,
    ]
    proc = subprocess.run(
        cmd,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=20,
        env=env,
    )
    out = (proc.stdout or "").strip()
    if len(out) > max_chars:
        out = out[:max_chars] + "\n... [truncated]"
    return out


def research_unknown_channel(
    channel: str,
    samples: list[dict[str, Any]],
    output_dir: Path,
    mods_dir: Path = DEFAULT_GAME_DIR / "mods",
    javap_path: Path | None = DEFAULT_JAVAP,
) -> dict[str, Any]:
    """Dump captured samples, locate matching mod jar/classes, disassemble with javap, and write a report."""
    output_dir.mkdir(parents=True, exist_ok=True)
    safe = sanitize_filename(channel)
    samples_path = output_dir / f"{safe}.samples.json"
    report_path = output_dir / f"{safe}-report.md"

    samples_path.write_text(
        json.dumps({"channel": channel, "captured_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "samples": samples}, ensure_ascii=False, indent=2),
        encoding="utf-8",
    )

    search_token = channel[6:] if channel.startswith("error:") else channel
    matched = find_channel_classes(mods_dir, search_token)

    lines = [
        f"# 未知数据包研究报告：`{channel}`",
        f"_生成时间 (UTC): {datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')}_",
        "",
        "## 1. 捕获到的真实样本",
        f"- 样本数量: `{len(samples)}`（完整 Base64 样本见 `{samples_path.name}`）",
    ]
    for idx, s in enumerate(samples[:5]):
        lines.append(
            f"- 样本 #{idx + 1}: `total_bytes={s.get('total_bytes')}`, `discriminator={s.get('discriminator')}`, "
            f"`truncated={s.get('truncated')}`, `hex_preview={s.get('hex_preview')}`"
        )
    lines.append("")

    lines.append("## 2. 匹配到的 GTNH 2.9.3 模组 Jar 与类")
    if not matched:
        lines.append(f"- 在 `{mods_dir}` 中未直接匹配到包含 `{search_token}` 的类（可能为原版/Forge 包或动态拼接信道名）。")
    else:
        for item in matched:
            lines.append(f"- **{item['jar']}**（共命中 {item['total_hit_classes']} 个类）")
            for cls in item["classes"]:
                lines.append(f"  - `{cls}`")
    lines.append("")

    if matched and javap_path is not None and javap_path.is_file():
        lines.append("## 3. `javap` 字节码摘要（首个命中模组前 3 个网络类）")
        top = matched[0]
        disasm = disassemble_classes(Path(top["jar_path"]), top["classes"][:3], javap_path, output_dir / "tmp")
        if disasm:
            lines.append("```text")
            lines.append(disasm)
            lines.append("```")
        else:
            lines.append("- （未产出字节码输出）")

    report_path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return {
        "ok": True,
        "channel": channel,
        "sample_count": len(samples),
        "samples_path": str(samples_path),
        "report_path": str(report_path),
        "matched_jars": [{"jar": m["jar"], "classes": m["classes"]} for m in matched],
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Inspect an unknown Forge 1.7.10 plugin channel against GTNH mod jars.")
    parser.add_argument("--channel", required=True, help="Unknown channel name (e.g. visualprospecting or modularui2).")
    parser.add_argument("--mods-dir", type=Path, default=DEFAULT_GAME_DIR / "mods")
    parser.add_argument("--output-dir", type=Path, default=Path(".research/unknown-packets"))
    parser.add_argument("--javap", type=Path, default=DEFAULT_JAVAP)
    parser.add_argument("--samples-json", type=Path, default=None, help="Optional JSON file containing samples list.")
    args = parser.parse_args(argv)

    samples: list[dict[str, Any]] = []
    if args.samples_json is not None and args.samples_json.is_file():
        raw = json.loads(args.samples_json.read_text(encoding="utf-8"))
        samples = raw.get("samples", []) if isinstance(raw, dict) else (raw if isinstance(raw, list) else [])

    res = research_unknown_channel(
        channel=args.channel,
        samples=samples,
        output_dir=args.output_dir,
        mods_dir=args.mods_dir,
        javap_path=args.javap if args.javap.is_file() else None,
    )
    print(json.dumps(res, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
