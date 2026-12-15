#!/usr/bin/env python3
"""Compare SilksongTAS frame logs. Exit 0 if every run matches the first one, 1 otherwise.

  compare_runs.py run-a.csv run-b.csv [run-c.csv ...]
  compare_runs.py --latest 5        # newest 5 logs in the default log folder
"""
import csv
import os
import sys
from pathlib import Path

DEFAULT_LOGS = Path.home() / "Library/Application Support/Steam/steamapps/common/Hollow Knight Silksong/BepInEx/SilksongTAS/logs"


def load(path):
    with open(path, newline="") as f:
        rows = [r for r in csv.reader(line for line in f if not line.startswith("#"))]
    return rows[0], rows[1:]


def main() -> int:
    args = sys.argv[1:]
    if len(args) == 2 and args[0] == "--latest":
        logs = sorted(DEFAULT_LOGS.glob("run-*.csv"), key=os.path.getmtime)[-int(args[1]):]
        args = [str(p) for p in logs]
    if len(args) < 2:
        print(__doc__.strip())
        return 2

    header, base = load(args[0])
    print(f"base: {args[0]} ({len(base)} frames)")
    ok = True
    for other_path in args[1:]:
        _, other = load(other_path)
        diff = None
        for i, (a, b) in enumerate(zip(base, other)):
            if a != b:
                cols = [header[j] for j in range(min(len(a), len(b))) if a[j] != b[j]]
                diff = (i, cols, a, b)
                break
        if diff is None and len(base) != len(other):
            print(f"DIFF  {other_path}: same prefix, length {len(other)} vs {len(base)}")
            ok = False
        elif diff is None:
            print(f"MATCH {other_path}")
        else:
            i, cols, a, b = diff
            ok = False
            print(f"DIFF  {other_path}: first divergence at frame {a[0]} in {', '.join(cols)}")
            print(f"      base:  {','.join(a)}")
            print(f"      other: {','.join(b)}")
    print("DETERMINISTIC" if ok else "NOT deterministic")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
