/**
 * Types and runtime validation for the `change_impact` MCP tool (see CONTRACT.md).
 * This module has no `vscode` import so it can be unit tested and used by the webview.
 */

export const SCHEMA_VERSION = 1;

export type Scope = "working" | "staged" | "branch";

export type NodeKind =
  | "type"
  | "method"
  | "constructor"
  | "property"
  | "field"
  | "event"
  | "endpoint"
  | "handler"
  | "hostedService"
  | "entity"
  | "frontend"
  | "external";

export type EdgeKind =
  | "calls"
  | "implements"
  | "overrides"
  | "di_resolves"
  | "routes_to"
  | "handles"
  | "uses_entity"
  | "references_type"
  | "http_calls";

export type Confidence = "exact" | "high" | "medium";

export interface SourceLocation {
  path: string;
  line: number;
  endLine?: number;
}

export interface NodeChange {
  type: "added" | "modified" | "removed";
  linesAdded: number;
  linesRemoved: number;
  signatureChanged?: boolean;
}

export interface ImpactNode {
  id: string;
  kind: NodeKind;
  name: string;
  signature?: string;
  project?: string;
  location?: SourceLocation;
  change?: NodeChange;
  endpoint?: { method: string; route: string };
  distance?: number;
  tags?: string[];
}

export interface ImpactEdge {
  from: string;
  to: string;
  kind: EdgeKind;
  confidence?: Confidence;
  location?: { path: string; line: number };
}

export interface ChangeImpact {
  schemaVersion: 1;
  solutionRoot: string;
  scope: Scope;
  base?: { ref: string; commit: string };
  summary: { changedSymbols: number; affectedEntryPoints: number; entities: number };
  nodes: ImpactNode[];
  edges: ImpactEdge[];
  unmapped?: { path: string; reason: string }[];
  truncated?: boolean;
  truncationHint?: string;
  warnings?: string[];
}

export interface DiffHunk {
  oldStart: number;
  oldLines: number;
  newStart: number;
  newLines: number;
}

export interface FileChange {
  path: string;
  status: "added" | "modified" | "deleted" | "renamed";
  oldPath?: string;
  hunks: DiffHunk[];
}

export interface ChangeImpactArgs {
  scope?: Scope;
  base?: string;
  changes?: FileChange[];
  depth?: number;
  calleeDepth?: number;
  maxNodes?: number;
  includeTests?: boolean;
  format: "json";
}

export const ENTRY_POINT_KINDS: ReadonlySet<NodeKind> = new Set<NodeKind>(["endpoint", "handler", "hostedService", "frontend"]);

const NODE_KINDS: ReadonlySet<string> = new Set<NodeKind>([
  "type", "method", "constructor", "property", "field", "event",
  "endpoint", "handler", "hostedService", "entity", "frontend", "external",
]);
const EDGE_KINDS: ReadonlySet<string> = new Set<EdgeKind>([
  "calls", "implements", "overrides", "di_resolves", "routes_to",
  "handles", "uses_entity", "references_type", "http_calls",
]);
const SCOPES: ReadonlySet<string> = new Set<Scope>(["working", "staged", "branch"]);
const CHANGE_TYPES: ReadonlySet<string> = new Set(["added", "modified", "removed"]);
const CONFIDENCES: ReadonlySet<string> = new Set<Confidence>(["exact", "high", "medium"]);

export class ContractError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "ContractError";
  }
}

/** Thrown when the server speaks a newer schema than this extension understands. */
export class SchemaVersionError extends ContractError {
  constructor(public readonly version: unknown) {
    super(`change_impact schemaVersion ${String(version)} is not supported (expected ${SCHEMA_VERSION}); update the extension`);
    this.name = "SchemaVersionError";
  }
}

type Json = Record<string, unknown>;

function isObject(v: unknown): v is Json {
  return typeof v === "object" && v !== null && !Array.isArray(v);
}

function str(o: Json, key: string, where: string, optional = false): string | undefined {
  const v = o[key];
  if (v === undefined && optional) return undefined;
  if (typeof v !== "string") throw new ContractError(`${where}.${key} must be a string`);
  return v;
}

function int(o: Json, key: string, where: string, optional = false): number | undefined {
  const v = o[key];
  if (v === undefined && optional) return undefined;
  if (typeof v !== "number" || !Number.isFinite(v)) throw new ContractError(`${where}.${key} must be a number`);
  return v;
}

function parseLocation(v: unknown, where: string): SourceLocation | undefined {
  if (v === undefined) return undefined;
  if (!isObject(v)) throw new ContractError(`${where} must be an object`);
  const loc: SourceLocation = { path: str(v, "path", where)!, line: int(v, "line", where)! };
  const endLine = int(v, "endLine", where, true);
  if (endLine !== undefined) loc.endLine = endLine;
  return loc;
}

function parseNode(v: unknown, i: number): ImpactNode {
  const where = `nodes[${i}]`;
  if (!isObject(v)) throw new ContractError(`${where} must be an object`);
  const kind = str(v, "kind", where)!;
  // Unknown kinds from a newer server degrade to "external" instead of failing the whole view.
  const node: ImpactNode = {
    id: str(v, "id", where)!,
    kind: NODE_KINDS.has(kind) ? (kind as NodeKind) : "external",
    name: str(v, "name", where)!,
  };
  const signature = str(v, "signature", where, true);
  if (signature !== undefined) node.signature = signature;
  const project = str(v, "project", where, true);
  if (project !== undefined) node.project = project;
  const location = parseLocation(v.location, `${where}.location`);
  if (location) node.location = location;
  if (v.change !== undefined) {
    const c = v.change;
    if (!isObject(c)) throw new ContractError(`${where}.change must be an object`);
    const type = str(c, "type", `${where}.change`)!;
    if (!CHANGE_TYPES.has(type)) throw new ContractError(`${where}.change.type "${type}" is not valid`);
    node.change = {
      type: type as NodeChange["type"],
      linesAdded: int(c, "linesAdded", `${where}.change`, true) ?? 0,
      linesRemoved: int(c, "linesRemoved", `${where}.change`, true) ?? 0,
    };
    if (c.signatureChanged === true) node.change.signatureChanged = true;
  }
  if (v.endpoint !== undefined) {
    const e = v.endpoint;
    if (!isObject(e)) throw new ContractError(`${where}.endpoint must be an object`);
    node.endpoint = { method: str(e, "method", `${where}.endpoint`)!, route: str(e, "route", `${where}.endpoint`)! };
  }
  const distance = int(v, "distance", where, true);
  if (distance !== undefined) node.distance = distance;
  if (v.tags !== undefined) {
    if (!Array.isArray(v.tags) || !v.tags.every((t) => typeof t === "string")) {
      throw new ContractError(`${where}.tags must be an array of strings`);
    }
    node.tags = v.tags;
  }
  return node;
}

function parseEdge(v: unknown, i: number): ImpactEdge | undefined {
  const where = `edges[${i}]`;
  if (!isObject(v)) throw new ContractError(`${where} must be an object`);
  const kind = str(v, "kind", where)!;
  if (!EDGE_KINDS.has(kind)) return undefined; // newer edge kind: skip rather than fail
  const edge: ImpactEdge = { from: str(v, "from", where)!, to: str(v, "to", where)!, kind: kind as EdgeKind };
  const confidence = str(v, "confidence", where, true);
  if (confidence !== undefined) {
    if (!CONFIDENCES.has(confidence)) throw new ContractError(`${where}.confidence "${confidence}" is not valid`);
    edge.confidence = confidence as Confidence;
  }
  if (v.location !== undefined) {
    const loc = parseLocation(v.location, `${where}.location`)!;
    edge.location = { path: loc.path, line: loc.line };
  }
  return edge;
}

/**
 * Validates an untrusted `change_impact` payload and returns a normalised copy.
 * Dangling edges and duplicate nodes are dropped and reported in `warnings`
 * (rules 1 and 2 of the contract).
 */
export function parseChangeImpact(raw: unknown): ChangeImpact {
  if (!isObject(raw)) throw new ContractError("change_impact response must be a JSON object");
  if (raw.schemaVersion !== SCHEMA_VERSION) throw new SchemaVersionError(raw.schemaVersion);
  const scope = str(raw, "scope", "response")!;
  if (!SCOPES.has(scope)) throw new ContractError(`response.scope "${scope}" is not valid`);
  if (!Array.isArray(raw.nodes)) throw new ContractError("response.nodes must be an array");
  if (!Array.isArray(raw.edges)) throw new ContractError("response.edges must be an array");

  const warnings: string[] = Array.isArray(raw.warnings) ? raw.warnings.filter((w): w is string => typeof w === "string") : [];

  const nodes: ImpactNode[] = [];
  const ids = new Set<string>();
  raw.nodes.forEach((n, i) => {
    const node = parseNode(n, i);
    if (ids.has(node.id)) {
      warnings.push(`duplicate node ${node.id} ignored`);
      return;
    }
    ids.add(node.id);
    nodes.push(node);
  });

  const edges: ImpactEdge[] = [];
  let dangling = 0;
  raw.edges.forEach((e, i) => {
    const edge = parseEdge(e, i);
    if (!edge) return;
    if (!ids.has(edge.from) || !ids.has(edge.to)) {
      dangling++;
      return;
    }
    edges.push(edge);
  });
  if (dangling > 0) warnings.push(`${dangling} edge(s) referenced unknown nodes and were ignored`);

  const summaryRaw = isObject(raw.summary) ? raw.summary : {};
  const result: ChangeImpact = {
    schemaVersion: SCHEMA_VERSION,
    solutionRoot: str(raw, "solutionRoot", "response")!,
    scope: scope as Scope,
    summary: {
      changedSymbols: typeof summaryRaw.changedSymbols === "number" ? summaryRaw.changedSymbols : nodes.filter((n) => n.change).length,
      affectedEntryPoints:
        typeof summaryRaw.affectedEntryPoints === "number"
          ? summaryRaw.affectedEntryPoints
          : nodes.filter((n) => ENTRY_POINT_KINDS.has(n.kind)).length,
      entities: typeof summaryRaw.entities === "number" ? summaryRaw.entities : nodes.filter((n) => n.kind === "entity").length,
    },
    nodes,
    edges,
  };
  if (isObject(raw.base)) {
    result.base = { ref: str(raw.base, "ref", "response.base")!, commit: str(raw.base, "commit", "response.base")! };
  }
  if (Array.isArray(raw.unmapped)) {
    result.unmapped = raw.unmapped.filter(isObject).map((u, i) => ({
      path: str(u, "path", `unmapped[${i}]`)!,
      reason: str(u, "reason", `unmapped[${i}]`, true) ?? "",
    }));
  }
  if (raw.truncated === true) result.truncated = true;
  if (typeof raw.truncationHint === "string") result.truncationHint = raw.truncationHint;
  if (warnings.length > 0) result.warnings = warnings;
  return result;
}
