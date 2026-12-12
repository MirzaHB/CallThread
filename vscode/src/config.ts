import type { Scope } from "./contract";
import type { DataSource, ImpactSettings } from "./impactService";

/** Settings as read from the `callThread` configuration section. */
export interface RawSettings {
  get(key: string): unknown;
}

export interface ServerLaunch {
  command: string;
  args: string[];
  timeoutMs: number;
}

const SCOPES: readonly Scope[] = ["working", "staged", "branch"];
const SOURCES: readonly DataSource[] = ["auto", "server", "demo"];

function str(v: unknown): string | undefined {
  return typeof v === "string" ? v : undefined;
}

function clampInt(v: unknown, def: number, min: number, max: number): number {
  return typeof v === "number" && Number.isFinite(v) ? Math.min(max, Math.max(min, Math.round(v))) : def;
}

export function readImpactSettings(cfg: RawSettings): ImpactSettings {
  const scope = str(cfg.get("scope"));
  const source = str(cfg.get("dataSource"));
  return {
    scope: SCOPES.includes(scope as Scope) ? (scope as Scope) : "working",
    dataSource: SOURCES.includes(source as DataSource) ? (source as DataSource) : "auto",
    baseRef: (str(cfg.get("baseRef")) ?? "").trim(),
    depth: clampInt(cfg.get("depth"), 4, 1, 12),
    maxNodes: clampInt(cfg.get("maxNodes"), 200, 10, 2000),
    includeTests: cfg.get("includeTests") === true,
  };
}

/** Expands `${workspaceFolder}` and `${env:NAME}` in launch arguments. */
export function expandVariables(value: string, workspaceFolder: string, env: NodeJS.ProcessEnv = process.env): string {
  return value
    .replace(/\$\{workspaceFolder\}/g, workspaceFolder)
    .replace(/\$\{env:([A-Za-z_][A-Za-z0-9_]*)\}/g, (_m, name: string) => env[name] ?? "");
}

export function readServerLaunch(cfg: RawSettings, workspaceFolder: string): ServerLaunch {
  const command = (str(cfg.get("server.command")) ?? "").trim() || "dnx";
  const rawArgs = cfg.get("server.args");
  const args = Array.isArray(rawArgs)
    ? rawArgs.filter((a): a is string => typeof a === "string")
    : ["CallThread", "--yes", "--", "--solution", "${workspaceFolder}"];
  return {
    command: expandVariables(command, workspaceFolder),
    args: args.map((a) => expandVariables(a, workspaceFolder)),
    timeoutMs: clampInt(cfg.get("requestTimeoutSeconds"), 120, 5, 3600) * 1000,
  };
}

export const SCOPE_LABEL: Record<Scope, string> = {
  working: "Uncommitted changes",
  staged: "Staged changes",
  branch: "Branch vs base",
};
