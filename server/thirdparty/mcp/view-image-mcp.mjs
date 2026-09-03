#!/usr/bin/env node
/**
 * ChatACP view_image MCP server (stdio, newline-delimited JSON-RPC).
 *
 * Exposes one tool: view_image — inspects a local image file.
 * - Default `ocr` mode: extracts text locally via RapidOCR (PaddleOCR ONNX)
 *   using a Python interpreter. The engine is NOT bundled — when bridged the
 *   extension host pip-installs `rapidocr_onnxruntime` on demand; standalone
 *   this server auto-detects Python and installs it itself. Env overrides:
 *   CHATACP_VIEW_OCR_PYTHON / CHATACP_VIEW_OCR_AUTO_INSTALL.
 * - `llm` mode: reads the file and sends pixels + prompt to the configured
 *   vision endpoint (top-level agents.json `viewImage.llm`), returning the
 *   model result directly. Config + apiKey live in the extension host; when
 *   bridged the tool forwards to POST /call so the host performs the call.
 *   Standalone use (no bridge) reads optional env CHATACP_VIEW_LLM_BASE_URL /
 *   CHATACP_VIEW_LLM_MODEL_ID / CHATACP_VIEW_LLM_API_KEY and calls it locally.
 * - `mode:"raw"`: returns an MCP image content block (raw pixels) + a text
 *   note — no model call (original behavior).
 *
 * Env:
 *   CHATACP_CWD  — base for relative paths (defaults to process.cwd())
 *   CHATACP_WORKERS_URL/TOKEN — loopback bridge; when both are set the tool
 *     forwards to POST /call (thin client, single shared extension-host
 *     server). Without a bridge the local implementation below runs.
 *
 * Wire format: one JSON-RPC object per line on stdin/stdout (Grok MCP stdio).
 * Logging only on stderr.
 */
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import * as cp from 'node:child_process';
import * as readline from 'node:readline';
import * as http from 'node:http';
import * as https from 'node:https';

const CWD = process.env.CHATACP_CWD || process.cwd();
const BRIDGE_URL = (process.env.CHATACP_WORKERS_URL || '').replace(/\/$/, '');
const BRIDGE_TOKEN = process.env.CHATACP_WORKERS_TOKEN || '';
/** Thin-client mode: the tool forwards to the extension-host loopback bridge. */
const BRIDGED = !!(BRIDGE_URL && BRIDGE_TOKEN);
const MAX_BYTES = 20 * 1024 * 1024;

const EXT_MIME = {
  '.png': 'image/png',
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.gif': 'image/gif',
  '.webp': 'image/webp',
  '.bmp': 'image/bmp',
  '.tif': 'image/tiff',
  '.tiff': 'image/tiff',
  '.avif': 'image/avif',
  '.ico': 'image/x-icon',
};

function log(...args) {
  console.error('[view-image-mcp]', ...args);
}

function mimeFromMagic(buf) {
  if (buf.length >= 8 && buf[0] === 0x89 && buf[1] === 0x50 && buf[2] === 0x4e && buf[3] === 0x47) {
    return 'image/png';
  }
  if (buf.length >= 3 && buf[0] === 0xff && buf[1] === 0xd8 && buf[2] === 0xff) {
    return 'image/jpeg';
  }
  if (
    buf.length >= 6 &&
    buf[0] === 0x47 &&
    buf[1] === 0x49 &&
    buf[2] === 0x46 &&
    buf[3] === 0x38 &&
    (buf[4] === 0x37 || buf[4] === 0x39) &&
    buf[5] === 0x61
  ) {
    return 'image/gif';
  }
  if (
    buf.length >= 12 &&
    buf[0] === 0x52 &&
    buf[1] === 0x49 &&
    buf[2] === 0x46 &&
    buf[3] === 0x46 &&
    buf[8] === 0x57 &&
    buf[9] === 0x45 &&
    buf[10] === 0x42 &&
    buf[11] === 0x50
  ) {
    return 'image/webp';
  }
  if (buf.length >= 2 && buf[0] === 0x42 && buf[1] === 0x4d) {
    return 'image/bmp';
  }
  return undefined;
}

function mimeFromPath(p) {
  const ext = path.extname(p).toLowerCase();
  return EXT_MIME[ext];
}

function resolvePath(raw) {
  const s = String(raw || '').trim();
  if (!s) throw new Error('path is required');
  if (path.isAbsolute(s)) return s;
  return path.resolve(CWD, s);
}

const VIEW_LLM_TIMEOUT_MS = 60_000;

/** LLM config for standalone (non-bridged) llm mode — optional env vars. */
function viewLlmEnv() {
  return {
    baseUrl: String(process.env.CHATACP_VIEW_LLM_BASE_URL || '').trim(),
    modelId: String(process.env.CHATACP_VIEW_LLM_MODEL_ID || '').trim(),
    apiKey: String(process.env.CHATACP_VIEW_LLM_API_KEY || '').trim() || undefined,
  };
}

function llmConfigured(cfg) {
  return Boolean(cfg.baseUrl && cfg.modelId);
}

/** Send pixels + prompt to an OpenAI-compatible vision endpoint (local fallback). */
async function describeImageWithLlm(cfg, filePath, mime, base64, prompt) {
  if (typeof globalThis.fetch !== 'function') {
    throw new Error('view_image llm mode: no global fetch in this node runtime');
  }
  const base = cfg.baseUrl.replace(/\/+$/, '');
  const url = base.endsWith('/chat/completions') ? base : `${base}/chat/completions`;
  const headers = { 'Content-Type': 'application/json' };
  if (cfg.apiKey) headers.Authorization = `Bearer ${cfg.apiKey}`;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), VIEW_LLM_TIMEOUT_MS);
  try {
    const res = await globalThis.fetch(url, {
      method: 'POST',
      headers,
      body: JSON.stringify({
        model: cfg.modelId,
        temperature: 0,
        max_tokens: 2048,
        messages: [
          {
            role: 'user',
            content: [
              { type: 'text', text: prompt },
              { type: 'image_url', image_url: { url: `data:${mime};base64,${base64}` } },
            ],
          },
        ],
      }),
      signal: controller.signal,
    });
    if (!res.ok) {
      let detail = '';
      try {
        detail = (await res.text()).slice(0, 300);
      } catch {}
      throw new Error(`vision LLM request failed: HTTP ${res.status} ${detail}`.trim());
    }
    const body = await res.json();
    const msg = body?.choices?.[0]?.message ?? {};
    let text = msg?.content ?? body?.choices?.[0]?.text ?? '';
    if (!String(text).trim() && msg?.reasoning_content) {
      text = String(msg.reasoning_content).slice(-4000);
    }
    text = String(text).trim();
    if (!text) throw new Error('vision LLM returned an empty result');
    return { content: [{ type: 'text', text }] };
  } finally {
    clearTimeout(timer);
  }
}

/** Read + sniff a local image file into mime + base64. */
function readImage(args) {
  const filePath = resolvePath(args?.path ?? args?.filePath ?? args?.file ?? args?.target_file);
  let st;
  try {
    st = fs.statSync(filePath);
  } catch (e) {
    throw new Error(`File not found: ${filePath} (${e.message})`);
  }
  if (!st.isFile()) throw new Error(`Not a file: ${filePath}`);
  if (st.size === 0) throw new Error(`Empty file: ${filePath}`);
  if (st.size > MAX_BYTES) {
    throw new Error(`Image too large (${st.size} bytes > ${MAX_BYTES}): ${filePath}`);
  }
  const buf = fs.readFileSync(filePath);
  const mime = mimeFromMagic(buf) || mimeFromPath(filePath);
  if (!mime || !mime.startsWith('image/')) {
    throw new Error(`Not a supported image file: ${filePath}`);
  }
  return { filePath, mime, data: buf.toString('base64') };
}

/** `raw` mode — MCP image content block (pixels) + text note (no model call). */
function rawImageContent(args) {
  const { filePath, mime, data } = readImage(args);
  return {
    content: [
      {
        type: 'image',
        mimeType: mime,
        data,
      },
      {
        type: 'text',
        text: `Viewed image: ${filePath} (${mime}). Pixels are attached as an image content block for vision models.`,
      },
    ],
  };
}

// ── OCR (default mode, standalone fallback) ────────────────────────────────
const OCR_DEFAULT_TIMEOUT_MS = 120_000;
const OCR_INSTALL_TIMEOUT_MS = 600_000;
const OCR_CHECK_TIMEOUT_MS = 30_000;

/** Python helper that runs RapidOCR on one image (mirrors scripts/ocr_local.py). */
const OCR_PY_SCRIPT = String.raw`import argparse
import json
import os
import sys


def main():
    ap = argparse.ArgumentParser(description='ChatACP local OCR via RapidOCR (ONNX)')
    ap.add_argument('image', help='Path to the image file')
    ap.add_argument('--lang', default='ch',
                    help='Language hint: ch (Chinese+English) or en (English only)')
    ap.add_argument('--format', dest='fmt', default='text', choices=['text', 'json'],
                    help='Output format: text (plain) or json (with bbox)')
    args = ap.parse_args()

    if not os.path.isfile(args.image):
        print('Error: file not found: %s' % args.image, file=sys.stderr)
        sys.exit(1)

    from rapidocr_onnxruntime import RapidOCR

    ocr = RapidOCR()
    result, _ = ocr(args.image)

    if result is None:
        if args.fmt == 'json':
            print('{"lines": []}')
        sys.exit(0)

    if args.fmt == 'json':
        lines = []
        for bbox, text, confidence in result:
            lines.append({
                'bbox': [[round(p, 1) for p in pt] for pt in bbox],
                'text': text,
                'confidence': round(confidence, 4),
            })
        print(json.dumps({'lines': lines}, ensure_ascii=False))
    else:
        for _, text, _ in result:
            print(text)


if __name__ == '__main__':
    main()
`;

/** OCR env overrides for standalone (no bridge) use. */
function ocrEnv() {
  return {
    python: String(process.env.CHATACP_VIEW_OCR_PYTHON || '').trim() || undefined,
    autoInstall: String(process.env.CHATACP_VIEW_OCR_AUTO_INSTALL || '')
      .trim()
      .toLowerCase() !== 'false',
  };
}

function runProcess(cmd, input, timeoutMs) {
  return new Promise((resolve, reject) => {
    const child = cp.spawn(cmd[0], cmd.slice(1), { windowsHide: true });
    let stdout = '';
    let stderr = '';
    let settled = false;
    const timer = setTimeout(() => {
      child.kill();
      if (!settled) {
        settled = true;
        reject(new Error(`process timed out after ${timeoutMs}ms: ${cmd.join(' ')}`));
      }
    }, timeoutMs);
    child.stdout?.on('data', (d) => {
      stdout += String(d);
    });
    child.stderr?.on('data', (d) => {
      stderr += String(d);
    });
    child.on('error', (err) => {
      if (!settled) {
        settled = true;
        clearTimeout(timer);
        reject(err);
      }
    });
    child.on('close', (code) => {
      if (!settled) {
        settled = true;
        clearTimeout(timer);
        resolve({ code, stdout, stderr });
      }
    });
    child.stdin?.end(input ?? '');
  });
}

async function resolveOcrPython(configured) {
  const candidates = configured
    ? [configured]
    : process.platform === 'win32'
      ? ['python', 'python3', 'py']
      : ['python3', 'python'];
  for (const c of candidates) {
    try {
      const r = await runProcess([c, '--version'], undefined, 10_000);
      if (r.code === 0 && (r.stdout.trim() || r.stderr.trim())) return c;
    } catch {
      // try next candidate
    }
  }
  return undefined;
}

async function ensureRapidOcr(python, env) {
  const importable = async () => {
    const r = await runProcess(
      [python, '-c', 'import rapidocr_onnxruntime; print("ok")'],
      undefined,
      OCR_CHECK_TIMEOUT_MS,
    );
    return r.code === 0;
  };
  if (await importable()) return;
  if (!env.autoInstall) {
    throw new Error(
      'view_image ocr mode: rapidocr_onnxruntime is not installed and auto-install is off. ' +
        `Install it manually (e.g. "${python} -m pip install rapidocr_onnxruntime") or set CHATACP_VIEW_OCR_AUTO_INSTALL=true.`,
    );
  }
  const install = await runProcess(
    [python, '-m', 'pip', 'install', 'rapidocr_onnxruntime'],
    undefined,
    OCR_INSTALL_TIMEOUT_MS,
  );
  if (install.code !== 0) {
    throw new Error(
      'view_image ocr mode: auto-install of rapidocr_onnxruntime failed. ' +
        `pip stderr: ${(install.stderr || install.stdout || '').trim().slice(0, 500)}`,
    );
  }
  if (!(await importable())) {
    throw new Error('view_image ocr mode: rapidocr_onnxruntime still not importable after pip install.');
  }
}

function ensureOcrHelperScript() {
  const dir = path.join(os.homedir(), '.chatacp', 'ocr');
  try {
    fs.mkdirSync(dir, { recursive: true });
    const file = path.join(dir, 'ocr_local.py');
    if (!fs.existsSync(file)) fs.writeFileSync(file, OCR_PY_SCRIPT, 'utf8');
    return file;
  } catch {
    const file = path.join(os.tmpdir(), 'chatacp-ocr-local.py');
    fs.writeFileSync(file, OCR_PY_SCRIPT, 'utf8');
    return file;
  }
}

/** `ocr` mode (default) — local RapidOCR text extraction (standalone path). */
async function ocrImage(args) {
  const { filePath } = readImage(args);
  const env = ocrEnv();
  const python = await resolveOcrPython(env.python);
  if (!python) {
    throw new Error(
      'view_image ocr mode: no Python interpreter found. Install Python 3 and make sure ' +
        '"python" is on PATH, or set CHATACP_VIEW_OCR_PYTHON to an absolute interpreter path.',
    );
  }
  await ensureRapidOcr(python, env);
  const scriptPath = ensureOcrHelperScript();
  const lang = String(args?.lang ?? 'ch').trim() === 'en' ? 'en' : 'ch';
  const fmt = String(args?.format ?? '').trim() === 'json' ? 'json' : 'text';
  const result = await runProcess(
    [python, scriptPath, filePath, '--lang', lang, '--format', fmt],
    undefined,
    OCR_DEFAULT_TIMEOUT_MS,
  );
  if (result.code !== 0) {
    throw new Error(
      `view_image ocr mode failed (exit ${result.code}).\n${(result.stderr || '').trim().slice(0, 800)}`,
    );
  }
  const out = result.stdout.trim();
  if (fmt === 'json') {
    return { content: [{ type: 'text', text: out || '{"lines": []}' }] };
  }
  return { content: [{ type: 'text', text: out || `No text detected in ${filePath}.` }] };
}

async function viewImage(args) {
  const mode = String(args?.mode ?? '').trim().toLowerCase();
  if (mode === 'raw') {
    return rawImageContent(args);
  }
  if (mode === 'llm') {
    // llm mode: prefer the extension-host bridge (config + apiKey live there).
    // Standalone: usable with optional env config.
    const cfg = viewLlmEnv();
    if (llmConfigured(cfg)) {
      const { filePath, mime, data } = readImage(args);
      const prompt = String(args?.prompt ?? '').trim() || 'Describe this image in detail.';
      return describeImageWithLlm(cfg, filePath, mime, data, prompt);
    }
    throw new Error(
      'view_image llm mode: vision LLM not reachable. In a ChatACP session the extension-host bridge ' +
        'resolves top-level agents.json "viewImage.llm" { baseUrl, modelId } (apiKey optional). ' +
        'For standalone use set CHATACP_VIEW_LLM_BASE_URL + CHATACP_VIEW_LLM_MODEL_ID. ' +
        'Or call with mode:"raw" to get the raw image bytes instead (raw needs a multimodal calling model; ' +
        'text-only models reject the attached pixels).',
    );
  }
  // ocr mode (default): local RapidOCR extraction.
  return ocrImage(args);
}

const TOOLS = [
  {
    name: 'view_image',
    description:
      'Inspect a local image. Default ocr mode extracts the text from the image locally via RapidOCR ' +
      '(PaddleOCR ONNX, driven by a Python interpreter; the engine is auto-installed by the host on first ' +
      'use — not bundled into the extension). Pass mode:"llm" to send the pixels together with prompt to ' +
      'the configured vision model (top-level agents.json "viewImage.llm") and return the model result ' +
      'directly — safe for text-only agents. Pass mode:"raw" to get the raw image bytes (MCP image content ' +
      'block) instead of processing: raw injects the pixels into the conversation, so the CALLING model ' +
      'must be multimodal — a text-only model fails its next request ("not a multimodal model"). ' +
      'Use this for PNG/JPEG/GIF/WebP (and similar) paths instead of read_file / fs text reads, ' +
      'which cannot deliver binary image data over ACP.',
    inputSchema: {
      type: 'object',
      properties: {
        path: {
          type: 'string',
          description: 'Absolute or workspace-relative path to the image file.',
        },
        prompt: {
          type: 'string',
          description:
            'Instruction / question for the vision model (llm mode only). Defaults to "Describe this image in detail."',
        },
        lang: {
          type: 'string',
          enum: ['ch', 'en'],
          description:
            'OCR language hint (ocr mode only): ch (Chinese+English, default) or en (English only).',
        },
        format: {
          type: 'string',
          enum: ['text', 'json'],
          description:
            'OCR output format (ocr mode only): text (default, plain extracted text) or json (lines with bbox + confidence).',
        },
        mode: {
          type: 'string',
          enum: ['ocr', 'llm', 'raw'],
          description:
            'ocr (default): extract text locally with RapidOCR (no model call, works offline). ' +
            'llm: process with the configured vision model and return its text result. ' +
            'raw: return the raw image bytes without calling a model — requires a multimodal (vision) ' +
            'calling model; text-only models reject the attached pixels.',
        },
      },
      required: ['path'],
    },
  },
];

/** Thin-client forward: POST {bridge}/call; returns the raw MCP content result. */
function postCall(name, args) {
  return new Promise((resolve, reject) => {
    if (!BRIDGED) {
      reject(new Error('loopback bridge coords missing'));
      return;
    }
    // 单次 settle（同 workers-mcp.mjs）：timeout 的 req.destroy() 会触发 'error'，
    // 防止迟到的 error 覆盖已 resolve 的成功体。
    let settled = false;
    const onceResolve = (v) => { if (!settled) { settled = true; resolve(v); } };
    const onceReject = (e) => { if (!settled) { settled = true; reject(e); } };
    const url = new URL(BRIDGE_URL + '/call');
    const body = JSON.stringify({ name, arguments: { ...args, cwd: CWD } });
    const lib = url.protocol === 'https:' ? https : http;
    // ocr mode runs a local subprocess and can auto-install the engine on first
    // use — give it enough room (up to install 600s + OCR run) instead of the
    // fast llm/raw timeout.
    const mode = String(args?.mode ?? '').trim().toLowerCase();
    const isOcr = !mode || mode === 'ocr';
    const reqTimeout = isOcr ? 660_000 : 60_000;
    const req = lib.request(
      {
        hostname: url.hostname,
        port: url.port,
        path: url.pathname,
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'Content-Length': Buffer.byteLength(body),
          Authorization: `Bearer ${BRIDGE_TOKEN}`,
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
    req.on('error', onceReject);
    req.on('timeout', () => {
      req.destroy();
      onceReject(new Error(`view_image bridge timeout after ${reqTimeout}ms`));
    });
    req.write(body);
    req.end();
  });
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
  if (!msg || typeof msg !== 'object') return;
  const { id, method, params } = msg;

  // Notifications (no id)
  if (id === undefined || id === null) {
    if (method === 'notifications/initialized' || method === 'initialized') return;
    return;
  }

  try {
    if (method === 'initialize') {
      respond(id, {
        protocolVersion: params?.protocolVersion || '2024-11-05',
        capabilities: { tools: {} },
        serverInfo: { name: 'chatacp-view-image', version: '1.0.0' },
      });
      return;
    }
    if (method === 'ping') {
      respond(id, {});
      return;
    }
    if (method === 'tools/list') {
      respond(id, { tools: TOOLS });
      return;
    }
    if (method === 'tools/call') {
      const name = params?.name;
      const args = params?.arguments ?? params?.args ?? {};
      if (name !== 'view_image') {
        respond(id, {
          content: [{ type: 'text', text: `Unknown tool: ${name}` }],
          isError: true,
        });
        return;
      }
      try {
        let result;
        if (BRIDGED) {
          const payload = await postCall(name, args);
          if (!payload || payload.ok === false) {
            const msg = payload?.error?.message || 'view_image failed';
            respond(id, { content: [{ type: 'text', text: msg }], isError: true });
            return;
          }
          result = payload; // { content: [image, text] or [text] } — same shape as local
        } else {
          result = await viewImage(args);
        }
        respond(id, result);
      } catch (e) {
        respond(id, {
          content: [{ type: 'text', text: e?.message || String(e) }],
          isError: true,
        });
      }
      return;
    }
    respondError(id, -32601, `Method not found: ${method}`);
  } catch (e) {
    respondError(id, -32603, e?.message || String(e));
  }
}

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', (line) => {
  const trimmed = line.trim();
  if (!trimmed) return;
  try {
    void handle(JSON.parse(trimmed));
  } catch (e) {
    log('parse error:', e?.message || e, trimmed.slice(0, 120));
  }
});
// NEVER call process.exit() here: it truncates pipe-buffered stdout before
// an in-flight bridged tool call has written its reply. When stdin closes
// (client sent everything and ended), pending requests keep the loop alive
// via their sockets; once the last reply is flushed the loop drains and the
// process exits naturally.
rl.on('close', () => {
  /* nothing to do — natural exit */
});

log(`ready cwd=${CWD} bridge=${BRIDGED ? 'forward' : 'local'}`);
