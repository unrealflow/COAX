#!/usr/bin/env node
/**
 * echo-agent.mjs — 最小 ACP 假 agent（NDJSON JSON-RPC over stdio）。
 * 用于 WorkerServer e2e 与崩溃演练（设计文档 §16）。
 *
 * 指令（出现在 user prompt 文本中，按前缀分派）：
 *   <text>                 → 流式回声 "echo: <text>"（多个 chunk），stopReason end_turn
 *   __write <path>         → 反向调用 fs/write_text_file 写 "echo-agent was here"
 *   __read <path>          → 反向调用 fs/read_text_file 并把内容回声出来
 *   __permission           → 发起 request_permission（两选项），等待结果并回声
 *   __tool                 → 发送 tool_call + tool_call_update（read 工具卡模拟）
 *   __tool2                → rawInput/content-diff/FileContent（结构化详情验证）
 *   __thought              → 发送 agent_thought_chunk（__thought <ms> 分片流式）
 *   __commands             → 发送 available_commands_update（3 条斜杠命令）
 *   __slow <ms>            → 延迟后结束（测 busy/cancel）
 *   __fail                 → 返回 JSON-RPC error（测可恢复错误/auto-continue 路径）
 *   __crash                → process.exit(1)（测进程崩溃隔离）
 *   __exit0                → 优雅 exit(0)
 *   __meta                 → 响应附 _meta usage
 */
import readline from 'node:readline';

const rl = readline.createInterface({ input: process.stdin, terminal: false });
const enc = new TextEncoder();
let nextId = 1000;
const pending = new Map(); // id → {resolve, reject}
const sessions = new Map(); // sessionId → {cwd, mcpServers, busy:false}
let currentPromptAbort = null;

function send(msg) { process.stdout.write(enc.encode(JSON.stringify(msg) + '\n')); }
function reply(id, result) { send({ jsonrpc: '2.0', id, result }); }
function replyError(id, code, message) { send({ jsonrpc: '2.0', id, error: { code, message } }); }
function notify(method, params) { send({ jsonrpc: '2.0', method, params }); }

function request(method, params, timeoutMs = 30000) {
  const id = nextId++;
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      pending.delete(id); reject(new Error(`echo-agent request timeout: ${method}`));
    }, timeoutMs);
    pending.set(id, { resolve: (v) => { clearTimeout(timer); resolve(v); }, reject: (e) => { clearTimeout(timer); reject(e); } });
    send({ jsonrpc: '2.0', id, method, params });
  });
}

function textBlock(t) { return { type: 'text', text: t }; }

// 指令匹配：worker prompt = duty inject + '---' 分隔 + 用户文本，
// 因此必须全文匹配（取最后一个指令），不能 startsWith。
function directive(promptText) {
  const lines = promptText.split(String.fromCharCode(10));
  let last = null;
  for (const line of lines) {
    const t = line.trim();
    if (t.startsWith('__')) {
      const sp = t.indexOf(' ');
      const word = sp === -1 ? t : t.slice(0, sp);
      if (/^__[a-z0-9]+$/.test(word)) last = { cmd: word, arg: sp === -1 ? '' : t.slice(sp + 1).trim() };
    }
  }
  return last;
}

async function runPrompt(sessionId, promptText, promptId) {
  const s = sessions.get(sessionId);
  const abort = { cancelled: false };
  currentPromptAbort = abort;
  const chunks = (t) => notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: textBlock(t) } });

  try {
    const dir = directive(promptText);
    if (dir?.cmd === '__crash') { process.stderr.write('echo-agent: crashing on request\n'); process.exit(1); }
    if (dir?.cmd === '__exit0') { process.exit(0); }
    if (dir?.cmd === '__fail') {
      replyError(promptId, -32000, 'simulated upstream failure: rate limited');
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__slow') {
      const ms = Math.min(60000, parseInt(promptText.slice(6).trim() || '3000', 10) || 3000);
      chunks(`echo: waiting ${ms}ms`);
      await new Promise((r) => setTimeout(r, ms));
      if (abort.cancelled) { reply(promptId, { stopReason: 'cancelled' }); currentPromptAbort = null; return; }
      chunks('echo: done waiting');
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__write') {
      const p = dir.arg;
      const r = await request('fs/write_text_file', { sessionId, path: p, content: 'echo-agent was here\n' });
      chunks(`echo: wrote ${p} → ${JSON.stringify(r)}`);
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__read') {
      const p = dir.arg;
      try {
        const r = await request('fs/read_text_file', { sessionId, path: p });
        chunks(`echo: content of ${p}:\n${r?.content ?? '(null)'}`);
      } catch (e) { chunks(`echo: read failed: ${e.message}`); }
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__permission') {
      const r = await request('session/request_permission', {
        sessionId, toolCall: { toolCallId: 'tc_perm_1', kind: 'edit', title: 'demo permission' },
        options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'reject', name: 'Reject', kind: 'reject_once' }],
      });
      chunks(`echo: permission outcome → ${JSON.stringify(r?.outcome)}`);
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__plan') {
      notify('session/update', { sessionId, update: { sessionUpdate: 'plan', entries: [
        { status: 'plan', content: '1. 分析需求' },
        { status: 'plan', content: '2. 设计实现' },
        { status: 'plan', content: '3. 验证交付' },
      ] } });
      chunks('echo: plan submitted, awaiting approval');
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__tool') {
      notify('session/update', { sessionId, update: { sessionUpdate: 'tool_call', toolCallId: 'tc_1', kind: 'read', title: 'demo tool', status: 'in_progress' } });
      await new Promise((r) => setTimeout(r, 120));
      notify('session/update', { sessionId, update: { sessionUpdate: 'tool_call_update', toolCallId: 'tc_1', status: 'completed', content: [{ type: 'content', content: textBlock('tool output body') }] } });
      chunks('echo: tool finished');
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__tool2') {
      // 结构化详情链路验证：rawInput 字段行 + content diff + FileContent rawOutput
      notify('session/update', { sessionId, update: { sessionUpdate: 'tool_call', toolCallId: 'tc_2', kind: 'read', title: 'Read src/App.vue', rawInput: { target_file: 'D:\\demo\\src\\App.vue', offset: 800, limit: 50, variant: 'ReadFile' } } });
      await new Promise((r) => setTimeout(r, 120));
      notify('session/update', { sessionId, update: { sessionUpdate: 'tool_call_update', toolCallId: 'tc_2', status: 'completed', content: [{ type: 'diff', path: 'D:\\demo\\src\\App.vue', oldText: 'const a = 1;', newText: 'const a = 2;' }], rawOutput: { FileContent: { absolute_path: 'D:\\demo\\src\\App.vue', total_lines: 128, content: 'line one\nline two\nline three' } } } });
      chunks('echo: tool2 finished');
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__thought') {
      // __thought <ms>：默认瞬时；带时长则分片流式思考（冻结时长 "Think · Xs" 验证）。
      const totalMs = Math.min(30000, parseInt(dir.arg || '0', 10) || 0);
      if (totalMs > 0) {
        const step = 400;
        for (let el = 0; el < totalMs; el += step) {
          notify('session/update', { sessionId, update: { sessionUpdate: 'agent_thought_chunk', content: textBlock(`thinking... (${el}ms)\n`) } });
          await new Promise((r) => setTimeout(r, step));
          if (abort.cancelled) { reply(promptId, { stopReason: 'cancelled' }); currentPromptAbort = null; return; }
        }
      } else {
        notify('session/update', { sessionId, update: { sessionUpdate: 'agent_thought_chunk', content: textBlock('thinking hard about it...') } });
      }
      chunks('echo: thought done');
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    if (dir?.cmd === '__commands') {
      notify('session/update', { sessionId, update: { sessionUpdate: 'available_commands_update', availableCommands: [
        { name: 'compact', description: '压缩当前会话上下文' },
        { name: 'review', description: '审查最近的改动' },
        { name: 'explain', description: '解释选中的代码' },
      ] } });
      chunks('echo: 3 commands available');
      reply(promptId, { stopReason: 'end_turn' });
      currentPromptAbort = null;
      return;
    }
    // 默认：分片回声
    chunks(`echo: `);
    for (const part of String(promptText).match(/.{1,16}/gs) ?? []) {
      if (abort.cancelled) { reply(promptId, { stopReason: 'cancelled' }); currentPromptAbort = null; return; }
      chunks(part);
      await new Promise((r) => setTimeout(r, 10));
    }
    const meta = promptText.includes('__meta')
      ? { totalTokens: 4242, inputTokens: 100, outputTokens: 200, cacheReadTokens: 3000, contextWindow: 128000 }
      : undefined;
    reply(promptId, meta ? { stopReason: 'end_turn', _meta: meta } : { stopReason: 'end_turn' });
  } catch (e) {
    replyError(promptId, -32000, `echo-agent internal: ${e.message}`);
  } finally {
    currentPromptAbort = null;
    if (s) s.busy = false;
  }
}

rl.on('line', (line) => {
  const t = line.trim();
  if (!t) return;
  let msg;
  try { msg = JSON.parse(t); } catch { return; }
  if (msg.id !== undefined && msg.method === undefined) {
    const p = pending.get(msg.id);
    if (p) { pending.delete(msg.id); msg.error ? p.reject(new Error(msg.error.message ?? 'error')) : p.resolve(msg.result); }
    return;
  }
  const { id, method, params } = msg;
  switch (method) {
    case 'initialize':
      reply(id, {
        protocolVersion: 1,
        agentCapabilities: { loadCapabilities: { loadSession: true }, sessionCapabilities: { list: true, resume: true, load: true } },
        promptCapabilities: { text: true },
        authMethods: [],
      });
      break;
    case 'session/new':
      {
        const sid = 'sess_' + Math.random().toString(16).slice(2, 10);
        sessions.set(sid, { cwd: params?.cwd ?? '', mcpServers: params?.mcpServers ?? [], busy: false });
        reply(id, { sessionId: sid, models: { availableModels: [{ modelId: 'echo-small', name: 'Echo Small' }, { modelId: 'echo-large', name: 'Echo Large' }], currentModelId: 'echo-small' } });
      }
      break;
    case 'session/prompt':
      {
        const sid = params?.sessionId;
        const s = sessions.get(sid);
        if (!s) { replyError(id, -32000, 'unknown session'); break; }
        if (s.busy) { replyError(id, -32000, 'session busy'); break; }
        s.busy = true;
        const text = (params?.prompt ?? []).filter((b) => b.type === 'text').map((b) => b.text).join('\n');
        runPrompt(sid, text, id);
      }
      break;
    case 'session/cancel':
      if (currentPromptAbort) currentPromptAbort.cancelled = true;
      break;
    case 'session/set_model':
      reply(id, {});
      break;
    case 'session/set_config_option':
      reply(id, {});
      break;
    case 'session/list':
      reply(id, { sessions: [{ sessionId: 'sess_history1', title: 'old session', updatedAt: 1700000000000 }], nextCursor: null });
      break;
    case 'session/load':
      notify('session/update', { sessionId: params?.sessionId, update: { sessionUpdate: 'agent_message_chunk', content: textBlock('replayed: old history line') } });
      reply(id, {});
      break;
    case 'authenticate':
      reply(id, {});
      break;
    default:
      if (id !== undefined) reply(id, {});
      break;
  }
});
process.stdin.on('end', () => process.exit(0));
