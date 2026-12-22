import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, realpath, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, dirname, basename, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { createInterface } from "node:readline";

// Manual protocol check against an installed Pi CLI, isolated from user sessions/settings.
// node PiBusyPromptSmoke.mjs <absolute path to pi-coding-agent/dist/cli.js>
const cli = process.argv[2];
assert.ok(cli, "Pass the installed Pi CLI's dist/cli.js path.");
const fixture = resolve(dirname(fileURLToPath(import.meta.url)), "Fixtures/PiBusyPromptProvider.ts");
const temporary = await mkdtemp(join(tmpdir(), "owl-pi-busy-smoke-"));
const child = spawn(process.execPath, [cli, "--mode", "rpc", "--provider", "owl-busy-smoke",
  "--model", "deterministic", "--no-session", "--no-extensions", "--no-skills",
  "--no-prompt-templates", "--no-tools", "--extension", fixture], {
  cwd: temporary, env: { ...process.env, PI_CODING_AGENT_DIR: temporary },
  stdio: ["pipe", "pipe", "pipe"], windowsHide: true,
});
const events = [];
const pending = new Map();
const readers = createInterface({ input: child.stdout });
let stderr = "";
child.stderr.on("data", chunk => { stderr = (stderr + chunk).slice(-2000); });
readers.on("line", line => {
  try {
    const event = JSON.parse(line);
    events.push(event);
    if (event.type === "response" && pending.has(event.id)) pending.get(event.id)(event);
  } catch { /* Ignore non-RPC diagnostics; a missing response still fails with a timeout. */ }
});
let ordinal = 0;
const send = command => new Promise((resolveResponse, reject) => {
  const id = `smoke-${++ordinal}`;
  const timer = setTimeout(() => {
    pending.delete(id);
    reject(new Error(`RPC timeout: ${command.type}; ${stderr}`));
  }, 10000);
  pending.set(id, event => {
    clearTimeout(timer);
    pending.delete(id);
    resolveResponse(event);
  });
  child.stdin.write(JSON.stringify({ ...command, id }) + "\n");
});
const waitFor = async predicate => {
  const deadline = Date.now() + 10000;
  while (!predicate()) {
    assert.ok(Date.now() < deadline, `Event timeout; ${stderr}`);
    await new Promise(resolveWait => setTimeout(resolveWait, 10));
  }
};
try {
  const state = await send({ type: "get_state" });
  assert.equal(state.success, true);
  assert.equal(state.data.model.provider, "owl-busy-smoke");
  const first = send({ type: "prompt", message: "first" });
  await waitFor(() => events.some(event => event.type === "message_start" && event.message?.role === "assistant"));
  const busy = await send({ type: "get_state" });
  assert.equal(busy.data.isStreaming, true);
  const rejected = await send({ type: "prompt", message: "must-not-arrive" });
  assert.equal(rejected.success, false);
  assert.match(rejected.error, /already processing/i);
  // This is the prompt shape OwlAgents sends even when its persisted status is stale.
  const queued = await send({ type: "prompt", message: "follow-up", streamingBehavior: "followUp" });
  assert.equal(queued.success, true);
  assert.equal((await first).success, true);
  await waitFor(() => events.some(event => event.type === "agent_settled"));
  const messages = await send({ type: "get_messages" });
  const userText = messages.data.messages.filter(message => message.role === "user")
    .map(message => typeof message.content === "string" ? message.content
      : message.content.filter(block => block.type === "text").map(block => block.text).join(""));
  assert.deepEqual(userText, ["first", "follow-up"]);
  const replies = messages.data.messages.filter(message => message.role === "assistant")
    .flatMap(message => message.content.filter(block => block.type === "text").map(block => block.text));
  assert.deepEqual(replies, ["accepted:first", "accepted:follow-up"]);
  assert.equal((await send({ type: "get_state" })).data.isStreaming, false);
  console.log("PASS: real Pi busy prompt rejected; followUp accepted and delivered exactly once; both replies reached settlement.");
} finally {
  readers.close();
  const exit = new Promise(resolveExit => child.once("exit", resolveExit));
  child.stdin.end();
  child.kill();
  if (child.exitCode === null) await exit;
  const cleanupTarget = await realpath(temporary);
  assert.equal(dirname(cleanupTarget), await realpath(tmpdir()));
  assert.ok(basename(cleanupTarget).startsWith("owl-pi-busy-smoke-"));
  await rm(cleanupTarget, { recursive: true, force: true });
}
