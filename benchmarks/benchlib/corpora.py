"""Getting a corpus ready: pinned checkout, buildable SDK, solution file, NuGet restore.

CallThread needs restored projects: without restore, references to packages don't resolve and the compiler
cannot bind calls, so queries come back empty instead of failing. So every corpus is restored before a run, and
the run records the compile-error count the server reports.
"""

from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path
from typing import Any, Callable


def _run(cmd: list[str], cwd: Path | None = None, quiet: bool = False) -> subprocess.CompletedProcess[str]:
    result = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True)
    if result.returncode != 0 and not quiet:
        raise SystemExit(f"command failed ({result.returncode}): {' '.join(cmd)}\n{result.stdout[-4000:]}\n{result.stderr[-4000:]}")
    return result


def _checkout(repo: str, commit: str, dest: Path, log: Callable[[str], None]) -> None:
    if (dest / ".git").exists():
        head = _run(["git", "-C", str(dest), "rev-parse", "HEAD"]).stdout.strip()
        if head == commit:
            return
    log(f"Fetching {repo} @ {commit[:12]} into {dest}")
    dest.mkdir(parents=True, exist_ok=True)
    _run(["git", "init", "-q", str(dest)])
    _run(["git", "-C", str(dest), "remote", "remove", "origin"], quiet=True)
    _run(["git", "-C", str(dest), "remote", "add", "origin", repo])
    _run(["git", "-C", str(dest), "fetch", "-q", "--depth", "1", "origin", commit])
    _run(["git", "-C", str(dest), "checkout", "-q", "--force", "FETCH_HEAD"])


def _installed_sdks() -> list[str]:
    out = _run(["dotnet", "--list-sdks"]).stdout
    return [line.split()[0] for line in out.splitlines() if line.strip()]


def _version_key(version: str) -> tuple[int, ...]:
    return tuple(int(p) for p in re.findall(r"\d+", version.split("-")[0])[:3])


def _fix_sdk_pin(root: Path, notes: list[str]) -> None:
    """If global.json pins an SDK feature band newer than any installed one, point it at the newest installed SDK
    of the same major version. Only the scratch checkout is changed, and the run records it."""
    global_json = root / "global.json"
    if not global_json.exists():
        return
    if _run(["dotnet", "--version"], cwd=root, quiet=True).returncode == 0:
        return
    data = json.loads(global_json.read_text())
    pinned = data.get("sdk", {}).get("version", "")
    same_major = [v for v in _installed_sdks() if _version_key(v)[:1] == _version_key(pinned)[:1]]
    if not same_major:
        raise SystemExit(f"{root.name} needs .NET SDK {pinned}; install a {pinned.split('.')[0]}.x SDK")
    chosen = max(same_major, key=_version_key)
    data["sdk"]["version"] = chosen
    data["sdk"]["rollForward"] = "latestFeature"
    global_json.write_text(json.dumps(data, indent=2) + "\n")
    notes.append(f"global.json pins SDK {pinned}; ran with installed SDK {chosen}")


def _filtered_solution(root: Path, source: str, drop: list[str], target: str) -> Path:
    """Writes a copy of an .slnx without the projects whose path contains any of ``drop``."""
    lines = (root / source).read_text(encoding="utf-8-sig").splitlines()
    kept = [line for line in lines if not ("<Project " in line and any(d in line for d in drop))]
    path = root / target
    path.write_text("\n".join(kept) + "\n", encoding="utf-8")
    return path


_GUARD_FILES = ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props")


def _isolate(corpora_dir: Path) -> None:
    """Checkouts live inside this repo, and MSBuild looks upward for Directory.Build.props/.targets and
    Directory.Packages.props. Without a stop, a corpus that lacks its own files would import CallThread's (central
    package management, warnings as errors) and fail to restore. Empty files here end that search."""
    corpora_dir.mkdir(parents=True, exist_ok=True)
    for name in _GUARD_FILES:
        guard = corpora_dir / name
        if not guard.exists():
            guard.write_text("<!-- Stops MSBuild from importing the CallThread repo's build files into benchmark corpora. -->\n<Project />\n")


def prepare_corpus(name: str, spec: dict[str, Any], repo_root: Path, work_dir: Path,
                   log: Callable[[str], None]) -> tuple[Path, Path, list[str]]:
    """Returns (corpus root, solution path, setup notes)."""
    notes: list[str] = []
    if "path" in spec:
        root = (repo_root / spec["path"]).resolve()
    else:
        _isolate(work_dir / "corpora")
        root = work_dir / "corpora" / name
        _checkout(spec["repo"], spec["commit"], root, log)
    _fix_sdk_pin(root, notes)

    solution = root / spec["solution"]
    if spec.get("drop_projects"):
        solution = _filtered_solution(root, spec["solution"], spec["drop_projects"], f"{name}.bench.slnx")
        notes.append("left out of the solution and of every search: " + ", ".join(spec["drop_projects"]))

    marker = root / "obj.bench-restored"
    stamp = f"{spec.get('commit', 'local')}|{solution.name}"
    if not marker.exists() or marker.read_text() != stamp or "path" in spec:
        log(f"[{name}] dotnet restore {solution.name} (first run downloads packages)")
        _run(["dotnet", "restore", str(solution), "-nologo", "-v", "q"], cwd=root)
        if "path" not in spec:
            marker.write_text(stamp)
    return root, solution, notes
