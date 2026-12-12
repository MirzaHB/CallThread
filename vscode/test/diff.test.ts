import { describe, expect, it } from "vitest";
import { countLines, isCSharpPath, mergeChanges, parseUnifiedDiff, unquotePath } from "../src/diff";

const DIFF = `diff --git a/src/Shop.Application/OrderService.cs b/src/Shop.Application/OrderService.cs
index 1111111..2222222 100644
--- a/src/Shop.Application/OrderService.cs
+++ b/src/Shop.Application/OrderService.cs
@@ -21 +21,2 @@ public sealed class OrderService(
-        var errors = validator.Validate(request);
+        var errors = validator.Validate(request);
+        // ---- not a header
@@ -40,0 +42,3 @@
+a
+b
+c
diff --git a/src/New.cs b/src/New.cs
new file mode 100644
index 0000000..3333333
--- /dev/null
+++ b/src/New.cs
@@ -0,0 +1,5 @@
+1
diff --git a/src/Old.cs b/src/Old.cs
deleted file mode 100644
index 4444444..0000000
--- a/src/Old.cs
+++ /dev/null
@@ -1,7 +0,0 @@
-x
diff --git a/src/A.cs b/src/B.cs
similarity 90%
rename from src/A.cs
rename to src/B.cs
index 5555555..6666666 100644
--- a/src/A.cs
+++ b/src/B.cs
@@ -3 +3 @@
-old
+new
diff --git a/img.png b/img.png
index 7777777..8888888 100644
Binary files a/img.png and b/img.png differ
`;

describe("parseUnifiedDiff", () => {
  const files = parseUnifiedDiff(DIFF);
  const byPath = new Map(files.map((f) => [f.path, f]));

  it("finds every file", () => {
    expect(files.map((f) => f.path)).toEqual(["src/Shop.Application/OrderService.cs", "src/New.cs", "src/Old.cs", "src/B.cs", "img.png"]);
  });

  it("parses hunks with and without counts", () => {
    expect(byPath.get("src/Shop.Application/OrderService.cs")?.hunks).toEqual([
      { oldStart: 21, oldLines: 1, newStart: 21, newLines: 2 },
      { oldStart: 40, oldLines: 0, newStart: 42, newLines: 3 },
    ]);
  });

  it("does not treat removed lines that look like headers as headers", () => {
    const f = byPath.get("src/Shop.Application/OrderService.cs")!;
    expect(f.status).toBe("modified");
    expect(f.hunks).toHaveLength(2);
  });

  it("detects added, deleted and renamed files", () => {
    expect(byPath.get("src/New.cs")?.status).toBe("added");
    expect(byPath.get("src/Old.cs")).toMatchObject({ status: "deleted", hunks: [{ oldStart: 1, oldLines: 7, newStart: 0, newLines: 0 }] });
    expect(byPath.get("src/B.cs")).toMatchObject({ status: "renamed", oldPath: "src/A.cs" });
  });

  it("keeps binary files with no hunks", () => {
    expect(byPath.get("img.png")?.hunks).toEqual([]);
  });

  it("handles empty input and CRLF", () => {
    expect(parseUnifiedDiff("")).toEqual([]);
    expect(parseUnifiedDiff(DIFF.replace(/\n/g, "\r\n")).map((f) => f.path)).toHaveLength(5);
  });
});

describe("helpers", () => {
  it("unquotes git C-style paths including UTF-8 octal escapes", () => {
    expect(unquotePath('"b/caf\\303\\251 \\"x\\".cs"')).toBe('b/café "x".cs');
    expect(unquotePath("b/plain.cs")).toBe("b/plain.cs");
  });

  it("merges change lists, later wins, sorted", () => {
    const merged = mergeChanges(
      [{ path: "b.cs", status: "modified", hunks: [] }],
      [{ path: "a.cs", status: "added", hunks: [] }, { path: "b.cs", status: "added", hunks: [] }],
    );
    expect(merged.map((f) => `${f.path}:${f.status}`)).toEqual(["a.cs:added", "b.cs:added"]);
  });

  it("counts lines", () => {
    expect(countLines("")).toBe(0);
    expect(countLines("a")).toBe(1);
    expect(countLines("a\nb\n")).toBe(2);
  });

  it("recognises C# files", () => {
    expect(isCSharpPath("src/X.cs")).toBe(true);
    expect(isCSharpPath("Pages/Index.razor")).toBe(true);
    expect(isCSharpPath("web/app.ts")).toBe(false);
  });
});
