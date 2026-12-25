#!/usr/bin/env python3
"""Compare SilksongTAS frame logs. Exit 0 if every run matches the first one, 1 otherwise.

  compare_runs.py [--raw] run-a.csv run-b.csv [run-c.csv ...]
  compare_runs.py [--raw] [--logs-dir DIR] --latest 5

By default, leading wait-playing rows (waiting=1) are trimmed so variable async scene load
duration does not mask gameplay determinism. Pass --raw to compare from frame 1 verbatim.
"""
import csv
import os
import sys
from pathlib import Path


def default_logs_dir() -> Path:
    if env := os.environ.get("SILKSONG_TAS_LOGS"):
        return Path(env)
    if sys.platform == "win32":
        return Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hollow Knight Silksong\BepInEx\SilksongTAS\logs")
    if sys.platform == "darwin":
        return Path.home() / "Library/Application Support/Steam/steamapps/common/Hollow Knight Silksong/BepInEx/SilksongTAS/logs"
    return Path.home() / ".local/share/Steam/steamapps/common/Hollow Knight Silksong/BepInEx/SilksongTAS/logs"


def load(path, trim_waiting=True):
    with open(path, newline="") as f:
        rows = [r for r in csv.reader(line for line in f if not line.startswith("#"))]
    header, body = rows[0], rows[1:]
    skipped = 0
    if trim_waiting and "waiting" in header:
        w_idx = header.index("waiting")
        while skipped < len(body) and body[skipped][w_idx] == "1":
            skipped += 1
        body = body[skipped:]
    return header, body, skipped


def main() -> int:
    args = sys.argv[1:]
    raw = False
    logs_dir = default_logs_dir()
    cleaned = []
    i = 0
    while i < len(args):
        if args[i] == "--raw":
            raw = True
            i += 1
        elif args[i] == "--logs-dir" and i + 1 < len(args):
            logs_dir = Path(args[i + 1])
            i += 2
        else:
            cleaned.append(args[i])
            i += 1
    args = cleaned
    if len(args) == 2 and args[0] == "--latest":
        logs = sorted(logs_dir.glob("run-*.csv"), key=os.path.getmtime)[-int(args[1]):]
        args = [str(p) for p in logs]
    if len(args) < 2:
        print(__doc__.strip())
        return 2

    header, base, base_skip = load(args[0], trim_waiting=not raw)
    start_col = 0 if raw else 1  # ignore absolute frame number when trimmed after wait-playing
    skip_note = f", waited {base_skip}" if base_skip else ""
    print(f"base: {args[0]} ({len(base)} frames{skip_note})")
    ok = True
    for other_path in args[1:]:
        _, other, other_skip = load(other_path, trim_waiting=not raw)
        note = f" (waited {other_skip})" if other_skip else ""
        diff = None
        for i, (a, b) in enumerate(zip(base, other)):
            if a[start_col:] != b[start_col:]:
                cols = [header[j] for j in range(start_col, min(len(a), len(b))) if a[j] != b[j]]
                diff = (i, cols, a, b)
                break
        if diff is None and len(base) != len(other):
            print(f"DIFF  {other_path}{note}: same prefix, length {len(other)} vs {len(base)}")
            ok = False
        elif diff is None:
            print(f"MATCH {other_path}{note}")
        else:
            i, cols, a, b = diff
            ok = False
            loc = f"frame {a[0]}" if raw else f"post-wait +{i} (frames {a[0]} vs {b[0]})"
            print(f"DIFF  {other_path}{note}: first divergence at {loc} in {', '.join(cols)}")
            print(f"      base:  {','.join(a)}")
            print(f"      other: {','.join(b)}")
    print("DETERMINISTIC" if ok else "NOT deterministic")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
