import { describe, expect, it } from "vitest";
import { expandVariables, readImpactSettings, readServerLaunch } from "../src/config";

const cfg = (values: Record<string, unknown>) => ({ get: (k: string) => values[k] });

describe("config", () => {
  it("uses defaults for missing or invalid values", () => {
    expect(readImpactSettings(cfg({ scope: "bogus", depth: 99, maxNodes: "x" }))).toEqual({
      scope: "working",
      dataSource: "auto",
      baseRef: "",
      depth: 12,
      maxNodes: 200,
      includeTests: false,
    });
  });

  it("expands variables in the launch command", () => {
    const launch = readServerLaunch(cfg({ "server.args": ["--solution", "${workspaceFolder}/App.sln", "${env:HOME_X}"] }), "/w");
    expect(launch).toEqual({ command: "dnx", args: ["--solution", "/w/App.sln", ""], timeoutMs: 120000 });
  });

  it("defaults to dnx CallThread for the workspace", () => {
    expect(readServerLaunch(cfg({}), "/w").args).toEqual(["CallThread", "--yes", "--", "--solution", "/w"]);
  });

  it("expands env vars", () => {
    expect(expandVariables("${env:FOO}/x", "/w", { FOO: "bar" })).toBe("bar/x");
  });
});
