#!/usr/bin/env node
/**
 * ChatACP workers MCP (stdio NDJSON JSON-RPC).
 *
 * Single tool: workers (multi-mode via `mode`).
 * Forwards to extension-host loopback HTTP bridge:
 *   CHATACP_WORKERS_URL + CHATACP_WORKERS_TOKEN
 *
 * Env:
 *   CHATACP_WORKERS_URL   — e.g. http://127.0.0.1:PORT
 *   CHATACP_WORKERS_TOKEN — bearer token
 *   CHATACP_WORKERS_CALLER — primary | worker
 *   CHATACP_WORKERS_ID    — worker's own id (idle-only gate; empty for primary)
 *   CHATACP_WORKERS_TOOL  — tool name override (default workers)
 */
import * as http from 'node:http';
import * as https from 'node:https';
import * as readline from 'node:readline';

const BASE = (process.env.CHATACP_WORKERS_URL || '').replace(/\/$/, '');
const TOKEN = process.env.CHATACP_WORKERS_TOKEN || '';
const CALLER = process.env.CHATACP_WORKERS_CALLER === 'worker' ? 'worker' : 'primary';
const TOOL_NAME = (process.env.CHATACP_WORKERS_TOOL || 'workers').trim() || 'workers';
/** Host-injected self id (worker sessions only). Forwarded as X-ChatACP-Worker-Id. */
const WORKER_ID = (process.env.CHATACP_WORKERS_ID || '').trim();

function log(...args) {
  console.error('[workers-mcp]', ...args);
}

function send(msg) {
  process.stdout.write(JSON.stringify(msg) + '\n');
}

function textResult(obj) {
  const text = typeof obj === 'string' ? obj : JSON.stringify(obj, null, 2);
  const clipped = text.length > 120000 ? text.slice(0, 120000) + '\n…(truncated)' : text;
  return { content: [{ type: 'text', text: clipped }] };
}

/**
 * run_workflow wait:false (async): the bridge only needs to validate + START
 * the run — a short startup-margin HTTP timeout, not an execution budget.
 */
const RUN_WORKFLOW_STARTUP_MS = 20000;
/** Mirror of the WorkflowService runByPresetOrId immediate/timeout hint. */
const RUN_WORKFLOW_TIMED_OUT_HINT =
  'run 已在后台继续；完成后会注入 Primary（若 notifyMode=primary），或用 mode=wait + workflowId 查询终态';

function resolveHttpTimeoutMs(args) {
  // Fire-and-forget / read modes: short. send wait / mode=wait: cover timeoutMs + slack.
  const mode = String(args?.mode || '');
  const notifyMode = args?.notifyMode;
  const asyncNotify =
    ['send', 'wait'].includes(mode) &&
    (args?.notifyPrimaryOnComplete === true ||
      (notifyMode !== undefined && notifyMode !== 'none'));
  if (mode === 'run_workflow') {
    // wait:true → cover timeoutMs + slack (the caller blocks for the run end /
    // tool timeout). wait:false → short startup margin: the run continues in
    // the background and the bridge replies once it has started.
    if (args?.wait === true) {
      const t =
        typeof args.timeoutMs === 'number' && Number.isFinite(args.timeoutMs)
          ? Math.floor(args.timeoutMs)
          : 300000;
      return Math.min(930000, Math.max(30000, t + 30000));
    }
    return RUN_WORKFLOW_STARTUP_MS;
  }
  const blockingWait =
    (mode === 'send' && args?.wait !== false && !asyncNotify) ||
    (mode === 'wait' && !asyncNotify);
  if (blockingWait) {
    const t =
      typeof args.timeoutMs === 'number' && Number.isFinite(args.timeoutMs)
        ? Math.floor(args.timeoutMs)
        : 300000;
    return Math.min(930000, Math.max(30000, t + 30000));
  }
  return 120000;
}

function postTool(args) {
  return new Promise((resolve, reject) => {
    // 单次 settle：timeout 里 req.destroy() 会同步/随后触发 'error'，若不守卫
    // 会先 reject 掉已经 resolve 的成功体（run_workflow 超时）→ JSON-RPC Error。
    // 谁先到谁赢；之后的事件一律忽略。
    let settled = false;
    const onceResolve = (v) => { if (settled) return; settled = true; resolve(v); };
    const onceReject = (e) => { if (settled) return; settled = true; reject(e); };
    if (!BASE || !TOKEN) {
      onceResolve({
        ok: false,
        mode: args?.mode || 'unknown',
        error: {
          code: 'BRIDGE_UNAVAILABLE',
          message:
            'CHATACP_WORKERS_URL/TOKEN not set. Enable workers in agents.json and restart ChatACP.',
        },
      });
      return;
    }
    const url = new URL(BASE + '/tool');
    // Security: never trust agent-supplied callerRole / callerWorkerId /
    // callerChannel — always env CALLER (+ WORKER_ID). Bridge re-validates via
    // X-ChatACP-Caller / X-ChatACP-Worker-Id and injects callerChannel itself.
    const {
      callerRole: _spoof,
      callerWorkerId: _spoofWorkerId,
      callerChannel: _spoofChannel,
      ...rest
    } = args || {};
    const body = JSON.stringify({ ...rest, callerRole: CALLER });
    const lib = url.protocol === 'https:' ? https : http;
    const reqTimeout = resolveHttpTimeoutMs(args);
    const req = lib.request(
      {
        hostname: url.hostname,
        port: url.port,
        path: url.pathname,
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'Content-Length': Buffer.byteLength(body),
          Authorization: `Bearer ${TOKEN}`,
          'X-ChatACP-Caller': CALLER,
          ...(WORKER_ID ? { 'X-ChatACP-Worker-Id': WORKER_ID } : {}),
        },
        timeout: reqTimeout,
      },
      (res) => {
        const chunks = [];
        res.on('data', (c) => chunks.push(c));
        res.on('end', () => {
          const raw = Buffer.concat(chunks).toString('utf8');
          try {
            onceResolve(JSON.parse(raw));
          } catch {
            onceReject(new Error(`bad bridge response: ${raw.slice(0, 200)}`));
          }
        });
      },
    );
    req.on('error', (err) => onceReject(err));
    req.on('timeout', () => {
      const isRunWorkflow = String(args?.mode || '') === 'run_workflow';
      // 先 resolve 再 destroy：run_workflow 超时给出「仍在跑」的成功体（不破坏
      // 掉已发出的成功）；随后 destroy 触发的 'error' / 迟到的 'end' 被 once 忽略。
      if (isRunWorkflow) {
        onceResolve({
          ok: true,
          mode: 'run_workflow',
          data: {
            status: 'running',
            timedOut: true,
            hint: RUN_WORKFLOW_TIMED_OUT_HINT,
            ...(typeof args?.workflowId === 'string' ? { workflowId: args.workflowId } : {}),
            ...(typeof args?.name === 'string' ? { name: args.name } : {}),
          },
        });
      } else {
        onceReject(new Error(`workers bridge timeout after ${reqTimeout}ms`));
      }
      req.destroy();
    });
    req.write(body);
    req.end();
  });
}

const TOOL_SCHEMA = {
  name: TOOL_NAME,
  description:
    'Inspect/manage ChatACP background worker agents (never the sidebar primary chat). ' +
    'Modes: list | wait | sessions | send | stop | set_model | run_workflow. ' +
    'Prefer send wait:true. After timedOut use mode=wait once. ' +
    'status/messages/output/create removed (no poll; spawn only from Workers panel). ' +
    'list DEFAULT: workers + enabled; includeCatalog:true for catalog (includes ' +
    'slim workflowPresets {id,name,builtin,scriptFile,storage} — the reuse directory of ' +
    'builtin + library scripts; plus workflows = the current panel editor only, 0-1 items. ' +
    'To run a saved script use scriptFile or presetId (well-known workflows), not workflows). ' +
    'run_workflow (primary-only, blockers: enabled=false / worker caller → FORBIDDEN_MODE): ' +
    'run a workflow by workflowId (existing panel slot, highest priority), scriptFile ' +
    '(library script ref: stem, name.rhai, workspace:stem, global:stem — runs the on-disk .rhai without rewriting it), ' +
    'inline script (creates a slot from Rhai script text and auto-saves to library; then runs), ' +
    'or presetId (builtin or library stem after migration) with an input text; ' +
    'Priority: workflowId > scriptFile > script > presetId. Passing both script and scriptFile → WORKFLOW_VALIDATION. ' +
    'MCP Primary defaults wait:false + notifyMode:primary (async; after completion ' +
      'the host injects into Primary); HTTP defaults wait:true. Explicit wait:true blocks until run ' +
      'end or tool-level timeoutMs (clamp 5s–15min). wait:false returns the running snapshot as soon as ' +
      'the run has started (never waits for it to finish) — with a hint. On wait:true timeout (HTTP ' +
      'reroutes via a short-run bridge), or HTTP transport timeout for run_workflow, the tool resolves ' +
      'OK with status running + timedOut + hint instead of erroring, and the run continues in the ' +
      'background. notifyMode:"primary"/' +
    'notifyPrimaryOnComplete:true force async (returns a running snapshot; the host injects ' +
    '"[workflow <name>] <status> · report:<path>" on completion) and are MCP-primary-only (HTTP → ' +
    'NOTIFY_MCP_ONLY); notifyMode:"next" is rejected with NOTIFY_NEXT_UNSUPPORTED (workflow nodes ' +
    'self-chain inside the engine). ' +
    'MCP primary sends default to notifyMode:"primary" (async; the result ' +
    'path + metadata are injected on completion). notifyMode:"next" forwards ' +
    'the completed turn along the chain designer→developer→reviewer→primary ' +
    '(reuse-only; busy/missing hops fall back to a Primary injection annotated ' +
    'nextHop/nextHopError); "none" disables completion notify. ' +
    'HTTP rejects all non-"none" notify modes and keeps the blocking wait.',
  inputSchema: {
    type: 'object',
    properties: {
      mode: {
        type: 'string',
        description: 'list | wait | sessions | send | stop | set_model | run_workflow',
      },
      workflowId: {
        type: 'string',
        description:
          'mode=run_workflow: existing panel workflow slot id (takes precedence over scriptFile/script/presetId). ' +
          'A running workflow rejects a second run on the same workflowId (WORKFLOW_BUSY). ' +
            'mode=wait / mode=stop: addresses the workflow run (wait returns run snapshot; stop cancels current step).',
      },
      scriptFile: {
        type: 'string',
        description:
          'mode=run_workflow: library script ref (stem, name.rhai, workspace:stem, global:stem). ' +
          'Runs the on-disk .rhai without rewriting it. ' +
          'Priority: workflowId > scriptFile > script > presetId. ' +
          'Path separators / .. / absolute paths are rejected (WORKFLOW_VALIDATION). ' +
          'Passing both script and scriptFile → WORKFLOW_VALIDATION.',
      },
      presetId: {
        type: 'string',
        description:
          'mode=run_workflow: builtin or user preset id (loaded into a new slot first). ' +
          'Also resolves to a library file stem after user presets were migrated off agents.json. ' +
          'List via mode=list includeCatalog:true → workflowPresets.',
      },
      script: {
        type: 'string',
        description:
          'mode=run_workflow: inline Rhai script — creates a workflow slot from this script text then runs it. ' +
          'Priority: workflowId > script > presetId. The script must start with `let meta = #{ name, description };`. ' +
          'Up to 256KiB (WORKFLOW_TOO_LARGE). Validation failure → WORKFLOW_VALIDATION.',
      },
      name: {
        type: 'string',
        description:
          'mode=run_workflow with script: optional display name for the slot (defaults to meta.name from the script).',
      },
      input: {
        type: 'string',
        description: 'mode=run_workflow: run input text (received by entry / input nodes).',
      },
      workerId: { type: 'string' },
      sessionId: { type: 'string' },
      localId: { type: 'string' },
      agentName: {
        type: 'string',
        description: 'Agent preset name (list includeCatalog:true → availableAgents)',
      },
      duty: {
        type: 'string',
        description:
          'designer | developer | reviewer | designer+reviewer (merged design+review, read-only, notify fixed Primary). Only developer can write.',
      },
      modelId: {
        type: 'string',
        description: 'Model id for set_model (from wait.availableModels after spawn)',
      },
      label: { type: 'string' },
      cwd: { type: 'string' },
      text: { type: 'string' },
      force: { type: 'boolean' },
      wait: {
        type: 'boolean',
        description:
          'mode=send: wait for turn completion (default true). false = async. After timeout use mode=wait. ' +
            'mode=run_workflow: MCP Primary default false (async + notify primary, returns the running snapshot once started); ' +
            'HTTP default true; explicit true blocks to run end / tool timeoutMs.',
      },
      notifyMode: {
        type: 'string',
        enum: ['primary', 'next', 'none'],
        description:
          'MCP primary only, mode=send / mode=wait / mode=run_workflow. primary: register an async completion callback that ' +
          'injects a Primary follow-up on worker turn end (mode=send forces async delivery; mode=wait registers ' +
          "against an already-busy worker and returns immediately; an idle worker returns the normal wait snapshot " +
          'with notifyRegistered:false; mode=run_workflow returns a running snapshot and the host injects ' +
          '"[workflow <name>] <status> · report:<path>" on completion). next: on success the completed turn is forwarded as a new worker turn to the ' +
          'next chain duty (designer→developer→reviewer→primary); the chain only advances on ok:true — failures/stop ' +
          'inject Primary with chainAborted. Hop targets reuse existing idle workers only; a busy/missing hop falls ' +
          'back to a Primary injection annotated nextHop + nextHopError (result never dropped). Combined with ' +
          'notifyPrimaryOnComplete inconsistently → NOTIFY_MODE_CONFLICT. Merged designer+reviewer duty rejects ' +
          'next with NOTIFY_NEXT_UNSUPPORTED; run_workflow always rejects next with NOTIFY_NEXT_UNSUPPORTED ' +
          '(the workflow engine awaits its own node chain). Idempotent — repeats return alreadyRegistered:true. HTTP rejects ' +
          '(NOTIFY_MCP_ONLY). End your turn; do not poll. Legacy alias: notifyPrimaryOnComplete (true→primary, false→none).',
      },
      notifyPrimaryOnComplete: {
        type: 'boolean',
        description:
          'Legacy boolean alias of notifyMode: true → primary, false → none. ' +
          'MCP primary only, mode=send or mode=wait: register an async completion callback that ' +
          'injects a Primary follow-up on worker turn end. mode=send forces async delivery; ' +
          "mode=wait registers against an already-busy worker and returns immediately; an idle worker " +
          "returns the normal wait snapshot with notifyRegistered:false instead (nothing running to attach to). " +
          'Idempotent — repeats return alreadyRegistered:true. Providing both this and notifyMode ' +
          'inconsistently fails with NOTIFY_MODE_CONFLICT. HTTP rejects (NOTIFY_MCP_ONLY). ' +
          'End your turn; do not poll.',
      },
      timeoutMs: {
        type: 'number',
        description:
          'mode=send / mode=wait / mode=run_workflow timeout ms (default 300000, max 900000). ' +
            'run_workflow wait:true timeout returns timedOut:true + hint and the run continues; ' +
            'wait:false uses a short startup margin instead.',
      },
      limit: {
        type: 'number',
        description: 'mode=wait: max messages in transcript',
      },
      includeCatalog: {
        type: 'boolean',
        description:
          'mode=list: include availableAgents/duties/defaultDuty/workflowPresets/workflows/hint (default false)',
      },
      includeMessages: {
        type: 'boolean',
        description:
          'mode=send / mode=wait: include the full transcript in the result. ' +
          'Default: omitted when the worker export file exists (result carries exportPath; ' +
          'read the file for the full transcript); true forces inclusion.',
      },
      includeThoughts: {
        type: 'boolean',
        description: 'Include thought/reasoning messages. Default false.',
      },
    },
    required: ['mode'],
  },
};

async function handleRequest(msg) {
  const id = msg.id;
  const method = msg.method;
  try {
    if (method === 'initialize') {
      send({
        jsonrpc: '2.0',
        id,
        result: {
          protocolVersion: msg.params?.protocolVersion ?? '2024-11-05',
          capabilities: { tools: {} },
          serverInfo: { name: 'chatacp-workers', version: '1.2.0' },
        },
      });
      return;
    }
    if (method === 'notifications/initialized' || method === 'initialized') {
      return;
    }
    if (method === 'tools/list') {
      send({ jsonrpc: '2.0', id, result: { tools: [TOOL_SCHEMA] } });
      return;
    }
    if (method === 'tools/call') {
      const name = msg.params?.name;
      const args = msg.params?.arguments || {};
      if (name !== TOOL_NAME) {
        send({
          jsonrpc: '2.0',
          id,
          error: { code: -32601, message: `Unknown tool: ${name}` },
        });
        return;
      }
      const result = await postTool(args);
      send({ jsonrpc: '2.0', id, result: textResult(result) });
      return;
    }
    if (method === 'ping') {
      send({ jsonrpc: '2.0', id, result: {} });
      return;
    }
    send({
      jsonrpc: '2.0',
      id,
      error: { code: -32601, message: `Method not found: ${method}` },
    });
  } catch (err) {
    log('error', err);
    if (id !== undefined) {
      send({
        jsonrpc: '2.0',
        id,
        error: { code: -32000, message: err?.message ?? String(err) },
      });
    }
  }
}

/**
 * CLI direct-call mode — fallback when the workers MCP tool is NOT injected.
 *
 *   node media/mcp/workers-mcp.mjs --list-tools
 *   node media/mcp/workers-mcp.mjs --call '{"name":"workers","arguments":{"mode":"list"}}'
 *   node media/mcp/workers-mcp.mjs --call '{"name":"workers","arguments":{"mode":"send","workerId":"<id>","text":"...","wait":false}}'
 *
 * Runs ONE tool call and exits (no MCP client needed). Pure forwarder: requires
 * CHATACP_WORKERS_URL + CHATACP_WORKERS_TOKEN (extension-host bridge); caller is
 * CHATACP_WORKERS_CALLER (default primary).
 */
const ARGV = process.argv.slice(2);
if (ARGV.includes('--list-tools')) {
  process.stdout.write(`${TOOL_NAME}: ${TOOL_SCHEMA.description.split('\n')[0]}\n`);
  process.exit(0);
}
const callIdx = ARGV.indexOf('--call');
if (callIdx !== -1) {
  const raw = ARGV[callIdx + 1];
  let req;
  try {
    req = raw ? JSON.parse(raw) : null;
  } catch (e) {
    console.error('[workers-mcp] --call payload must be valid JSON: ' + e.message);
    console.error(
      "usage: node media/mcp/workers-mcp.mjs --call '{\"name\":\"workers\",\"arguments\":{\"mode\":\"list\"}}'",
    );
    process.exit(2);
  }
  if (!req || typeof req.name !== 'string') {
    console.error('[workers-mcp] --call requires {"name":"<tool>","arguments":{...}}');
    process.exit(2);
  }
  try {
    const result = await postTool(req.arguments ?? req.args ?? {});
    const text = typeof result === 'string' ? result : JSON.stringify(result, null, 2);
    process.stdout.write(text + '\n');
    process.exit(0);
  } catch (e) {
    console.error('[workers-mcp] call failed: ' + (e?.message ?? String(e)));
    process.exit(1);
  }
}

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', (line) => {
  const t = line.trim();
  if (!t) return;
  let msg;
  try {
    msg = JSON.parse(t);
  } catch {
    return;
  }
  if (msg.method) void handleRequest(msg);
});

log('ready tool=', TOOL_NAME, 'bridge=', BASE ? 'set' : 'missing');
