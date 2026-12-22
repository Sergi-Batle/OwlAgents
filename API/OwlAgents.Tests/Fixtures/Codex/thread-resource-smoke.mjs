// Standalone, isolated Codex protocol smoke. Starts no model turns and touches no running API.
import { spawn, execFile } from 'node:child_process';
import { mkdtemp, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import readline from 'node:readline';
import { promisify } from 'node:util';

if (process.argv.includes('--mcp')) {
  const input = readline.createInterface({ input: process.stdin });
  input.on('line', line => {
    const request = JSON.parse(line);
    if (!('id' in request)) return;
    const result = request.method === 'initialize'
      ? { protocolVersion: request.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'owl-lifecycle-fixture', version: '1' } }
      : request.method === 'tools/list' ? { tools: [] } : {};
    process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: request.id, result }) + '\n');
  });
  input.on('close', () => process.exit(0));
} else {
  await smoke();
}

async function smoke() {
  const codex = process.argv[2];
  if (!codex) throw new Error('Usage: node thread-resource-smoke.mjs <absolute-codex.exe-path>');
  const execute = promisify(execFile);
  const directory = await mkdtemp(path.join(tmpdir(), 'owl-codex-thread-resources-'));
  const fixture = fileURLToPath(import.meta.url);
  let config = `thread_unload_delay_secs = 0\n`;
  for (let index = 0; index < 4; index++) {
    config += `\n[mcp_servers.fixture${index}]\ncommand = ${JSON.stringify(process.execPath)}\nargs = [${JSON.stringify(fixture)}, "--mcp"]\n`;
  }
  await writeFile(path.join(directory, 'config.toml'), config);
  const server = spawn(codex, ['app-server', '--listen', 'stdio://', '-c', 'thread_unload_delay_secs=0'], {
    cwd: directory, env: { ...process.env, CODEX_HOME: directory }, windowsHide: true,
    stdio: ['pipe', 'pipe', 'pipe']
  });
  const exited = new Promise(resolve => server.once('exit', resolve));
  let nextId = 0;
  const pending = new Map();
  const ready = new Map();
  const closed = new Set();
  let failed = null;
  const samples = [];
  // Stderr is consumed to avoid pipe backpressure; no private runtime output is returned.
  server.stderr.on('data', () => {});
  server.on('error', error => { failed = error; });
  server.on('exit', code => { failed ??= new Error(`Isolated Codex exited: ${code}`); });
  const lines = readline.createInterface({ input: server.stdout });
  lines.on('line', line => {
    const message = JSON.parse(line);
    if ('id' in message && !message.method) {
      const request = pending.get(message.id);
      if (!request) return;
      pending.delete(message.id);
      if (message.error) request.reject(new Error(JSON.stringify(message.error)));
      else request.resolve(message.result);
    } else if (message.method === 'thread/closed') {
      closed.add(message.params.threadId);
    } else if (message.method === 'mcpServer/startupStatus/updated') {
      const { threadId, name, status } = message.params;
      if (status === 'ready' && name.startsWith('fixture')) {
        if (!ready.has(threadId)) ready.set(threadId, new Set());
        ready.get(threadId).add(name);
      }
    }
  });
  const request = (method, params = {}) => new Promise((resolve, reject) => {
    const id = ++nextId;
    const timer = setTimeout(() => { pending.delete(id); reject(new Error(`Timed out: ${method}`)); }, 25000);
    pending.set(id, { resolve: value => { clearTimeout(timer); resolve(value); }, reject: error => { clearTimeout(timer); reject(error); } });
    server.stdin.write(JSON.stringify({ id, method, params }) + '\n');
  });
  async function until(condition, description) {
    const deadline = Date.now() + 25000;
    while (!condition()) {
      if (failed) throw failed;
      if (Date.now() > deadline) throw new Error(`Timed out: ${description}; MCP ready counts=${JSON.stringify([...ready.values()].map(set => set.size))}`);
      await new Promise(resolve => setTimeout(resolve, 50));
    }
  }
  async function descendants() {
    const { stdout } = await execute('powershell.exe', ['-NoProfile', '-Command', 'Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId | ConvertTo-Json -Compress'], { windowsHide: true, maxBuffer: 2 * 1024 * 1024 });
    const rows = JSON.parse(stdout);
    const found = new Set([server.pid]);
    let previous;
    do {
      previous = found.size;
      for (const row of rows) if (found.has(row.ParentProcessId)) found.add(row.ProcessId);
    } while (found.size !== previous);
    return found.size - 1;
  }
  const start = async () => {
    const { thread } = await request('thread/start', { cwd: directory, approvalPolicy: 'never', sandbox: 'read-only' });
    await until(() => ready.get(thread.id)?.size === 4, 'four fixture MCPs ready');
    // A newly started empty thread has no rollout yet. Persist fixture input without generation.
    await request('thread/inject_items', { threadId: thread.id, items: [
      { type: 'message', role: 'user', content: [{ type: 'input_text', text: 'Offline lifecycle fixture; no generation requested.' }] }
    ] });
    return thread.id;
  };
  const release = async threadId => {
    await request('thread/unsubscribe', { threadId });
    await until(() => closed.has(threadId), 'thread/closed');
    const { data } = await request('thread/loaded/list');
    if (data.includes(threadId)) throw new Error('Released thread is still loaded');
  };
  try {
    const { stdout: version } = await execute(codex, ['--version'], { windowsHide: true });
    await request('initialize', { clientInfo: { name: 'owl-resource-smoke', version: '1.0' }, capabilities: { experimentalApi: true } });
    server.stdin.write(JSON.stringify({ method: 'initialized', params: {} }) + '\n');
    const held = await start();
    const baseline = await descendants();
    let persisted;
    for (let batch = 0; batch < 4; batch++) {
      const threads = [];
      for (let member = 0; member < 3; member++) threads.push(await start());
      persisted ??= threads[0];
      const peak = await descendants();
      for (const threadId of threads) await release(threadId);
      const after = await descendants();
      const { data } = await request('thread/loaded/list');
      if (data.length !== 1 || data[0] !== held) throw new Error('Sibling thread was unloaded');
      if (after > baseline + 1) throw new Error(`Processes accumulated: baseline=${baseline}, after=${after}`);
      samples.push({ batch: batch + 1, peak, after });
    }
    ready.delete(persisted);
    closed.delete(persisted);
    const resumed = await request('thread/resume', { threadId: persisted });
    if (resumed.thread.id !== persisted) throw new Error('Resume changed the persisted thread');
    await until(() => ready.get(persisted)?.size === 4, 'resumed MCPs ready');
    await release(persisted);
    await release(held);
    console.log(JSON.stringify({ pass: true, version: version.trim(), modelTurns: 0, baseline, samples, finalDescendants: await descendants(), persistedThreadResumed: true }));
  } finally {
    lines.close();
    // Only the child created above and its verified live tree belong to this smoke.
    if (server.exitCode === null && server.pid) {
      try { await execute('taskkill.exe', ['/PID', String(server.pid), '/T', '/F'], { windowsHide: true }); } catch {}
    }
    server.stdin.end();
    await Promise.race([exited, new Promise(resolve => setTimeout(resolve, 5000))]);
    const target = path.resolve(directory);
    if (path.dirname(target) !== path.resolve(tmpdir()) || !path.basename(target).startsWith('owl-codex-thread-resources-'))
      throw new Error('Refusing to remove an unexpected temporary directory');
    try { await rm(target, { recursive: true, force: true, maxRetries: 8, retryDelay: 250 }); }
    catch (error) { console.error(`Isolated fixture cleanup pending: ${error.code}, ${target}`); }
  }
}
