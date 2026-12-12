/**
 * Parses `git diff --unified=0 --no-color --no-ext-diff -M` output into changed files and hunks.
 * Pure: no process spawning, no vscode.
 */
import type { DiffHunk, FileChange } from "./contract";

const HUNK_RE = /^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@/;

/** Strips the a/ or b/ prefix and git's C-style quoting from a diff header path. */
export function unquotePath(raw: string): string {
  let p = raw.trim();
  if (p.startsWith('"') && p.endsWith('"')) {
    p = p.slice(1, -1).replace(/\\([\\"tn]|[0-7]{3})/g, (_m, esc: string) => {
      switch (esc) {
        case "t": return "\t";
        case "n": return "\n";
        case "\\": return "\\";
        case '"': return '"';
        default: return String.fromCharCode(parseInt(esc, 8));
      }
    });
    // Octal escapes encode UTF-8 bytes; re-decode them.
    p = Buffer.from(p, "latin1").toString("utf8");
  }
  return p;
}

function stripPrefix(p: string): string {
  return p.startsWith("a/") || p.startsWith("b/") ? p.slice(2) : p;
}

export function parseUnifiedDiff(text: string): FileChange[] {
  const files: FileChange[] = [];
  let current: FileChange | undefined;
  let oldSide: string | undefined;

  for (const line of text.split(/\r?\n/)) {
    if (line.startsWith("diff --git ")) {
      // Best-effort name from the header; ---/+++ or rename lines below override it.
      const header = /^diff --git a\/(.+) b\/(.+)$/.exec(line);
      current = { path: header?.[2] ?? "", status: "modified", hunks: [] };
      oldSide = undefined;
      files.push(current);
      continue;
    }
    if (!current) continue;

    if (line.startsWith("@@")) {
      const m = HUNK_RE.exec(line);
      if (m) {
        const hunk: DiffHunk = {
          oldStart: Number(m[1]),
          oldLines: m[2] === undefined ? 1 : Number(m[2]),
          newStart: Number(m[3]),
          newLines: m[4] === undefined ? 1 : Number(m[4]),
        };
        current.hunks.push(hunk);
      }
      continue;
    }
    // Header lines only appear before the first hunk.
    if (current.hunks.length > 0) continue;

    if (line.startsWith("new file mode")) current.status = "added";
    else if (line.startsWith("deleted file mode")) current.status = "deleted";
    else if (line.startsWith("rename from ")) {
      current.status = "renamed";
      current.oldPath = unquotePath(line.slice("rename from ".length));
    } else if (line.startsWith("rename to ")) {
      current.path = unquotePath(line.slice("rename to ".length));
    } else if (line.startsWith("--- ")) {
      const p = unquotePath(line.slice(4));
      if (p !== "/dev/null") oldSide = stripPrefix(p);
    } else if (line.startsWith("+++ ")) {
      const p = unquotePath(line.slice(4));
      current.path = p === "/dev/null" ? oldSide ?? "" : stripPrefix(p);
    }
  }

  // Binary files and pure mode changes have no ---/+++ lines; drop entries we could not name.
  return files.filter((f) => f.path !== "");
}

/** Merges diffs (e.g. tracked changes plus untracked files), later entries win per path. */
export function mergeChanges(...lists: FileChange[][]): FileChange[] {
  const byPath = new Map<string, FileChange>();
  for (const list of lists) for (const f of list) byPath.set(f.path, f);
  return [...byPath.values()].sort((a, b) => a.path.localeCompare(b.path));
}

/** Treats an untracked file as fully added. */
export function untrackedAsAdded(path: string, lineCount: number): FileChange {
  return { path, status: "added", hunks: [{ oldStart: 0, oldLines: 0, newStart: 1, newLines: lineCount }] };
}

export function countLines(text: string): number {
  if (text.length === 0) return 0;
  const n = text.split("\n").length;
  return text.endsWith("\n") ? n - 1 : n;
}

export function isCSharpPath(path: string): boolean {
  return /\.(cs|razor|cshtml)$/i.test(path);
}
