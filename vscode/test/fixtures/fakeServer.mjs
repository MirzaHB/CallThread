// A stand-in CallThread MCP server for tests. Behaviour is chosen with FAKE_MODE:
//   impact (default)  change_impact returns the sample fixture as structured content
//   text              change_impact returns the fixture as JSON text only
//   error             change_impact returns isError
//   old               the server has no change_impact tool (pre-M4)
//   crash             exits before the handshake
import { readFileSync } from "node:fs";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { z } from "zod";

const mode = process.env.FAKE_MODE ?? "impact";
if (mode === "crash") {
  process.stderr.write("fatal: could not load solution\n");
  process.exit(3);
}

const fixture = JSON.parse(readFileSync(new URL("../../fixtures/sample-impact.json", import.meta.url), "utf8"));
const server = new McpServer({ name: "fake-callthread", version: "0.0.1" });

server.registerTool("workspace_status", { description: "status" }, async () => ({ content: [{ type: "text", text: "ready" }] }));

if (mode !== "old") {
  server.registerTool(
    "change_impact",
    {
      description: "impact",
      inputSchema: {
        scope: z.enum(["working", "staged", "branch"]).optional(),
        base: z.string().optional(),
        changes: z.array(z.any()).optional(),
        depth: z.number().optional(),
        calleeDepth: z.number().optional(),
        maxNodes: z.number().optional(),
        includeTests: z.boolean().optional(),
        format: z.enum(["json", "text"]).optional(),
      },
    },
    async (args) => {
      process.stderr.write(`change_impact ${JSON.stringify({ scope: args.scope, files: args.changes?.length ?? 0 })}\n`);
      if (mode === "error") return { isError: true, content: [{ type: "text", text: "workspace failed to load: restore packages" }] };
      const payload = { ...fixture, scope: args.scope ?? "working" };
      const text = JSON.stringify(payload);
      return mode === "text" ? { content: [{ type: "text", text }] } : { content: [{ type: "text", text }], structuredContent: payload };
    },
  );
}

await server.connect(new StdioServerTransport());
