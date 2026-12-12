/**
 * Collects pending changes from git for a scope. No vscode import: the git runner
 * is injectable so this can be tested against real temporary repositories.
 */
import { execFile } from "node:child_process";
import { readFile } from "node:fs/promises";
import * as path from "node:path";
import type { FileChange, Scope } from "./contract";
import { countLines, mergeChanges, parseUnifiedDiff, untrackedAsAdded } from "./diff";

export type GitRunner = (args: readonly string[], cwd: string) => Promise<string>;

export class GitError extends Error {
  constructor(message: string, public readonly args: readonly string[]) {
    super(message);
    this.name = "GitError";
  }
}

export const runGit: GitRunner = (args, cwd) =>
  new Promise((resolve, reject) => {
    execFile("git", args, { cwd, maxBuffer: 64 * 1024 * 1024, windowsHide: true }, (err, stdout, stderr) => {
      if (err) {
        const code = (err as NodeJS.ErrnoException).code;
        const msg = code === "ENOENT" ? "git was not found on PATH" : stderr.trim() || err.message;
        reject(new GitError(msg, args));
      } else {
        resolve(stdout);
      }
    });
  });

const DIFF_FLAGS = ["--unified=0", "--no-color", "--no-ext-diff", "-M", "--src-prefix=a/", "--dst-prefix=b/"];

/** Git's well-known empty tree object. */
const EMPTY_TREE = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

export interface CollectedChanges {
  gitRoot: string;
  scope: Scope;
  base?: { ref: string; commit: string };
  changes: FileChange[];
}

export interface CollectOptions {
  scope: Scope;
  /** Base ref for the branch scope; empty means auto-detect. */
  baseRef?: string;
  git?: GitRunner;
  /** Cap on untracked file size read for line counting. */
  maxUntrackedBytes?: number;
}

export async function findGitRoot(cwd: string, git: GitRunner = runGit): Promise<string> {
  return path.resolve((await git(["rev-parse", "--show-toplevel"], cwd)).trim());
}

async function tryGit(git: GitRunner, args: string[], cwd: string): Promise<string | undefined> {
  try {
    return (await git(args, cwd)).trim();
  } catch {
    return undefined;
  }
}

/** Upstream of the current branch, else origin/HEAD, else main/master. */
export async function resolveBaseRef(root: string, configured: string | undefined, git: GitRunner = runGit): Promise<string> {
  if (configured) return configured;
  const candidates: string[] = [];
  const upstream = await tryGit(git, ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}"], root);
  if (upstream) candidates.push(upstream);
  const originHead = await tryGit(git, ["symbolic-ref", "--short", "refs/remotes/origin/HEAD"], root);
  if (originHead) candidates.push(originHead);
  candidates.push("origin/main", "main", "origin/master", "master");
  for (const ref of candidates) {
    if (await tryGit(git, ["rev-parse", "--verify", "--quiet", `${ref}^{commit}`], root)) return ref;
  }
  throw new GitError("Could not find a base branch for the 'branch' scope; set callThread.baseRef", []);
}

async function untracked(root: string, git: GitRunner, maxBytes: number): Promise<FileChange[]> {
  const out = await git(["ls-files", "--others", "--exclude-standard", "-z"], root);
  const files = out.split("\0").filter((f) => f.length > 0);
  return Promise.all(
    files.map(async (f) => {
      let lines = 1;
      try {
        const buf = await readFile(path.join(root, f));
        lines = buf.length > maxBytes ? 1 : Math.max(1, countLines(buf.toString("utf8")));
      } catch {
        // unreadable (permissions, race with deletion): still report it as added
      }
      return untrackedAsAdded(f, lines);
    }),
  );
}

export async function collectChanges(cwd: string, opts: CollectOptions): Promise<CollectedChanges> {
  const git = opts.git ?? runGit;
  const root = await findGitRoot(cwd, git);
  const maxBytes = opts.maxUntrackedBytes ?? 2 * 1024 * 1024;
  const hasHead = (await tryGit(git, ["rev-parse", "--verify", "--quiet", "HEAD"], root)) !== undefined;

  switch (opts.scope) {
    case "staged": {
      const diff = await git(["diff", "--cached", ...DIFF_FLAGS], root);
      return { gitRoot: root, scope: "staged", changes: mergeChanges(parseUnifiedDiff(diff)) };
    }
    case "working": {
      // Before the first commit there is no HEAD: compare tracked files with the empty tree.
      const diff = await git(["diff", hasHead ? "HEAD" : EMPTY_TREE, ...DIFF_FLAGS], root);
      return { gitRoot: root, scope: "working", changes: mergeChanges(parseUnifiedDiff(diff), await untracked(root, git, maxBytes)) };
    }
    case "branch": {
      const ref = await resolveBaseRef(root, opts.baseRef, git);
      const commit = (await git(["merge-base", ref, "HEAD"], root)).trim();
      const diff = await git(["diff", commit, ...DIFF_FLAGS], root);
      return {
        gitRoot: root,
        scope: "branch",
        base: { ref, commit },
        changes: mergeChanges(parseUnifiedDiff(diff), await untracked(root, git, maxBytes)),
      };
    }
  }
}
