#!/usr/bin/env python3
"""Count how often Claude Code used CallThread versus grep/glob/reading .cs files.

Reads Claude Code session transcripts (~/.claude/projects/**/*.jsonl) and prints, per session:
callthread tool calls by tool, Grep/Glob/Read/Bash calls that targeted C# files, and the share
of C# lookups that went through CallThread. Subagent transcripts count toward their session.

  python3 scripts/tool-usage.py --project ~/src/my-repo        # sessions run in that folder
  python3 scripts/tool-usage.py --last 5                       # the five most recent sessions
  python3 scripts/tool-usage.py --project . --last 3 --verbose # also list each C# text search

Standard library only.
"""

import argparse
import json
import os
import re
import sys
from collections import Counter, defaultdict
from datetime import datetime

ROSLYN_TOOL = re.compile(r"^mcp__.*callthread.*__(\w+)$")
CS_TARGET = re.compile(
    r"\.cs(?![A-Za-z0-9_])|(--type[= ]|-t )cs(?![A-Za-z])|--include=\S*\.cs(?![A-Za-z0-9_])")
SEARCH_CMD = re.compile(r"(^|[^A-Za-z0-9_./-])(grep|egrep|rg|ag|ack|findstr|find|git grep)(?![A-Za-z0-9_-])")
READ_CMD = re.compile(r"(^|[^A-Za-z0-9_./-])(cat|head|tail|less|more|bat|sed -n)\s")


def classify_text_call(name, tool_input):
    """Return a label when a built-in tool call searched or read C# source, else None."""
    if not isinstance(tool_input, dict):
        return None
    if name == "Read":
        return "Read .cs" if str(tool_input.get("file_path", "")).endswith(".cs") else None
    if name == "Grep":
        if tool_input.get("type") == "cs" or any(
                CS_TARGET.search(str(tool_input.get(k) or "")) for k in ("glob", "path")):
            return "Grep .cs"
        return None
    if name == "Glob":
        return "Glob .cs" if CS_TARGET.search(str(tool_input.get("pattern", ""))) else None
    if name == "Bash":
        command = str(tool_input.get("command", ""))
        if not CS_TARGET.search(command):
            return None
        if SEARCH_CMD.search(command):
            return "Bash grep .cs"
        if READ_CMD.search(command):
            return "Bash read .cs"
    return None


def tool_uses(path):
    """Yield (record, tool_use block) for every tool call in a transcript file."""
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            for line in f:
                try:
                    record = json.loads(line)
                except ValueError:
                    continue
                if not isinstance(record, dict) or record.get("type") != "assistant":
                    continue
                content = (record.get("message") or {}).get("content")
                if not isinstance(content, list):
                    continue
                for block in content:
                    if isinstance(block, dict) and block.get("type") == "tool_use":
                        yield record, block
    except OSError:
        return


def first_meta(path):
    """(cwd, first timestamp) of a transcript, from the first records that carry them."""
    cwd = stamp = None
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            for i, line in enumerate(f):
                if i > 200 or (cwd and stamp):
                    break
                try:
                    record = json.loads(line)
                except ValueError:
                    continue
                if isinstance(record, dict):
                    cwd = cwd or record.get("cwd")
                    stamp = stamp or record.get("timestamp")
    except OSError:
        pass
    return cwd, stamp


def find_sessions(root):
    """Map session id -> {'main': path or None, 'files': [paths]} for every transcript under root."""
    sessions = defaultdict(lambda: {"main": None, "files": []})
    for dirpath, _, filenames in os.walk(root):
        for name in filenames:
            if not name.endswith(".jsonl"):
                continue
            path = os.path.join(dirpath, name)
            parts = os.path.relpath(path, root).split(os.sep)
            if "subagents" in parts:
                # <project>/<session-id>/subagents/agent-*.jsonl belongs to <session-id>.
                session_id = parts[parts.index("subagents") - 1]
            else:
                session_id = name[:-len(".jsonl")]
                sessions[session_id]["main"] = path
            sessions[session_id]["files"].append(path)
    return sessions


def under(path, folder):
    try:
        path, folder = os.path.realpath(path), os.path.realpath(folder)
        return os.path.commonpath([path, folder]) == folder
    except ValueError:
        return False


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--project", help="only sessions whose working folder is this folder or inside it")
    parser.add_argument("--last", type=int, default=10, help="most recent N sessions (default 10, 0 = all)")
    parser.add_argument("--root", default=os.path.join(os.path.expanduser("~"), ".claude", "projects"),
                        help="transcript folder (default ~/.claude/projects)")
    parser.add_argument("--verbose", action="store_true", help="list each C# grep/glob/read call")
    args = parser.parse_args(argv)

    if not os.path.isdir(args.root):
        print(f"No transcripts found: {args.root} does not exist.", file=sys.stderr)
        return 1

    rows = []
    for session_id, info in find_sessions(args.root).items():
        meta_path = info["main"] or info["files"][0]
        cwd, stamp = first_meta(meta_path)
        if args.project and not (cwd and under(cwd, os.path.expanduser(args.project))):
            continue
        roslyn, text, examples = Counter(), Counter(), []
        for path in info["files"]:
            for _, block in tool_uses(path):
                name = str(block.get("name", ""))
                match = ROSLYN_TOOL.match(name)
                if match:
                    roslyn[match.group(1)] += 1
                    continue
                label = classify_text_call(name, block.get("input"))
                if label:
                    text[label] += 1
                    examples.append((label, json.dumps(block.get("input"), ensure_ascii=False)[:160]))
        modified = max(os.path.getmtime(p) for p in info["files"])
        rows.append((modified, session_id, cwd, stamp, roslyn, text, examples))

    rows.sort(key=lambda r: r[0], reverse=True)
    if args.last > 0:
        rows = rows[:args.last]
    if not rows:
        where = f" for {args.project}" if args.project else ""
        print(f"No sessions found{where} under {args.root}.")
        return 0

    total_roslyn, total_text = Counter(), Counter()
    for modified, session_id, cwd, stamp, roslyn, text, examples in rows:
        when = (stamp or datetime.fromtimestamp(modified).isoformat())[:16].replace("T", " ")
        r, t = sum(roslyn.values()), sum(text.values())
        print(f"{when}  {session_id[:8]}  {cwd or '?'}")
        print(f"  callthread: {r:3}  " + (", ".join(f"{k} {v}" for k, v in roslyn.most_common()) or "-"))
        print(f"  C# via text: {t:3}  " + (", ".join(f"{k} {v}" for k, v in text.most_common()) or "-"))
        print(f"  share via callthread: {share(r, t)}")
        if args.verbose:
            for label, detail in examples:
                print(f"    {label}: {detail}")
        total_roslyn.update(roslyn)
        total_text.update(text)

    r, t = sum(total_roslyn.values()), sum(total_text.values())
    print()
    print(f"Totals over {len(rows)} session(s)")
    print(f"  callthread: {r:3}  " + (", ".join(f"{k} {v}" for k, v in total_roslyn.most_common()) or "-"))
    print(f"  C# via text: {t:3}  " + (", ".join(f"{k} {v}" for k, v in total_text.most_common()) or "-"))
    print(f"  share via callthread: {share(r, t)}")
    return 0


def share(roslyn, text):
    return "n/a (no C# lookups)" if roslyn + text == 0 else f"{100 * roslyn / (roslyn + text):.0f}%"


if __name__ == "__main__":
    sys.exit(main())
