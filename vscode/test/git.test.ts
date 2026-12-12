import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync, mkdirSync } from "node:fs";
import { tmpdir } from "node:os";
import * as path from "node:path";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { collectChanges, resolveBaseRef } from "../src/git";

let repo: string;
const git = (...args: string[]) => execFileSync("git", args, { cwd: repo, encoding: "utf8" });
const write = (file: string, text: string) => {
  mkdirSync(path.dirname(path.join(repo, file)), { recursive: true });
  writeFileSync(path.join(repo, file), text);
};

beforeAll(() => {
  repo = mkdtempSync(path.join(tmpdir(), "rs-git-"));
  git("init", "-q", "-b", "main");
  git("config", "user.email", "t@example.com");
  git("config", "user.name", "t");
  git("config", "commit.gpgsign", "false");
  write("src/Order.cs", "class Order\n{\n    int A;\n    int B;\n}\n");
  write("src/Gone.cs", "class Gone {}\n");
  git("add", ".");
  git("commit", "-qm", "init");
  git("checkout", "-qb", "feature");
  write("src/Committed.cs", "class Committed {}\n");
  git("add", ".");
  git("commit", "-qm", "feature work");
  // working tree: one staged edit, one unstaged deletion, one untracked file
  write("src/Order.cs", "class Order\n{\n    int A;\n    int C;\n    int D;\n}\n");
  git("add", "src/Order.cs");
  rmSync(path.join(repo, "src/Gone.cs"));
  write("src/Untracked.cs", "class U\n{\n}\n");
});

afterAll(() => {
  rmSync(repo, { recursive: true, force: true });
});

describe("collectChanges", () => {
  it("working: staged, unstaged and untracked vs HEAD", async () => {
    const r = await collectChanges(path.join(repo, "src"), { scope: "working" });
    expect(r.gitRoot).toBe(path.resolve(execFileSync("git", ["rev-parse", "--show-toplevel"], { cwd: repo, encoding: "utf8" }).trim()));
    const summary = r.changes.map((c) => `${c.path}:${c.status}`);
    expect(summary).toEqual(["src/Gone.cs:deleted", "src/Order.cs:modified", "src/Untracked.cs:added"]);
    expect(r.changes.find((c) => c.path === "src/Order.cs")?.hunks).toEqual([{ oldStart: 4, oldLines: 1, newStart: 4, newLines: 2 }]);
    expect(r.changes.find((c) => c.path === "src/Untracked.cs")?.hunks).toEqual([{ oldStart: 0, oldLines: 0, newStart: 1, newLines: 3 }]);
  });

  it("staged: index only", async () => {
    const r = await collectChanges(repo, { scope: "staged" });
    expect(r.changes.map((c) => c.path)).toEqual(["src/Order.cs"]);
  });

  it("branch: everything since the merge base with main", async () => {
    const r = await collectChanges(repo, { scope: "branch", baseRef: "main" });
    expect(r.base?.ref).toBe("main");
    expect(r.base?.commit).toBe(git("rev-parse", "main").trim());
    expect(r.changes.map((c) => c.path)).toEqual(["src/Committed.cs", "src/Gone.cs", "src/Order.cs", "src/Untracked.cs"]);
  });

  it("auto-detects main as the base when there is no upstream", async () => {
    expect(await resolveBaseRef(repo, "")).toBe("main");
  });

  it("works before the first commit", async () => {
    const fresh = mkdtempSync(path.join(tmpdir(), "rs-git-fresh-"));
    try {
      execFileSync("git", ["init", "-q"], { cwd: fresh });
      writeFileSync(path.join(fresh, "A.cs"), "class A {}\n");
      const r = await collectChanges(fresh, { scope: "working" });
      expect(r.changes.map((c) => `${c.path}:${c.status}`)).toEqual(["A.cs:added"]);
    } finally {
      rmSync(fresh, { recursive: true, force: true });
    }
  });

  it("fails clearly outside a repository", async () => {
    const dir = mkdtempSync(path.join(tmpdir(), "rs-nogit-"));
    try {
      await expect(collectChanges(dir, { scope: "working" })).rejects.toThrow(/not a git repository/i);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});
