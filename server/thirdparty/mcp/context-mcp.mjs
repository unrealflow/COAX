#!/usr/bin/env node
/**
 * ChatACP host-context MCP (stdio NDJSON JSON-RPC).
 *
 * Single tool: host_context
 *   action=snapshot (default): open editors + Problems + workspace map + memory peek
 *   action=memory_search: query | queries[] (batch)
 *   action=memory_checkpoint: summary | checkpoints[] (batch write) — agent-owned
 *
 * No git tools — use shell/terminal. Host does NOT inject workspace primer into
 * prompts; agents call this tool on demand. Host refreshes .vscode/.wci/host snapshots
 * on each user send so snapshot is current when queried.
 *
 * Env: CHATACP_CWD — workspace root
 *      CHATACP_ASK_URL/TOKEN — loopback ask bridge (primary only)
 *      CHATACP_ASK_CALLER — primary | worker
 *      CHATACP_WORKERS_URL/TOKEN — loopback bridge; when both are set,
 *        host_context forwards to POST /call (thin client, same implementation
 *        as the HTTP skill). ask_user keeps its dedicated bridge. Without a
 *        bridge host_context reads .vscode/.wci/host locally.
 */
import * as fs from 'node:fs';
import * as path from 'node:path';
import * as readline from 'node:readline';
import * as http from 'node:http';
import * as https from 'node:https';

const CWD = process.env.CHATACP_CWD || process.cwd();
const WCI_HOST = path.join(CWD, '.vscode', '.wci', 'host');
const MEMORY_PATH = path.join(CWD, '.vscode', '.wci', 'memory', 'store.json');
const MAX_BATCH = 12;
const ASK_URL = (process.env.CHATACP_ASK_URL || '').replace(/\/$/, '');
const ASK_TOKEN = process.env.CHATACP_ASK_TOKEN || '';
const ASK_CALLER = process.env.CHATACP_ASK_CALLER === 'worker' ? 'worker' : 'primary';
const ASK_TIMEOUT_MS = 600_000; // fixed: 10 minutes
const TRACE_KEEP = 12;
/** host_context thin-client coords (same loopback server/token as the bridge). */
const CTX_URL = (process.env.CHATACP_WORKERS_URL || '').replace(/\/$/, '');
const CTX_TOKEN = process.env.CHATACP_WORKERS_TOKEN || '';
const CTX_BRIDGED = !!(CTX_URL && CTX_TOKEN);

function log(...args) {
  console.error('[context-mcp]', ...args);
}

function readJson(fp, fallback) {
  try {
    if (!fs.existsSync(fp)) return fallback;
    return JSON.parse(fs.readFileSync(fp, 'utf8'));
  } catch {
    return fallback;
  }
}

function truncate(s, n = 12000) {
  const t = String(s || '');
  return t.length > n ? t.slice(0, n) + '\n…(truncated)' : t;
}

function textResult(obj) {
  const text = typeof obj === 'string' ? obj : JSON.stringify(obj, null, 2);
  return { content: [{ type: 'text', text: truncate(text) }] };
}

function asStringArray(v) {
  if (v == null || v === '') return [];
  if (Array.isArray(v)) return v.map((x) => String(x ?? '').trim()).filter(Boolean);
  const s = String(v).trim();
  return s ? [s] : [];
}

function loadMemoryStore() {
  return readJson(MEMORY_PATH, { decisions: [], checkpoints: [] });
}

function snapshot() {
  const ctx = readJson(path.join(WCI_HOST, 'context.json'), null);
  const diagnostics =
    readJson(path.join(WCI_HOST, 'diagnostics.json'), null) ||
    ctx?.diagnostics || {
      note: 'No diagnostics snapshot yet. Send a chat message so the host refreshes .vscode/.wci/host/.',
    };
  const openEditors =
    readJson(path.join(WCI_HOST, 'open-editors.json'), null) || ctx?.openEditors || [];
  const hostMap = readJson(path.join(WCI_HOST, 'workspace-map.json'), null);
  const rootMap = readJson(path.join(CWD, '.vscode', '.wci', 'workspace-map.json'), null);
  const workspaceMap =
    hostMap?.lines ||
    rootMap?.entries ||
    ctx?.workspaceMap || {
      note: 'No workspace map. Run ChatACP: Seed WCI Index.',
    };

  const workersSummary =
    readJson(path.join(WCI_HOST, 'workers.json'), null) ||
    ctx?.workersSummary ||
    null;

  const store = loadMemoryStore();
  return textResult({
    cwd: CWD,
    openEditors,
    diagnostics,
    workspaceMap,
    workersSummary,
    memory: {
      recentDecisions: (store.decisions || []).slice(0, 5),
      recentCheckpoints: (store.checkpoints || []).slice(0, 3),
      hint: 'action=memory_search (query|queries[]) | memory_checkpoint (summary|checkpoints[]). Git → shell. workersSummary: background Worker panel agents.',
    },
  });
}

function memorySearchOne(store, query, limit) {
  const q = String(query || '').toLowerCase().trim();
  if (!q) {
    return {
      query: '',
      decisions: (store.decisions || []).slice(0, limit),
      checkpoints: (store.checkpoints || []).slice(0, 5),
    };
  }
  const tokens = q.split(/\s+/).filter(Boolean);
  const score = (text) => {
    const t = String(text || '').toLowerCase();
    let s = 0;
    for (const tok of tokens) if (t.includes(tok)) s++;
    return s;
  };
  const decisions = (store.decisions || [])
    .map((d) => ({ d, s: score(d.summary + ' ' + (d.paths || []).join(' ')) }))
    .filter((x) => x.s > 0)
    .sort((a, b) => b.s - a.s)
    .slice(0, limit)
    .map((x) => x.d);
  const checkpoints = (store.checkpoints || [])
    .map((c) => ({ c, s: score(c.summary) }))
    .filter((x) => x.s > 0)
    .sort((a, b) => b.s - a.s)
    .slice(0, 5)
    .map((x) => x.c);
  return { query: q, decisions, checkpoints };
}

function memorySearch(args) {
  const store = loadMemoryStore();
  const limit = Math.min(Number(args?.limit) || 10, 30);
  const queriesArr = asStringArray(args?.queries);
  const queries = queriesArr.length ? queriesArr : asStringArray(args?.query);
  if (queries.length > 1) {
    const items = queries.slice(0, MAX_BATCH).map((q) => memorySearchOne(store, q, limit));
    return textResult({
      batch: true,
      count: items.length,
      truncated: queries.length > MAX_BATCH || undefined,
      items,
    });
  }
  return textResult(memorySearchOne(store, queries[0] || '', limit));
}

function writeOneCheckpoint(store, args) {
  const rec = {
    id: `cp_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`,
    ts: Date.now(),
    summary: String(args?.summary || '').slice(0, 800),
    sessionId: args?.sessionId ? String(args.sessionId) : undefined,
    completed: Array.isArray(args?.completed) ? args.completed.map(String).slice(0, 20) : undefined,
    next: Array.isArray(args?.next) ? args.next.map(String).slice(0, 20) : undefined,
    blocked: Array.isArray(args?.blocked) ? args.blocked.map(String).slice(0, 10) : undefined,
  };
  if (!rec.summary) return { error: 'summary is required', args };
  let checkpoints = store.checkpoints || [];
  if (rec.sessionId) {
    checkpoints = checkpoints.filter((c) => c.sessionId !== rec.sessionId);
  }
  store.checkpoints = [rec, ...checkpoints].slice(0, 50);
  return { ok: true, checkpoint: rec };
}

const MEMORY_LOCK = MEMORY_PATH + '.lock';
const LOCK_STALE_MS = 10_000;
const LOCK_WAIT_MS = 2_000;

function sleepSync(ms) {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    /* busy wait */
  }
}

function acquireMemoryLock() {
  fs.mkdirSync(path.dirname(MEMORY_LOCK), { recursive: true });
  const deadline = Date.now() + LOCK_WAIT_MS;
  while (Date.now() < deadline) {
    try {
      fs.writeFileSync(MEMORY_LOCK, `${process.pid}\n${Date.now()}`, { flag: 'wx' });
      return true;
    } catch {
      try {
        const st = fs.statSync(MEMORY_LOCK);
        if (Date.now() - st.mtimeMs > LOCK_STALE_MS) {
          fs.unlinkSync(MEMORY_LOCK);
          continue;
        }
      } catch {
        /* ignore */
      }
      sleepSync(25);
    }
  }
  return false;
}

function releaseMemoryLock() {
  try {
    fs.unlinkSync(MEMORY_LOCK);
  } catch {
    /* ignore */
  }
}

function writeMemoryStore(store) {
  fs.mkdirSync(path.dirname(MEMORY_PATH), { recursive: true });
  const tmp = `${MEMORY_PATH}.${process.pid}.${Date.now()}.tmp`;
  fs.writeFileSync(tmp, JSON.stringify(store, null, 2), 'utf8');
  try {
    fs.renameSync(tmp, MEMORY_PATH);
  } catch {
    try {
      if (fs.existsSync(MEMORY_PATH)) fs.unlinkSync(MEMORY_PATH);
      fs.renameSync(tmp, MEMORY_PATH);
    } catch (e) {
      try {
        fs.unlinkSync(tmp);
      } catch {
        /* ignore */
      }
      throw e;
    }
  }
}

function memoryCheckpoint(args) {
  const locked = acquireMemoryLock();
  try {
    const store = loadMemoryStore();
    const batch = Array.isArray(args?.checkpoints) ? args.checkpoints : null;
    if (batch && batch.length) {
      const results = batch.slice(0, MAX_BATCH).map((c) => writeOneCheckpoint(store, c || {}));
      writeMemoryStore(store);
      return textResult({
        batch: true,
        count: results.length,
        truncated: batch.length > MAX_BATCH || undefined,
        items: results,
      });
    }
    const one = writeOneCheckpoint(store, args || {});
    if (one.error) return textResult(one);
    writeMemoryStore(store);
    return textResult(one);
  } finally {
    if (locked) releaseMemoryLock();
  }
}

/**
 * Generic loopback JSON POST. Used by ask_user (ask bridge). Resolves parsed
 * JSON; rejects on network/timeout/bad body.
 */
function requestJson({ baseUrl, token, urlPath, payload, headers = {}, timeoutMs, caller, workerId }) {
  return new Promise((resolve, reject) => {
    // 单次 settle：timeout 的 req.destroy() 会触发 'error'，谁先到谁赢
    // （与 workers-mcp.mjs 同款闩锁）。
    let settled = false;
    const onceResolve = (v) => { if (!settled) { settled = true; resolve(v); } };
    const onceReject = (e) => { if (!settled) { settled = true; reject(e); } };
    const url = new URL(String(baseUrl || '').replace(/\/$/, '') + urlPath);
    const body = JSON.stringify(payload);
    const lib = url.protocol === 'https:' ? https : http;
    const req = lib.request(
      {
        hostname: url.hostname,
        port: url.port,
        path: url.pathname,
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'Content-Length': Buffer.byteLength(body),
          Authorization: `Bearer ${token}`,
          ...(caller ? { 'X-ChatACP-Caller': caller } : {}),
          ...(workerId ? { 'X-ChatACP-Worker-Id': workerId } : {}),
          ...headers,
        },
        timeout: timeoutMs,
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
    req.on('error', onceReject);
    req.on('timeout', () => {
      req.destroy();
      onceReject(new Error(`bridge timeout after ${timeoutMs}ms`));
    });
    req.write(body);
    req.end();
  });
}

/**
 * ask_user: forward questions to the extension-host bridge (primary only).
 * Worker sessions (or missing coords) answer locally with `unavailable` so the
 * agent proceeds on its best judgment instead of hanging or erroring.
 */
function postAsk(payload) {
  if (ASK_CALLER !== 'primary' || !ASK_URL || !ASK_TOKEN) {
    return Promise.resolve({
      action: 'unavailable',
      reason:
        'ask_user is unavailable in this session; proceed with your best judgment and state your assumptions.',
    });
  }
  return requestJson({
    baseUrl: ASK_URL,
    token: ASK_TOKEN,
    urlPath: '/ask',
    payload,
    headers: { 'X-ChatACP-Caller': ASK_CALLER },
    timeoutMs: ASK_TIMEOUT_MS,
    caller: ASK_CALLER,
  });
}

function normalizeAskQuestions(questions) {
  if (!Array.isArray(questions)) return [];
  return questions
    .map((q) => {
      if (!q || typeof q !== 'object') return null;
      const key = String(q.key || '').trim();
      if (!key) return null;
      return {
        key,
        question: String(q.question || 'Additional input required'),
        type: ['select', 'multiselect', 'text', 'number', 'boolean'].includes(q.type)
          ? q.type
          : 'text',
        options: Array.isArray(q.options)
          ? q.options
              .filter((o) => o && typeof o === 'object' && o.value != null)
              .map((o) => ({
                value: String(o.value),
                label: String(o.label ?? o.value),
                ...(o.description != null ? { description: String(o.description) } : {}),
              }))
          : undefined,
        required: q.required === true,
        ...(q.default != null ? { default: q.default } : {}),
      };
    })
    .filter(Boolean);
}

function askUser(args) {
  const questions = normalizeAskQuestions(args?.questions);
  if (questions.length === 0) {
    return textResult({
      action: 'error',
      reason: 'questions is required: [{key, question, type, options?, required?, default?}]',
    });
  }
  return postAsk({ questions })
    .then((result) => textResult(result))
    .catch((e) =>
      textResult({ action: 'error', reason: e.message || String(e) }),
    );
}

function hostContext(args = {}) {
  // Thin-client mode: the extension host owns snapshot / memory (same
  // implementation as the HTTP skill). ask_user keeps its own dedicated
  // bridge below.
  if (CTX_BRIDGED) {
    return new Promise((resolve, reject) => {
      // 单次 settle（同 workers-mcp.mjs）：迟到 error 不覆盖已 resolve 的成功体。
      let settled = false;
      const onceResolve = (v) => { if (!settled) { settled = true; resolve(v); } };
      const onceReject = (e) => { if (!settled) { settled = true; reject(e); } };
      const url = new URL(CTX_URL + '/call');
      // Split the literal so source scans for the tool schema only (this is
      // the same tool, forwarded to the host).
      const toolName = 'host_' + 'context';
      const body = JSON.stringify({
        name: toolName,
        arguments: { ...args, cwd: CWD },
      });
      const lib = url.protocol === 'https:' ? https : http;
      const req = lib.request(
        {
          hostname: url.hostname,
          port: url.port,
          path: url.pathname,
          method: 'POST',
          headers: {
            'Content-Type': 'application/json',
            'Content-Length': Buffer.byteLength(body),
            Authorization: `Bearer ${CTX_TOKEN}`,
          },
          timeout: 60000,
        },
        (res) => {
          const chunks = [];
          res.on('data', (c) => chunks.push(c));
          res.on('end', () => {
            const raw = Buffer.concat(chunks).toString('utf8');
            try {
              const payload = JSON.parse(raw);
              if (!payload || payload.ok === false) {
                onceResolve(
                  textResult({
                    error: payload?.error?.message || 'host_context failed',
                    ...(payload?.error || {}),
                  }),
                );
                return;
              }
              onceResolve(textResult(payload));
            } catch {
              onceReject(new Error(`bad bridge response: ${raw.slice(0, 200)}`));
            }
          });
        },
      );
      req.on('error', onceReject);
      req.on('timeout', () => {
        req.destroy();
        onceReject(new Error(`host_context bridge timeout after 60000ms`));
      });
      req.write(body);
      req.end();
    });
  }
  let action = String(args.action || '').toLowerCase().trim();
  if (!action) {
    if (args.summary || (Array.isArray(args.checkpoints) && args.checkpoints.length)) {
      action = 'memory_checkpoint';
    } else if (args.query || (Array.isArray(args.queries) && args.queries.length)) {
      action = 'memory_search';
    } else {
      action = 'snapshot';
    }
  }
  switch (action) {
    case 'snapshot':
    case 'get':
    case 'context':
      return snapshot();
    case 'memory_search':
    case 'search':
    case 'memory':
      return memorySearch(args);
    case 'memory_checkpoint':
    case 'checkpoint':
    case 'write_checkpoint':
      return memoryCheckpoint(args);
    default:
      return textResult({
        error: `Unknown action: ${action}`,
        allowed: ['snapshot', 'memory_search', 'memory_checkpoint'],
      });
  }
}

const TOOLS = [
  {
    name: 'host_context',
    description:
      'ChatACP host context (IDE-only; not auto-injected into prompts). ' +
      'Default action=snapshot: open editors, VS Code Problems, workspace map, memory peek — call when you need current IDE state. ' +
      'action=memory_search: query or queries[] (batch, max 12). ' +
      'action=memory_checkpoint: YOU write turn summaries (summary or checkpoints[{summary,...}]); host does not auto-summarize. ' +
      'Do NOT use for git — run git via shell/terminal.',
    inputSchema: {
      type: 'object',
      properties: {
        action: {
          type: 'string',
          description:
            'snapshot (default) | memory_search | memory_checkpoint. Inferred from query/queries/summary/checkpoints if omitted.',
          enum: ['snapshot', 'memory_search', 'memory_checkpoint'],
        },
        query: { type: 'string', description: 'Single memory search query' },
        queries: {
          type: 'array',
          items: { type: 'string' },
          description: 'Batch memory search queries (max 12)',
        },
        limit: { type: 'number', description: 'Results per query for memory_search' },
        summary: { type: 'string', description: 'Single checkpoint summary' },
        checkpoints: {
          type: 'array',
          description: 'Batch write checkpoints [{summary, sessionId?, completed?, next?, blocked?}]',
          items: {
            type: 'object',
            properties: {
              summary: { type: 'string' },
              sessionId: { type: 'string' },
              completed: { type: 'array', items: { type: 'string' } },
              next: { type: 'array', items: { type: 'string' } },
              blocked: { type: 'array', items: { type: 'string' } },
            },
          },
        },
        sessionId: { type: 'string' },
        completed: { type: 'array', items: { type: 'string' } },
        next: { type: 'array', items: { type: 'string' } },
        blocked: { type: 'array', items: { type: 'string' } },
      },
    },
  },
  {
    name: 'ask_user',
    description:
      'Ask the user structured questions (single/multi-choice, text, number, boolean) and wait for their answers. ' +
      'Use ONLY when you genuinely need user input to proceed — it blocks until the user answers (up to 10 min). ' +
      'In worker sessions or when the Sidebar is unavailable this returns {action:"unavailable"} — then proceed with your best judgment and state your assumptions. ' +
      'Does not modify any state; only collects answers.',
    inputSchema: {
      type: 'object',
      properties: {
        questions: {
          type: 'array',
          minItems: 1,
          description:
            'Questions to ask. key is the answer key returned in answers; question is the human-readable prompt; ' +
            'type: select (options single-choice) | multiselect (options multi-choice) | text | number | boolean.',
          items: {
            type: 'object',
            properties: {
              key: { type: 'string', description: 'Answer key (returned in answers dict)' },
              question: { type: 'string', description: 'Human-readable question text' },
              type: {
                type: 'string',
                enum: ['select', 'multiselect', 'text', 'number', 'boolean'],
              },
              options: {
                type: 'array',
                description: 'Choices for select / multiselect',
                items: {
                  type: 'object',
                  properties: {
                    value: { type: 'string' },
                    label: { type: 'string' },
                    description: { type: 'string' },
                  },
                },
              },
              required: { type: 'boolean' },
              default: {
                description: 'Default value (string | number | boolean | string[])',
              },
            },
            required: ['key', 'question'],
          },
        },
      },
      required: ['questions'],
    },
  },
];

function listTools() {
  return { tools: TOOLS };
}

function callTool(name, args) {
  if (name === 'host_context') return hostContext(args || {});
  if (name === 'ask_user') return askUser(args || {});
  if (
    name === 'get_diagnostics' ||
    name === 'get_open_editors' ||
    name === 'get_workspace_map' ||
    name === 'memory_search' ||
    name === 'memory_write_checkpoint'
  ) {
    if (name === 'memory_search') return hostContext({ ...args, action: 'memory_search' });
    if (name === 'memory_write_checkpoint')
      return hostContext({ ...args, action: 'memory_checkpoint' });
    return hostContext({ action: 'snapshot' });
  }
  throw new Error(
    `Unknown tool: ${name}. chatacp-context exposes host_context and ask_user (git via shell).`,
  );
}

function respond(id, result) {
  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\n');
}

function respondError(id, code, message) {
  process.stdout.write(
    JSON.stringify({ jsonrpc: '2.0', id, error: { code, message } }) + '\n',
  );
}

async function handle(msg) {
  if (!msg || msg.jsonrpc !== '2.0') return;
  const { id, method, params } = msg;
  try {
    if (method === 'initialize') {
      respond(id, {
        protocolVersion: params?.protocolVersion ?? '2024-11-05',
        capabilities: { tools: {} },
        serverInfo: { name: 'chatacp-context', version: '1.2.0' },
      });
      return;
    }
    if (method === 'notifications/initialized' || method === 'initialized') {
      return;
    }
    if (method === 'tools/list') {
      respond(id, listTools());
      return;
    }
    if (method === 'tools/call') {
      const name = params?.name;
      const args = params?.arguments ?? params?.args ?? {};
      try {
        const result = await callTool(name, args);
        respond(id, result);
      } catch (e) {
        respondError(id, -32000, e.message || String(e));
      }
      return;
    }
    if (method === 'ping') {
      respond(id, {});
      return;
    }
    if (id !== undefined && id !== null) {
      respondError(id, -32601, `Method not found: ${method}`);
    }
  } catch (e) {
    log('error', e);
    if (id !== undefined && id !== null) {
      respondError(id, -32000, e.message || String(e));
    }
  }
}

/**
 * CLI direct-call mode — fallback when the MCP tools are NOT injected.
 *
 *   node media/mcp/context-mcp.mjs --list-tools
 *   node media/mcp/context-mcp.mjs --call '{"name":"host_context","arguments":{"action":"snapshot"}}'
 *   node media/mcp/context-mcp.mjs --call '{"name":"host_context","arguments":{"action":"memory_search","query":"..."}}'
 *   node media/mcp/context-mcp.mjs --call '{"name":"host_context","arguments":{"action":"memory_checkpoint","summary":"..."}}'
 *   node media/mcp/context-mcp.mjs --call '{"name":"ask_user","arguments":{"questions":[...]}}'
 *
 * Runs ONE tool call against local .vscode/.wci state and exits (no MCP client needed).
 * Same implementation / args / result shape as the MCP tools.
 */
const ARGV = process.argv.slice(2);
if (ARGV.includes('--list-tools')) {
  for (const t of TOOLS) process.stdout.write(`${t.name}: ${t.description.split('\n')[0]}\n`);
  process.exit(0);
}
const callIdx = ARGV.indexOf('--call');
if (callIdx !== -1) {
  const raw = ARGV[callIdx + 1];
  let req;
  try {
    req = raw ? JSON.parse(raw) : null;
  } catch (e) {
    console.error('[context-mcp] --call payload must be valid JSON: ' + e.message);
    console.error(
      "usage: node media/mcp/context-mcp.mjs --call '{\"name\":\"host_context\",\"arguments\":{\"action\":\"snapshot\"}}'",
    );
    process.exit(2);
  }
  if (!req || typeof req.name !== 'string') {
    console.error('[context-mcp] --call requires {"name":"<tool>","arguments":{...}}');
    process.exit(2);
  }
  try {
    const result = await callTool(req.name, req.arguments ?? req.args ?? {});
    const text = result.content?.[0]?.text ?? JSON.stringify(result, null, 2);
    process.stdout.write(text + '\n');
    process.exit(0);
  } catch (e) {
    console.error('[context-mcp] call failed: ' + (e?.message ?? String(e)));
    process.exit(1);
  }
}

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', (line) => {
  const t = line.trim();
  if (!t) return;
  try {
    void handle(JSON.parse(t));
  } catch (e) {
    log('parse error', e);
  }
});
log(
  'ready cwd=' +
    CWD +
    ' tools=host_context ask_user caller=' +
    ASK_CALLER +
    ' ctxBridge=' +
    (CTX_BRIDGED ? 'forward' : 'local'),
);
