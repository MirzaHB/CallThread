"""Deterministic stand-ins for the built-in tools an agent uses without CallThread: Grep, Glob and Read.

The output formats follow Claude Code's built-in tools closely enough for token counting:

* Grep (ripgrep) ``output_mode="content"`` prints ``path:line:text`` (with ``-n``), ``files_with_matches``
  prints ``Found N files`` and one path per line, ``count`` prints ``path:count``.
* Read prints the file ``cat -n`` style (right-aligned line number, a tab, the line), at most 2000 lines,
  each line cut at 2000 characters.

Two deliberate choices keep the baseline cheap, so savings are never overstated:

* Paths are printed relative to the corpus root (Claude Code prints absolute paths, which cost more tokens).
* Results are sorted by path rather than by modification time, so runs are reproducible.

Implemented in pure Python (``re``) instead of shelling out to ripgrep so the harness has no extra dependency and
gives identical results on every machine. Patterns use Python regex syntax, which matches ripgrep's for the simple
patterns the question files use.
"""

from __future__ import annotations

import fnmatch
import os
import re
from dataclasses import dataclass, field
from pathlib import Path, PurePosixPath
from typing import Any

READ_LINE_LIMIT = 2000
READ_LINE_CHARS = 2000
SKIP_DIRS = {".git", "bin", "obj", "node_modules", ".vs", ".idea", "packages"}


@dataclass
class Corpus:
    root: Path
    exclude: list[str] = field(default_factory=list)  # path prefixes (posix, relative) left out of every search
    _files: list[str] | None = None

    def files(self) -> list[str]:
        if self._files is None:
            found: list[str] = []
            for dirpath, dirnames, filenames in os.walk(self.root):
                dirnames[:] = sorted(d for d in dirnames if d not in SKIP_DIRS)
                rel_dir = PurePosixPath(Path(dirpath).relative_to(self.root).as_posix())
                for name in filenames:
                    rel = (rel_dir / name).as_posix() if str(rel_dir) != "." else name
                    if not any(rel == e or rel.startswith(e.rstrip("/") + "/") for e in self.exclude):
                        found.append(rel)
            self._files = sorted(found)
        return self._files

    def read_text(self, rel: str) -> str:
        return (self.root / rel).read_text(encoding="utf-8-sig", errors="replace")


def _glob_match(rel: str, pattern: str) -> bool:
    """ripgrep/Claude Code style glob: a pattern without '/' matches the file name anywhere."""
    if "/" not in pattern:
        return fnmatch.fnmatchcase(PurePosixPath(rel).name, pattern)
    if pattern.startswith("**/"):
        return fnmatch.fnmatchcase(rel, pattern[3:]) or fnmatch.fnmatchcase(rel, pattern)
    return fnmatch.fnmatchcase(rel, pattern)


def _in_path(rel: str, path: str | None) -> bool:
    if not path or path in (".", "./"):
        return True
    path = path.strip("/")
    return rel == path or rel.startswith(path + "/")


TYPE_GLOBS = {"cs": ["*.cs"], "csproj": ["*.csproj"], "razor": ["*.razor", "*.cshtml"]}


def grep(corpus: Corpus, args: dict[str, Any]) -> tuple[str, list[tuple[str, int]]]:
    """Returns (tool output text, matched (path, line) pairs)."""
    flags = re.IGNORECASE if args.get("-i") else 0
    regex = re.compile(args["pattern"], flags)
    globs: list[str] = []
    if args.get("glob"):
        globs.append(args["glob"])
    if args.get("type"):
        globs.extend(TYPE_GLOBS[args["type"]])
    mode = args.get("output_mode", "files_with_matches")
    context = int(args.get("-C", 0))
    head_limit = args.get("head_limit")

    out: list[str] = []
    hits: list[tuple[str, int]] = []
    matched_files: list[tuple[str, int]] = []
    for rel in corpus.files():
        if not _in_path(rel, args.get("path")):
            continue
        if globs and not any(_glob_match(rel, g) for g in globs):
            continue
        lines = corpus.read_text(rel).splitlines()
        matched = [i for i, line in enumerate(lines) if regex.search(line)]
        if not matched:
            continue
        matched_files.append((rel, len(matched)))
        hits.extend((rel, i + 1) for i in matched)
        if mode == "content":
            shown: set[int] = set()
            for i in matched:
                for j in range(max(0, i - context), min(len(lines), i + context + 1)):
                    shown.add(j)
            last = None
            for j in sorted(shown):
                if context and last is not None and j > last + 1:
                    out.append("--")
                sep = ":" if j in matched else "-"
                out.append(f"{rel}{sep}{j + 1}{sep}{lines[j]}")
                last = j

    if mode == "files_with_matches":
        out = [rel for rel, _ in matched_files]
    elif mode == "count":
        out = [f"{rel}:{n}" for rel, n in matched_files]
    if head_limit:
        out = out[: int(head_limit)]

    if mode == "files_with_matches":
        text = f"Found {len(matched_files)} file{'s' if len(matched_files) != 1 else ''}\n" + "\n".join(out)
    elif not out:
        text = "No matches found"
    else:
        text = "\n".join(out)
    return text, hits


def glob(corpus: Corpus, args: dict[str, Any]) -> str:
    pattern = args["pattern"]
    found = [rel for rel in corpus.files() if _in_path(rel, args.get("path")) and _glob_match(rel, pattern)]
    return "\n".join(found) if found else "No files found"


def read(corpus: Corpus, args: dict[str, Any]) -> str:
    rel = args["file_path"]
    lines = corpus.read_text(rel).splitlines()
    offset = max(1, int(args.get("offset", 1)))
    limit = int(args.get("limit", READ_LINE_LIMIT))
    out = []
    for n in range(offset, min(len(lines), offset - 1 + limit) + 1):
        out.append(f"{n:>6}\t{lines[n - 1][:READ_LINE_CHARS]}")
    return "\n".join(out)


def run_step(corpus: Corpus, tool: str, args: dict[str, Any]) -> tuple[str, list[tuple[str, int]]]:
    if tool == "Grep":
        return grep(corpus, args)
    if tool == "Glob":
        return glob(corpus, args), []
    if tool == "Read":
        return read(corpus, args), []
    raise ValueError(f"unknown baseline tool {tool!r}")
