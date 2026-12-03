import { execFileSync } from "node:child_process";
import { readFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";

const root = fileURLToPath(new URL("../", import.meta.url));
const workspace = JSON.parse(await readFile(new URL("../workspace.json", import.meta.url), "utf8"));
const server = new McpServer({ name: "bettergi-modular", version: "0.1.0" });

server.registerTool("workspace_status", {
  description: "读取本服务所属新版项目的目录、开发方向、原版基线及当前 Git 提交。",
  inputSchema: {},
  annotations: { readOnlyHint: true }
}, async () => {
  const commit = execFileSync("git", ["-C", root, "rev-parse", "HEAD"], {
    encoding: "utf8", windowsHide: true
  }).trim();
  return { content: [{ type: "text", text: JSON.stringify({ ...workspace, root, commit }) }] };
});

await server.connect(new StdioServerTransport());
