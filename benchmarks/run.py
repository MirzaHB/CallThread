#!/usr/bin/env python3
"""CallThread token benchmark.

For each question in questions/<corpus>.json it runs two scripted plans against the same checkout:

* ``roslyn``: the CallThread MCP tool calls a model would make (real calls to the real server over stdio).
* ``baseline``: Grep/Glob/Read calls a model would make without the server (emulated, see benchlib/baseline.py).

It counts the tokens each plan adds to the model's context, the number of tool calls, and checks that the
evidence each plan gathered contains the answer. Results go to results/<corpus>.json and results/REPORT.md.

Usage:
    python3 benchmarks/run.py                       # every corpus in corpora.json
    python3 benchmarks/run.py --corpus sampleshop   # one corpus
    python3 benchmarks/run.py --tokenizer anthropic # exact token counts (needs ANTHROPIC_API_KEY)

Requires the .NET 10 SDK and git. Python 3.10+, standard library only.
"""

from __future__ import annotations

import argparse
import json
import platform
import re
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

BENCH_DIR = Path(__file__).resolve().parent
REPO_ROOT = BENCH_DIR.parent
sys.path.insert(0, str(BENCH_DIR))

from benchlib import baseline, report, scoring  # noqa: E402
from benchlib.corpora import prepare_corpus  # noqa: E402
from benchlib.mcp_client import McpStdioClient  # noqa: E402
from benchlib.tokens import make_counter  # noqa: E402

WORK_DIR = BENCH_DIR / ".work"
RESULTS_DIR = BENCH_DIR / "results"
BUILTIN_TOOLS = {"Grep", "Glob", "Read"}
SERVER_DLL = REPO_ROOT / "src/CallThread.Server/bin/Release/net10.0/callthread.dll"


def log(message: str) -> None:
    print(message, file=sys.stderr, flush=True)


def build_server() -> list[str]:
    log("Building CallThread (Release)...")
    subprocess.run(
        ["dotnet", "build", str(REPO_ROOT / "src/CallThread.Server"), "-c", "Release", "-v", "q", "-nologo"],
        check=True,
    )
    return ["dotnet", str(SERVER_DLL)]


def git_revision(path: Path) -> str:
    try:
        return subprocess.run(
            ["git", "-C", str(path), "rev-parse", "--short", "HEAD"], capture_output=True, text=True, check=True
        ).stdout.strip() + ("-dirty" if subprocess.run(
            ["git", "-C", str(path), "status", "--porcelain", "--", "src"], capture_output=True, text=True
        ).stdout.strip() else "")
    except (subprocess.CalledProcessError, FileNotFoundError):
        return "unknown"


def wait_until_ready(client: McpStdioClient, timeout: float = 900) -> tuple[str, float]:
    started = time.monotonic()
    while True:
        text, _ = client.call_tool("workspace_status", {})
        if "State: ready" in text:
            return text, time.monotonic() - started
        if "State: failed" in text or time.monotonic() - started > timeout:
            raise SystemExit("workspace did not load:\n" + text)
        time.sleep(1)


def call_cost(counter: Any, tool: str, args: dict[str, Any], output: str) -> dict[str, int]:
    """Tokens one tool call adds to the conversation: the call itself (name + JSON input, written by the model)
    and its result (read by the model on every later turn)."""
    call_text = tool + json.dumps(args, separators=(",", ":"))
    return {"call_tokens": counter.count(call_text), "result_tokens": counter.count(output)}


MEMBER_DECL = re.compile(r"^\s*(public|private|protected|internal)\b[^=;]*\(")


def expand_read_hits(step: dict[str, Any], hits: list[tuple[str, int]], corpus: baseline.Corpus) -> list[dict[str, Any]]:
    """Turns a ``ReadHits`` step into the Read calls a careful agent makes to check grep hits.

    Small files (``whole_file_max`` lines or fewer) are read whole. In a large file the agent reads from the
    declaration of the member that contains the hit (found by scanning upwards, as an agent pages back to the
    method header) down to ``after`` lines past the hit. Overlapping ranges in one file merge into one Read.
    """
    exclude = step.get("exclude", [])
    whole_max = int(step.get("whole_file_max", 300))
    after = int(step.get("after", 10))
    by_file: dict[str, list[int]] = {}
    for rel, line in hits:
        if any(part in rel for part in exclude):
            continue
        by_file.setdefault(rel, []).append(line)
    reads: list[dict[str, Any]] = []
    for rel, lines in by_file.items():
        text = corpus.read_text(rel).splitlines()
        if len(text) <= whole_max:
            reads.append({"file_path": rel})
            continue
        ranges: list[list[int]] = []
        for line in sorted(lines):
            start = line
            for i in range(line, max(0, line - 400), -1):
                if MEMBER_DECL.match(text[i - 1]):
                    start = i
                    break
            lo, hi = max(1, start - 2), min(len(text), line + after)
            if ranges and lo <= ranges[-1][1] + 1:
                ranges[-1][1] = max(ranges[-1][1], hi)
            else:
                ranges.append([lo, hi])
        reads.extend({"file_path": rel, "offset": lo, "limit": hi - lo + 1} for lo, hi in ranges)
    return reads


def run_baseline(question: dict[str, Any], corpus: baseline.Corpus, counter: Any) -> list[dict[str, Any]]:
    calls: list[dict[str, Any]] = []
    grep_hits: dict[str, list[tuple[str, int]]] = {}
    for step in question["baseline"]:
        phase = step.get("phase", "verify")
        if step["tool"] == "ReadHits":
            source = step["from"]
            for args in expand_read_hits(step, grep_hits[source], corpus):
                output = baseline.read(corpus, args)
                calls.append({"tool": "Read", "args": args, "phase": phase, "output": output,
                              **call_cost(counter, "Read", args, output)})
            continue
        output, hits = baseline.run_step(corpus, step["tool"], step["args"])
        if step.get("id"):
            grep_hits[step["id"]] = hits
        calls.append({"tool": step["tool"], "args": step["args"], "phase": phase, "output": output,
                      "hits": [f"{p}:{n}" for p, n in hits], **call_cost(counter, step["tool"], step["args"], output)})
    return calls


def run_roslyn(question: dict[str, Any], client: McpStdioClient, corpus: baseline.Corpus, counter: Any) -> list[dict[str, Any]]:
    calls = []
    for step in question["roslyn"]:
        started = time.monotonic()
        if step["tool"] in BUILTIN_TOOLS:
            # A realistic plan still greps for things the server can't answer (e.g. a route string).
            output, _ = baseline.run_step(corpus, step["tool"], step["args"])
            is_error = False
        else:
            output, is_error = client.call_tool(step["tool"], step.get("args", {}))
        calls.append({"tool": step["tool"], "args": step.get("args", {}), "output": output, "is_error": is_error,
                      "ms": round((time.monotonic() - started) * 1000),
                      **call_cost(counter, step["tool"], step.get("args", {}), output)})
    return calls


def totals(calls: list[dict[str, Any]]) -> dict[str, int]:
    tokens = sum(c["call_tokens"] + c["result_tokens"] for c in calls)
    # Each call is one model turn; everything returned so far is re-read on every later turn.
    running, cumulative = 0, 0
    for c in calls:
        running += c["call_tokens"] + c["result_tokens"]
        cumulative += running
    return {"calls": len(calls), "tokens": tokens, "cumulative_tokens": cumulative,
            "chars": sum(len(c["output"]) for c in calls)}


def evaluate(question: dict[str, Any], roslyn_calls: list[dict[str, Any]], base_calls: list[dict[str, Any]]) -> dict[str, Any]:
    truth = question.get("truth", {})
    facts = truth.get("facts", [])
    locations = truth.get("locations", [])
    roslyn_text = "\n".join(c["output"] for c in roslyn_calls)
    base_text = "\n".join(c["output"] for c in base_calls)
    locate_calls = [c for c in base_calls if c["phase"] == "locate"]
    locate_text = "\n".join(c["output"] for c in locate_calls)
    result: dict[str, Any] = {
        "roslyn_missing_facts": scoring.missing_facts(facts, roslyn_text, "roslyn"),
        "baseline_missing_facts": scoring.missing_facts(facts, base_text, "baseline"),
        "grep_only_missing_facts": scoring.missing_facts(facts, locate_text, "baseline"),
        "roslyn_errors": [c["tool"] for c in roslyn_calls if c["is_error"]],
    }
    if locations:
        roslyn_locs = scoring.roslyn_locations(roslyn_text)
        grep_locs = {h for c in locate_calls for h in c.get("hits", [])}
        result["roslyn_locations"] = vars(scoring.score_locations(locations, roslyn_locs & set(locations)))
        result["roslyn_locations"]["missing"] = sorted(set(locations) - roslyn_locs)
        result["grep_locations"] = vars(scoring.score_locations(locations, grep_locs))
        result["grep_locations"]["missing"] = sorted(set(locations) - grep_locs)
    return result


def run_corpus(name: str, spec: dict[str, Any], server_cmd: list[str], counter: Any, only: set[str]) -> dict[str, Any]:
    questions = json.loads((BENCH_DIR / "questions" / f"{name}.json").read_text())["questions"]
    if only:
        questions = [q for q in questions if q["id"] in only]
    root, solution, setup_notes = prepare_corpus(name, spec, REPO_ROOT, WORK_DIR, log)
    corpus = baseline.Corpus(root, exclude=spec.get("exclude", []))
    cs_files = [f for f in corpus.files() if f.endswith(".cs")]
    cs_lines = sum(len(corpus.read_text(f).splitlines()) for f in cs_files)

    log(f"[{name}] starting CallThread on {solution.relative_to(root)}")
    with McpStdioClient([*server_cmd, "--solution", str(solution), "--no-watch", *spec.get("server_args", [])], cwd=str(root)) as client:
        client.initialize()
        tools = client.list_tools()
        status, load_seconds = wait_until_ready(client)
        diagnostics, _ = client.call_tool("diagnostics", {"severity": "error", "limit": 10})
        log(f"[{name}] ready in {load_seconds:.0f}s; {diagnostics.splitlines()[0]}")

        schema_text = json.dumps(tools, separators=(",", ":"))
        results = []
        for q in questions:
            log(f"[{name}] {q['id']}")
            roslyn_calls = run_roslyn(q, client, corpus, counter)
            base_calls = run_baseline(q, corpus, counter)
            locate = [c for c in base_calls if c["phase"] == "locate"]
            results.append({
                "id": q["id"], "category": q["category"], "question": q["question"],
                "roslyn": totals(roslyn_calls), "baseline": totals(base_calls), "grep_only": totals(locate),
                "check": evaluate(q, roslyn_calls, base_calls),
                "notes": q.get("notes", ""),
                "roslyn_calls": roslyn_calls, "baseline_calls": base_calls,
            })

    return {
        "corpus": name,
        "description": spec.get("description", ""),
        "revision": spec.get("commit") or git_revision(REPO_ROOT),
        "setup_notes": setup_notes,
        "solution": str(solution.relative_to(root)),
        "cs_files": len(cs_files), "cs_lines": cs_lines,
        "projects": status.split(" projects")[0].rsplit("· ", 1)[-1] if "projects" in status else "?",
        "load_seconds": round(load_seconds, 1),
        "compile_errors": diagnostics.splitlines()[0],
        "schema_tokens": counter.count(schema_text) + counter.count(client.instructions),
        "questions": results,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--corpus", action="append", help="corpus name from corpora.json (repeatable; default all)")
    parser.add_argument("--question", action="append", default=[], help="only these question ids (repeatable)")
    parser.add_argument("--tokenizer", choices=["approx", "anthropic"], default="approx")
    parser.add_argument("--server", nargs="+", help="command that starts the server (default: build and run this repo's)")
    parser.add_argument("--out", type=Path, default=RESULTS_DIR)
    parser.add_argument("--report-only", action="store_true", help="re-render REPORT.md from the existing result files")
    args = parser.parse_args()

    corpora = json.loads((BENCH_DIR / "corpora.json").read_text())["corpora"]
    if args.report_only:
        write_report(args.out, list(corpora))
        return
    names = args.corpus or list(corpora)
    unknown = [n for n in names if n not in corpora]
    if unknown:
        raise SystemExit(f"unknown corpus: {', '.join(unknown)} (known: {', '.join(corpora)})")

    counter = make_counter(args.tokenizer, WORK_DIR)
    # The server runs with the corpus as its working directory, so make relative paths absolute first.
    server_cmd = [str(Path(a).resolve()) if Path(a).exists() else a for a in args.server] if args.server else build_server()

    runs = [run_corpus(n, corpora[n], server_cmd, counter, set(args.question)) for n in names]
    meta = {
        "generated": datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M UTC"),
        "callthread_revision": git_revision(REPO_ROOT),
        "tokenizer": counter.description,
        "platform": f"{platform.system()} {platform.machine()}, Python {platform.python_version()}",
        "dotnet": subprocess.run(["dotnet", "--version"], capture_output=True, text=True).stdout.strip(),
    }

    args.out.mkdir(parents=True, exist_ok=True)
    full_dir = WORK_DIR / "results-full"
    full_dir.mkdir(parents=True, exist_ok=True)
    for run in runs:
        data = {"meta": meta, **run}
        # Full tool outputs (including third-party source text) stay in the git-ignored work folder; the committed
        # results keep sizes, token counts and locations only.
        (full_dir / f"{run['corpus']}.json").write_text(json.dumps(data, indent=2) + "\n")
        (args.out / f"{run['corpus']}.json").write_text(json.dumps(strip_outputs(data), indent=2) + "\n")
    write_report(args.out, list(corpora))


def strip_outputs(data: dict[str, Any]) -> dict[str, Any]:
    stripped = json.loads(json.dumps(data))
    for q in stripped["questions"]:
        for call in q["roslyn_calls"] + q["baseline_calls"]:
            output = call.pop("output")
            call["output_lines"] = output.count("\n") + 1 if output else 0
            call["output_chars"] = len(output)
            call["output_truncated_by_server"] = "omitted (output budget)" in output
    return stripped


def write_report(out: Path, order: list[str]) -> None:
    # The report covers every corpus that has results on disk, so one corpus can be re-run on its own.
    all_runs = [json.loads(p.read_text()) for p in sorted(out.glob("*.json"))]
    all_runs.sort(key=lambda r: order.index(r["corpus"]) if r["corpus"] in order else len(order))
    (out / "REPORT.md").write_text(report.render(all_runs))
    log(f"Wrote {out / 'REPORT.md'}")


if __name__ == "__main__":
    main()
