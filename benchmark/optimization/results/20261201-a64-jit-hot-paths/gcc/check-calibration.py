#!/usr/bin/env python3
import csv
from pathlib import Path
import sys

root = Path(sys.argv[1])
symbols = {
    name: f"0x{int(addr, 16):x}"
    for addr, _, name in (line.split() for line in (root / "guest.symbols").read_text().splitlines())
}

for arm in ("off", "exact", "region"):
    with (root / f"{arm}.csv").open(newline="") as source:
        counts = {(row["pc"], row["mode"]): row for row in csv.DictReader(source)}

    def count(symbol, event, mode=None):
        return sum(
            int(row[event])
            for (pc, path), row in counts.items()
            if pc == symbols[symbol] and (mode is None or mode == path)
        )

    expect = [
        ("cal_load", "retired", 4096),
        ("cal_store", "retired", 4096),
        ("cal_replay", "retired", 4096),
        ("cal_cond", "branch_taken", 2048),
        ("cal_cond", "branch_not_taken", 2048),
        ("cal_fallthrough", "retired", 2048),
        ("cal_back", "branch_taken", 4095),
        ("cal_back", "branch_not_taken", 1),
        ("cal_replay", "memory_fast", 0),
        ("cal_replay", "memory_replay", 4096),
        ("cal_replay", "slow_retired", 4096),
        ("cal_replay", "fault", 0),
    ]
    for symbol, event, expected in expect:
        actual = count(symbol, event, "interp" if event == "memory_replay" and symbol == "cal_replay" else None)
        if actual != expected:
            raise AssertionError((arm, symbol, event, expected, actual))
    generated_loads = count("cal_load", "memory_fast", "jit")
    generated_replays = count("cal_replay", "memory_replay", "jit")
    attributed_slow = count("cal_replay", "jit_origin_slow_memory", "interp")
    assert generated_replays == attributed_slow, (arm, generated_replays, attributed_slow)
    assert bool(generated_loads and generated_replays) == (arm != "off"), arm
    print(arm, f"checked retirements and branches, generated fast loads={generated_loads}, "
               f"generated memory replays={generated_replays}, attributed slow accesses={attributed_slow}", flush=True)
