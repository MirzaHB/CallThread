#!/usr/bin/env python3
"""Turns failed tests in a `dotnet test` log into GitHub annotations, so they can be read without opening the log."""

import re
import sys
from pathlib import Path

text = re.sub(r"\x1b\[[0-9;]*m", "", open(sys.argv[1], encoding="utf-8", errors="replace").read())
blocks = re.findall(r"^failed .*?(?=^(?:failed|passed|skipped) |^Test run summary|\Z)", text, re.M | re.S)
if "Test run summary" not in text:
    # The run hung or crashed: name the tests that never reported back.
    done = set(re.findall(r"^(?:passed|failed|skipped) (\S+)", text, re.M))
    source = Path(__file__).resolve().parents[1] / "tests/CallThread.Tests"
    started = set()
    for file in source.glob("*Tests.cs"):
        for name in re.findall(r"\[(?:Fact|Theory)[^\n]*\n(?:\s*\[[^\n]*\n)*\s*public (?:async Task|void) (\w+)", file.read_text(encoding="utf-8")):
            started.add(f"CallThread.Tests.{file.stem}.{name}")
    unfinished = sorted(t for t in started if not any(d.split("(")[0] == t for d in done))
    blocks.insert(0, "Never finished: " + ", ".join(t.removeprefix("CallThread.Tests.") for t in unfinished))
for block in blocks[:10]:
    message = block.strip()[:3000].replace("%", "%25").replace("\r", "").replace("\n", "%0A")
    print(f"::error title=Test failure::{message}")
