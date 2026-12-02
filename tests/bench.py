"""The scaling benchmark of SE-2168: what Block Limits costs as the world's
block count grows. Runs one Magnetar server of its own, no clients, under
run-bench.sh, so nothing else of SE1 runs on the host meanwhile.

The test probe (tests/probe/Bench.cs) grows the world in steps to the block
counts given, in static grids of 512 blocks built by one player of the test
faction, and measures at each step: the plugin's Update per tick (mean and
max over 1200 ticks, the max is the periodic recount), a block built, the
cross-plugin CanAdd of 10 blocks, a grid spawn check and a paste check of a
512 block grid. Times are milliseconds.

    uv run python tests/bench.py [--sizes 20000,100000,250000] [--out FILE] [--check]

--check makes it a regression test: it fails when a cost grows more than three
times from the smallest world to the largest and ends above 1 ms.

BL_TASK names the test slot (default blbench), see rig.py.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
from pathlib import Path

os.environ.setdefault("BL_TASK", "blbench")
sys.path.insert(0, str(Path(__file__).resolve().parent))

import rig  # noqa: E402
import world  # noqa: E402
from rig import Rule  # noqa: E402

# A server's usual rules: a few block types limited per player, faction and
# grid. The slopes are in every bench grid, so the counts have work to do.
RULES = [
    Rule(
        "Slopes",
        ["LargeBlockArmorSlope"],
        10_000_000,
        players=True,
        faction=True,
        grids=True,
    ),
    Rule(
        "Turrets",
        ["LargeGatlingTurret", "LargeMissileTurret", "LargeInteriorTurret"],
        20,
        players=True,
        faction=True,
    ),
    Rule("Drills", ["Drill"], 40, players=True, grids=True, search="TypeId"),
    Rule("Welders", ["ShipWelder"], 20, players=True, search="TypeId"),
    Rule("Grinders", ["ShipGrinder"], 20, players=True, search="TypeId"),
    Rule("Refineries", ["Refinery"], 10, faction=True, search="TypeId"),
    Rule("Assemblers", ["Assembler"], 10, faction=True, search="TypeId"),
    Rule("Projectors", ["Projector"], 4, players=True, grids=True, search="TypeId"),
    Rule("Beacons", ["Beacon"], 2, players=True, search="TypeId"),
]
OPTIONS = {"MaxLargeGridsPerPlayer": 100_000, "MaxBlocksLargeGrid": 50_000}

COLUMNS = [
    ("blocks", "blocks"),
    ("grids", "grids"),
    ("update_mean_ms", "update mean"),
    ("update_max_ms", "update max"),
    ("build_mean_ms", "build mean"),
    ("build_max_ms", "build max"),
    ("canadd_ms", "CanAdd"),
    ("canaddgrid_ms", "CanAddGrid"),
    ("paste_ms", "CanPaste"),
    ("spawn_ms_per_grid", "spawn/grid"),
]


def table(rows: list[dict]) -> str:
    lines = [" | ".join(title for _, title in COLUMNS)]
    lines.append(" | ".join("---" for _ in COLUMNS))
    for row in rows:
        lines.append(" | ".join(str(row[key]) for key, _ in COLUMNS))
    return "\n".join(lines)


# What --check compares between the smallest and the largest world
CHECKED = ["update_max_ms", "build_mean_ms", "canadd_ms", "canaddgrid_ms", "paste_ms"]


def growth(rows: list[dict], factor: float, floor_ms: float) -> list[str]:
    """The costs that grew more than factor times from the smallest world to
    the largest and ended above floor_ms"""
    first, last = rows[0], rows[-1]
    return [
        f"{key}: {first[key]} -> {last[key]} ms"
        for key in CHECKED
        if last[key] > floor_ms and last[key] > factor * max(first[key], 0.001)
    ]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--sizes", default="20000,100000,250000")
    parser.add_argument("--out", type=Path)
    parser.add_argument("--timeout", type=float, default=1800.0)
    parser.add_argument(
        "--check",
        action="store_true",
        help="fail when a cost grows more than 3 times with the world and ends above 1 ms",
    )
    args = parser.parse_args()

    server = rig.Server()
    out = server.root / "bench.jsonl"
    out.parent.mkdir(parents=True, exist_ok=True)
    out.unlink(missing_ok=True)

    server.stop()
    world.prepare(rig.EMPTY_WORLD, server.world, {}, [])
    server.prepare([])
    server.write_plugin_config(rig.plugin_config(RULES, **OPTIONS))

    rows: list[dict] = []
    try:
        server.start(
            env={"BL_BENCH_OUT": str(out), "BL_BENCH_SIZES": args.sizes},
            bench=True,
            need_gib=10,
        )
        deadline = time.monotonic() + args.timeout
        seen = 0
        while True:
            lines = out.read_text().splitlines() if out.exists() else []
            for line in lines[seen:]:
                print(line, flush=True)
            seen = len(lines)
            results = [json.loads(line) for line in lines]
            if any(r.get("done") for r in results):
                break
            if server.pid() is None:
                raise RuntimeError(f"The server exited, see {server.log}")
            if time.monotonic() > deadline:
                raise TimeoutError("The benchmark did not finish")
            time.sleep(5)
    finally:
        server.stop()

    errors = [r["error"] for r in results if "error" in r]
    rows = [r for r in results if "blocks" in r]
    print(table(rows))
    if args.out:
        args.out.write_text("\n".join(json.dumps(r) for r in rows) + "\n")
    for error in errors:
        print("ERROR:", error, file=sys.stderr)
    if errors or not rows:
        return 1
    if args.check:
        grown = growth(rows, 3.0, 1.0)
        for line in grown:
            print("GREW:", line)
        print("FAIL" if grown else "PASS")
        return 1 if grown else 0
    return 0


if __name__ == "__main__":
    sys.exit(main())
