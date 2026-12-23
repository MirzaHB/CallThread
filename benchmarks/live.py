#!/usr/bin/env python3
"""Live A/B benchmark: real Claude Code sessions with and without CallThread.

Each session is one `claude -p` process that is asked a list of questions in turn, so the MCP server loads the
solution once, as in normal use. Every arm and repeat gets the same checkout. This spends real usage: it prints
the number of sessions first and does nothing without --yes.

  python3 benchmarks/live.py --corpus eshop --set feature --reps 3 --yes
  python3 benchmarks/live.py --corpus nopcommerce --yes
  python3 benchmarks/live.py --arm spannercg=path/to/mcp.json --yes   # another MCP server as an extra arm
  python3 benchmarks/live.py --plugin-arm csharp-lsp=path/to/plugin --yes   # a Claude Code plugin as an extra arm
  python3 benchmarks/live.py --report-only
"""

from __future__ import annotations

import argparse
import json
import re
import statistics
import subprocess
import tempfile
import time
from collections import Counter
from pathlib import Path
from typing import Any, Iterable

from benchlib.corpora import prepare_corpus

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
WORK = HERE / ".work"
RESULTS = WORK / "live"


def grade(answer: str, facts: dict[str, str]) -> list[str]:
    """Labels of the expected facts the answer doesn't mention."""
    return [label for label, pattern in facts.items() if not re.search(pattern, answer)]


def read_turn(lines: Iterable[str]) -> dict[str, Any]:
    """Consumes stream-json output up to the end of one answer."""
    tools: Counter[str] = Counter()
    calls: list[str] = []
    requests: set[str] = set()
    servers: list[dict[str, Any]] = []
    plugins: list[str] = []
    for line in lines:
        try:
            event = json.loads(line)
        except ValueError:
            continue
        if event.get("type") == "system" and event.get("subtype") == "init":
            servers = event.get("mcp_servers", [])
            plugins = [p.get("name", "") for p in event.get("plugins", [])]
        elif event.get("type") == "assistant":
            message = event["message"]
            requests.add(message.get("id", ""))
            for block in message.get("content", []):
                if block.get("type") == "tool_use":
                    tools[block["name"].split("__")[-1]] += 1
                    calls.append(f'{block["name"].split("__")[-1]} {json.dumps(block.get("input", {}))}')
        elif event.get("type") == "result":
            usage = event.get("usage", {})
            return {
                "answer": event.get("result", ""), "error": bool(event.get("is_error")),
                "session_cost": event.get("total_cost_usd") or 0.0,
                "input": usage.get("input_tokens", 0) + usage.get("cache_creation_input_tokens", 0),
                "cached": usage.get("cache_read_input_tokens", 0), "output": usage.get("output_tokens", 0),
                "requests": len(requests), "tools": dict(tools), "calls": calls, "servers": servers, "plugins": plugins,
            }
    raise RuntimeError("claude ended before answering")


def turn_costs(turns: list[dict[str, Any]]) -> list[float]:
    """Cost of each answer. total_cost_usd is the running total of the session, so take differences."""
    totals = [t["session_cost"] for t in turns]
    return [now - before for before, now in zip([0.0, *totals], totals)]


def run_session(root: Path, config: Path, questions: list[dict[str, Any]], model: str, effort: str, plugin: Path | None = None) -> list[dict[str, Any]]:
    command = ["claude", "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
               "--model", model, "--effort", effort, "--permission-mode", "auto", "--no-session-persistence",
               "--strict-mcp-config", "--mcp-config", str(config)]
    if plugin:
        command += ["--plugin-dir", str(plugin)]
    with tempfile.TemporaryFile("w+") as errors:
        process = subprocess.Popen(command, cwd=root, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=errors, text=True)
        assert process.stdin and process.stdout
        turns = []
        try:
            for q in questions:
                started = time.monotonic()
                message = {"type": "user", "message": {"role": "user", "content": [{"type": "text", "text": q["question"]}]}}
                process.stdin.write(json.dumps(message) + "\n")
                process.stdin.flush()
                turn = read_turn(process.stdout)
                turn |= {"question": q["question"], "seconds": time.monotonic() - started,
                         "facts": len(q["facts"]), "missing": grade(turn["answer"], q["facts"])}
                turns.append(turn)
        except (RuntimeError, BrokenPipeError) as error:
            errors.seek(0)
            raise SystemExit(f"session failed: {error}\n{errors.read()[-2000:]}") from error
        finally:
            process.stdin.close()
            process.terminate()
            process.wait()
    for turn, cost in zip(turns, turn_costs(turns)):
        turn["cost"] = cost
    return turns


def report(files: list[Path]) -> str:
    sessions = [json.loads(f.read_text()) for f in sorted(files)]
    # Grade the saved answers again, so a corrected fact list also applies to earlier runs.
    expected = {q["question"]: q["facts"] for sets in json.loads((HERE / "questions" / "live.json").read_text()).values()
                for questions in sets.values() for q in questions}
    for turn in (t for s in sessions for t in s["turns"]):
        facts = expected.get(turn["question"])
        if facts is not None:
            turn["facts"], turn["missing"] = len(facts), grade(turn["answer"], facts)
    out = ["| Set | Model | Arm | Sessions | Cost | Fresh input | Cached input | Output | Requests | Time | Facts found |",
           "| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"]
    for key in sorted({(s["corpus"], s["set"], s["model"], s["arm"]) for s in sessions}):
        group = [s["turns"] for s in sessions if (s["corpus"], s["set"], s["model"], s["arm"]) == key]

        def mean(field: str) -> float:
            return statistics.mean(sum(t[field] for t in turns) for turns in group)

        costs = [sum(t["cost"] for t in turns) for turns in group]
        facts = sum(t["facts"] for turns in group for t in turns)
        missing = sum(len(t["missing"]) for turns in group for t in turns)
        out.append(f"| {key[0]} {key[1]} | {key[2]} | {key[3]} | {len(group)} | ${statistics.mean(costs):.2f} ({min(costs):.2f}–{max(costs):.2f}) "
                   f"| {mean('input'):,.0f} | {mean('cached'):,.0f} | {mean('output'):,.0f} | {mean('requests'):.1f} "
                   f"| {mean('seconds'):.0f}s | {facts - missing}/{facts} |")
    return "\n".join(out)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--corpus", default="eshop")
    parser.add_argument("--set", action="append", help="question set (default: all of the corpus)")
    parser.add_argument("--reps", type=int, default=3)
    parser.add_argument("--model", default="claude-opus-5-5")
    parser.add_argument("--effort", default="medium")
    parser.add_argument("--arm", action="append", default=[], metavar="NAME=MCP_JSON", help="extra arm")
    parser.add_argument("--plugin-arm", action="append", default=[], metavar="NAME=DIR", help="extra arm: no MCP server, this plugin loaded")
    parser.add_argument("--tag", default="", help="label for this build, added to the callthread arm's name")
    parser.add_argument("--yes", action="store_true", help="really start the sessions")
    parser.add_argument("--report-only", action="store_true")
    args = parser.parse_args()

    RESULTS.mkdir(parents=True, exist_ok=True)
    if not args.report_only:
        sets = json.loads((HERE / "questions" / "live.json").read_text())[args.corpus]
        chosen = args.set or list(sets)
        extra = dict(a.split("=", 1) for a in args.arm)
        plugins = {name: Path(path).resolve() for name, path in (a.split("=", 1) for a in args.plugin_arm)}
        arms = 2 + len(extra) + len(plugins)
        print(f"{arms * args.reps * len(chosen)} sessions, {arms * args.reps * sum(len(sets[s]) for s in chosen)} questions on {args.model}")
        if not args.yes:
            raise SystemExit("Nothing started. Add --yes to run them.")

        spec = json.loads((HERE / "corpora.json").read_text())["corpora"][args.corpus]
        subprocess.run(["dotnet", "build", str(REPO / "src/CallThread.Server"), "-c", "Release", "-v", "q", "-nologo"], check=True)
        root, solution, _ = prepare_corpus(args.corpus, spec, REPO, WORK, print)
        server = REPO / "src/CallThread.Server/bin/Release/net10.0/callthread.dll"
        with_config, without_config = RESULTS / "with.mcp.json", RESULTS / "without.mcp.json"
        with_config.write_text(json.dumps({"mcpServers": {"callthread": {
            "type": "stdio", "command": "dotnet", "args": [str(server), "--solution", str(solution)]}}}))
        without_config.write_text('{"mcpServers":{}}')
        configs = {"callthread" + (f"-{args.tag}" if args.tag else ""): with_config, "without": without_config,
                   **{name: Path(path).resolve() for name, path in extra.items()},
                   **{name: without_config for name in plugins}}

        for rep in range(1, args.reps + 1):
            for position, set_name in enumerate(chosen):
                # The order rotates with every set and repeat, so drift and warm caches favour no arm.
                order = list(configs.items())
                first = (rep + position) % len(order)
                for arm, config in order[first:] + order[:first]:
                    turns = run_session(root, config, sets[set_name], args.model, args.effort, plugins.get(arm))
                    connected = [s for s in turns[0]["servers"] if s.get("status") == "connected"]
                    if arm in plugins and not any(json.loads((plugins[arm] / ".claude-plugin/plugin.json").read_text())["name"] == p for p in turns[0]["plugins"]):
                        raise SystemExit(f"{arm}: the plugin did not load; results would be meaningless")
                    if arm != "without" and arm not in plugins and not connected:
                        raise SystemExit(f"{arm}: the MCP server did not connect; results would be meaningless")
                    name = f"{args.corpus}-{set_name}-{arm}-{args.model}-{time.strftime('%Y%m%d-%H%M%S')}.json"
                    (RESULTS / name).write_text(json.dumps({"corpus": args.corpus, "set": set_name, "arm": arm, "model": args.model, "turns": turns}, indent=1))
                    print(f"{set_name} {arm} #{rep}: ${sum(t['cost'] for t in turns):.2f}, missing {[t['missing'] for t in turns]}", flush=True)

    print(report([f for f in RESULTS.glob("*.json") if not f.name.endswith(".mcp.json")]))


if __name__ == "__main__":
    main()
