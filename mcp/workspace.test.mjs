import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { tmpdir } from "node:os";
import { resolve } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";

test("MCP 从其他目录启动仍只报告本项目", async () => {
  const root = fileURLToPath(new URL("../", import.meta.url));
  const client = new Client({ name: "workspace-check", version: "1.0.0" });
  const transport = new StdioClientTransport({
    command: process.execPath, args: [fileURLToPath(new URL("./server.mjs", import.meta.url))],
    cwd: tmpdir()
  });
  try {
    await client.connect(transport);
    const { tools } = await client.listTools();
    assert.deepEqual(tools.map(tool => tool.name), ["workspace_status"]);
    const result = await client.callTool({ name: "workspace_status", arguments: {} });
    assert.ok(!result.isError);
    const status = JSON.parse(result.content[0].text);
    assert.equal(status.id, "bettergi-modular");
    assert.equal(resolve(status.root), resolve(root));
    const head = execFileSync("git", ["-C", root, "rev-parse", "HEAD"], { encoding: "utf8" }).trim();
    assert.equal(status.commit, head);
    execFileSync("git", ["-C", root, "merge-base", "--is-ancestor", status.upstreamCommit, head]);
  } finally {
    await client.close();
  }
});
