"""Answer checks: does the evidence an approach gathered contain the answer, and how much noise came with it."""

from __future__ import annotations

import re
from dataclasses import dataclass

_FILE_HEADER = re.compile(r"^\s+(\S+\.(?:cs|razor|cshtml))\s*$")
_FOLDER_HEADER = re.compile(r"^(\S+/)\s+\(.*\)\s*$")
_GROUPED_LINE = re.compile(r"^\s+(\d+)\s")
_COMPACT = re.compile(r"^\s*(\S+\.(?:cs|razor|cshtml)):\s*(\d+(?:,\s*\d+)*)\s*$")
_INLINE = re.compile(r"(\S+\.(?:cs|razor|cshtml)):(\d+)")


def roslyn_locations(text: str) -> set[str]:
    """``path:line`` pairs in CallThread output, in each of its shapes:

    * inline ``path:line`` (callers, callees, trace_flow, find_symbol...);
    * find_references' grouped form: a file header line, then indented ``line  Member`` lines;
    * compact form ``path: 12, 40, 77`` (find_references compact=true);
    * listings grouped by folder: a ``src/Folder/  (Project)`` header, then ``Member  File.cs:12`` lines.
    """
    found: set[str] = set()
    current: str | None = None
    folder: str | None = None
    for line in text.splitlines():
        folder_header = _FOLDER_HEADER.match(line)
        if folder_header:
            folder, current = folder_header.group(1), None
            continue
        compact = _COMPACT.match(line)
        if compact:
            for number in compact.group(2).split(","):
                found.add(f"{compact.group(1)}:{number.strip()}")
            continue
        header = _FILE_HEADER.match(line)
        if header:
            current = header.group(1)
            continue
        if current:
            grouped = _GROUPED_LINE.match(line)
            if grouped and line.startswith("    "):
                found.add(f"{current}:{grouped.group(1)}")
                continue
            if not line.startswith("    "):
                current = None
        if not line.startswith(" "):
            folder = None if not _FOLDER_HEADER.match(line) else folder
        for match in _INLINE.finditer(line):
            path = match.group(1)
            if "/" not in path and folder:
                path = folder + path
            found.add(f"{path}:{match.group(2)}")
    return found


@dataclass
class LocationScore:
    truth: int
    found: int  # truth locations present in the evidence
    reported: int  # locations the approach surfaced (grep: matching lines)
    false_positives: int  # surfaced locations that are not part of the answer

    @property
    def recall(self) -> float:
        return self.found / self.truth if self.truth else 1.0

    @property
    def precision(self) -> float:
        return (self.reported - self.false_positives) / self.reported if self.reported else 1.0


def score_locations(truth: list[str], surfaced: set[str]) -> LocationScore:
    truth_set = set(truth)
    hit = truth_set & surfaced
    return LocationScore(
        truth=len(truth_set),
        found=len(hit),
        reported=len(surfaced),
        false_positives=len(surfaced - truth_set),
    )


def missing_facts(facts: list[str | dict[str, str]], evidence: str, side: str) -> list[str]:
    """Facts the answer has to rest on, checked as literal strings in the evidence a plan gathered.

    A fact is either one string that both plans must surface (a file or type name), or
    ``{"label": ..., "roslyn": ..., "baseline": ...}`` when the two show it differently: CallThread prints
    ``OrdersController.Create`` where the source the baseline reads says ``Task<IActionResult> Create(``.
    """
    missing = []
    for fact in facts:
        if isinstance(fact, str):
            label, needle = fact, fact
        else:
            label, needle = fact["label"], fact[side]
        if needle not in evidence:
            missing.append(label)
    return missing
