#!/usr/bin/env node
/**
 * ChatACP Workspace Cache Index (WCI-S) MCP server (stdio, NDJSON JSON-RPC).
 *
 * Tools (read-only against workspace .wci/ store + live disk hash for extract):
 *   - wci_search   (discover | symbol | outline)
 *   - wci_extract  (segmentId or unique path+symbol)
 *   - wci_related  (static + history; mode=neighbors | impact multi-seed BFS)
 *
 * Env:
 *   CHATACP_CWD  — workspace root (defaults to process.cwd())
 *   CHATACP_WORKERS_URL/TOKEN — loopback bridge; when both are set the tools
 *     forward to POST /call (thin client, single shared extension-host server)
 *     instead of reading .wci/ JSON here. Without a bridge the local
 *     implementation below runs (cold start / non-bridged sessions).
 *
 * Wire format: one JSON-RPC object per line on stdin/stdout.
 * Logging only on stderr.
 */
import * as fs from 'node:fs';
import * as path from 'node:path';
import * as crypto from 'node:crypto';
import * as readline from 'node:readline';
import * as http from 'node:http';
import * as https from 'node:https';

const CWD = process.env.CHATACP_CWD || process.cwd();
const BRIDGE_URL = (process.env.CHATACP_WORKERS_URL || '').replace(/\/$/, '');
const BRIDGE_TOKEN = process.env.CHATACP_WORKERS_TOKEN || '';
/** Thin-client mode: tools forward to the extension-host loopback bridge. */
const BRIDGED = !!(BRIDGE_URL && BRIDGE_TOKEN);
const WCI_DIR = path.join(CWD, '.wci');
const MAX_FILE_BYTES = 512 * 1024;
const DEFAULT_DISCOVER_LIMIT = 10;
const DEFAULT_OUTLINE_LIMIT = 80;
const DEFAULT_EXTRACT_MAX_CHARS = 12_000;
const MAX_EXTRACT_MAX_CHARS = 24_000;
const DEFAULT_TOOL_OUTPUT_CHARS = 24_000;
const DEFAULT_RELATION_DEPTH = 1;
const MAX_RELATION_DEPTH = 2;
const DEFAULT_IMPACT_DEPTH = 2;
const MAX_IMPACT_DEPTH = 3;
const MAX_RELATED_SEEDS = 12;
const DEFAULT_IMPACT_LIMIT = 30;
const MAX_IMPACT_LIMIT = 80;

const FALLBACK_READ =
  'Use normal read_text_file / grep / workspace search for authoritative content.';
const FALLBACK_OUTLINE =
  'Use normal read_text_file for current content; structure index will rebuild on next Turn-End flush.';

/** Must match src/acp-module/wci/keywords.ts STOP set (discover scoring contract). */
const STOP = new Set([
  'a', 'an', 'the', 'and', 'or', 'of', 'to', 'in', 'on', 'for', 'with', 'by',
  'is', 'are', 'was', 'were', 'be', 'been', 'this', 'that', 'it', 'as', 'at',
  'from', 'if', 'else', 'return', 'function', 'class', 'const', 'let', 'var',
  'import', 'export', 'default', 'from', 'type', 'interface', 'async', 'await',
  'true', 'false', 'null', 'undefined', 'void', 'new', 'public', 'private',
  'protected', 'static', 'module', 'package', 'use', 'fn', 'def', 'self',
]);

function log(...args) {
  console.error('[wci-mcp]', ...args);
}

function sha256Text(content) {
  return crypto.createHash('sha256').update(content, 'utf8').digest('hex');
}

function normalizePath(p) {
  if (!p) return p;
  let out = path.isAbsolute(p) ? path.normalize(p) : path.resolve(CWD, p);
  out = out.replace(/\\/g, '/');
  if (/^[A-Z]:\//.test(out)) out = out[0].toLowerCase() + out.slice(1);
  return out;
}

/** Workspace root as normalized absolute path (no trailing slash except drive root). */
function workspaceRootNorm() {
  return normalizePath(CWD);
}

/**
 * Design §8.3/§13: only read files under workspace root (CHATACP_CWD).
 * Rejects path traversal and absolute paths outside CWD after resolve.
 */
function isUnderWorkspace(filePath) {
  if (!filePath) return false;
  const p = normalizePath(filePath);
  const root = workspaceRootNorm();
  if (p === root) return true;
  const prefix = root.endsWith('/') ? root : root + '/';
  return p.startsWith(prefix);
}

function readJson(name, fallback) {
  try {
    const fp = path.join(WCI_DIR, name);
    if (!fs.existsSync(fp)) return fallback;
    const raw = fs.readFileSync(fp, 'utf8');
    if (!raw.trim()) return fallback;
    return JSON.parse(raw);
  } catch {
    return fallback;
  }
}

function loadStore() {
  return {
    features: readJson('features.json', []),
    symbols: readJson('symbols.json', []),
    segments: readJson('segments.json', []),
    relations: readJson('relations.json', []),
    cooccurrence: readJson('cooccurrence.json', []),
    readSequence: readJson('read-sequence.json', []),
  };
}

function diskHash(filePath) {
  try {
    if (!isUnderWorkspace(filePath)) return null;
    const resolved = normalizePath(filePath);
    if (!fs.existsSync(resolved)) return null;
    const st = fs.statSync(resolved);
    if (!st.isFile() || st.size > MAX_FILE_BYTES) return null;
    return sha256Text(fs.readFileSync(resolved, 'utf8'));
  } catch {
    return null;
  }
}

function readFullText(filePath) {
  try {
    if (!isUnderWorkspace(filePath)) return null;
    const resolved = normalizePath(filePath);
    if (!fs.existsSync(resolved)) return null;
    const st = fs.statSync(resolved);
    if (!st.isFile() || st.size > MAX_FILE_BYTES) return null;
    const buf = fs.readFileSync(resolved);
    const sample = buf.subarray(0, Math.min(buf.length, 8192));
    if (sample.includes(0)) return null;
    return buf.toString('utf8');
  } catch {
    return null;
  }
}

/** Aligned with src/acp-module/wci/keywords.ts tokenize (STOP filter). */
function tokenize(text) {
  return String(text || '')
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/[_\-./\\:]+/g, ' ')
    .toLowerCase()
    .split(/[^a-z0-9\u4e00-\u9fff]+/)
    .filter((t) => t.length >= 2 && !STOP.has(t));
}

/** Aligned with src/acp-module/wci/keywords.ts scoreFeature. */
function scoreFeature(query, feature, symbolNames) {
  const qTokens = tokenize(query);
  if (!qTokens.length) return 0;
  const corpus = [
    ...(feature.keywords || []),
    ...tokenize(feature.path),
    ...tokenize(feature.summary || ''),
    ...symbolNames.flatMap(tokenize),
  ];
  if (!corpus.length) return 0;
  let hits = 0;
  for (const qt of qTokens) {
    if (corpus.some((c) => c === qt || c.includes(qt) || qt.includes(c))) hits++;
  }
  const qLower = query.toLowerCase();
  let bonus = 0;
  if (String(feature.path).toLowerCase().includes(qLower)) bonus += 0.15;
  if (String(feature.summary || '').toLowerCase().includes(qLower)) bonus += 0.2;
  if ((feature.keywords || []).some((k) => k === qLower)) bonus += 0.1;
  return Math.min(1, hits / qTokens.length + bonus);
}

function budgetOf(outputChars, extra = {}) {
  return { outputChars, truncated: false, ...extra };
}

function jsonSize(data) {
  return JSON.stringify(data).length;
}

function matchKind(feature, query, symbols) {
  const q = query.toLowerCase();
  if (symbols.some((s) => s.toLowerCase() === q || s.toLowerCase().includes(q))) return 'symbol';
  if (String(feature.path).toLowerCase().includes(q)) return 'path';
  if ((feature.keywords || []).some((k) => String(k).toLowerCase() === q || String(k).toLowerCase().includes(q)))
    return 'keyword';
  if (String(feature.summary || '').toLowerCase().includes(q)) return 'summary';
  return 'feature';
}

function discoverSearch(args) {
  const store = loadStore();
  const limit = Math.min(Number(args?.limit ?? DEFAULT_DISCOVER_LIMIT) || DEFAULT_DISCOVER_LIMIT, 50);
  const query = String(args?.query ?? '').trim();
  if (!query) {
    return {
      status: 'empty',
      mode: 'discover',
      results: [],
      budget: budgetOf(0, { candidateLimit: limit, candidatesReturned: 0 }),
      fallback: FALLBACK_READ,
    };
  }
  if (!store.features.length && !store.symbols.length) {
    return {
      status: 'empty',
      mode: 'discover',
      results: [],
      budget: budgetOf(0, { candidateLimit: limit, candidatesReturned: 0 }),
      fallback: FALLBACK_READ,
    };
  }

  const symbolsByPath = new Map();
  for (const s of store.symbols) {
    const p = normalizePath(s.path);
    const arr = symbolsByPath.get(p) || [];
    arr.push(s.symbol);
    symbolsByPath.set(p, arr);
  }

  let features = store.features;
  if (args?.pathPrefix) {
    const pref = normalizePath(String(args.pathPrefix));
    features = features.filter((f) => normalizePath(f.path).startsWith(pref));
  }
  // Same language filter as src/acp-module/wci/query.ts discoverSearch
  if (args?.language) {
    const lang = String(args.language).toLowerCase();
    features = features.filter((f) => String(f.language || '').toLowerCase() === lang);
  }

  const scored = features
    .map((f) => {
      const syms = symbolsByPath.get(normalizePath(f.path)) || [];
      return {
        path: f.path,
        summary: f.summary || '',
        keywords: f.keywords || [],
        score: scoreFeature(query, f, syms),
        hash: f.hash,
        match: matchKind(f, query, syms),
        symbol: syms.find((s) => s.toLowerCase().includes(query.toLowerCase())),
      };
    })
    .filter((r) => r.score > 0)
    .sort((a, b) => b.score - a.score)
    .slice(0, limit);

  let staleCandidates = 0;
  const validated = [];
  for (const r of scored) {
    const disk = diskHash(r.path);
    if (disk === null || disk !== r.hash) {
      staleCandidates++;
      continue;
    }
    validated.push({
      path: r.path,
      score: r.score,
      match: r.match,
      symbol: r.symbol,
      summary: r.summary,
      hash: r.hash,
    });
  }
  if (!validated.length && staleCandidates > 0) {
    return {
      status: 'stale',
      mode: 'discover',
      results: [],
      staleCandidates,
      budget: budgetOf(0, { candidateLimit: limit, candidatesReturned: 0 }),
      fallback: FALLBACK_READ,
    };
  }
  const payload = { status: 'ok', mode: 'discover', results: validated };
  return {
    ...payload,
    staleCandidates: staleCandidates || undefined,
    budget: budgetOf(jsonSize(payload), {
      candidateLimit: limit,
      candidatesReturned: validated.length,
    }),
    fallback: validated.length ? undefined : FALLBACK_READ,
  };
}

function symbolSearch(args) {
  const store = loadStore();
  const limit = Math.min(Number(args?.limit ?? DEFAULT_DISCOVER_LIMIT) || DEFAULT_DISCOVER_LIMIT, 50);
  const query = String(args?.query ?? args?.symbol ?? '').trim();
  if (!query) {
    return {
      status: 'miss',
      mode: 'symbol',
      results: [],
      budget: budgetOf(0, { candidateLimit: limit, candidatesReturned: 0 }),
      fallback: FALLBACK_READ,
    };
  }
  const needle = query.toLowerCase();
  const pathFilter = args?.path ? normalizePath(String(args.path)) : undefined;
  const hits = [];

  for (const s of store.segments || []) {
    if (!s.symbol || s.kind === 'file') continue;
    if (pathFilter && normalizePath(s.path) !== pathFilter) continue;
    const sym = String(s.symbol).toLowerCase();
    if (sym !== needle && !sym.includes(needle)) continue;
    hits.push({
      path: s.path,
      score: sym === needle ? 1 : 0.7,
      match: 'symbol',
      symbol: s.symbol,
      kind: s.kind,
      hash: s.hash,
      segmentId: s.id,
      preview: s.preview,
      _exact: sym === needle ? 0 : 1,
    });
  }

  if (!hits.length) {
    for (const s of store.symbols) {
      if (pathFilter && normalizePath(s.path) !== pathFilter) continue;
      const sym = String(s.symbol).toLowerCase();
      if (sym !== needle && !sym.includes(needle)) continue;
      hits.push({
        path: s.path,
        score: sym === needle ? 1 : 0.6,
        match: 'symbol',
        symbol: s.symbol,
        kind: s.kind,
        hash: s.hash,
        preview: String(s.context || '').slice(0, 160),
        _exact: sym === needle ? 0 : 1,
      });
    }
  }

  hits.sort((a, b) => a._exact - b._exact || b.score - a.score);
  let top = hits.slice(0, limit);
  let staleCandidates = 0;
  const validated = [];
  for (const r of top) {
    const disk = diskHash(r.path);
    if (disk === null || disk !== r.hash) {
      staleCandidates++;
      continue;
    }
    const { _exact, ...rest } = r;
    validated.push(rest);
  }
  if (!validated.length && staleCandidates > 0) {
    return {
      status: 'stale',
      mode: 'symbol',
      results: [],
      staleCandidates,
      budget: budgetOf(0, { candidateLimit: limit, candidatesReturned: 0 }),
      fallback: FALLBACK_READ,
    };
  }
  if (!validated.length) {
    return {
      status: 'miss',
      mode: 'symbol',
      results: [],
      budget: budgetOf(0, { candidateLimit: limit, candidatesReturned: 0 }),
      fallback: FALLBACK_READ,
    };
  }
  const payload = { status: 'ok', mode: 'symbol', results: validated };
  return {
    ...payload,
    staleCandidates: staleCandidates || undefined,
    budget: budgetOf(jsonSize(payload), {
      candidateLimit: limit,
      candidatesReturned: validated.length,
    }),
  };
}

function outlineSearch(args) {
  const store = loadStore();
  const rawPath = String(args?.path ?? '').trim();
  if (!rawPath) {
    return {
      status: 'miss',
      mode: 'outline',
      budget: budgetOf(0),
      fallback: 'Provide path for outline mode. ' + FALLBACK_OUTLINE,
    };
  }
  const p = normalizePath(rawPath);
  if (!isUnderWorkspace(p)) {
    return {
      status: 'miss',
      mode: 'outline',
      path: p,
      blocks: [],
      budget: budgetOf(0),
      fallback: 'Path outside workspace root. ' + FALLBACK_OUTLINE,
    };
  }
  const limit = Math.min(Number(args?.limit ?? DEFAULT_OUTLINE_LIMIT) || DEFAULT_OUTLINE_LIMIT, 200);
  const maxDepth = Math.min(Number(args?.maxDepth ?? 1) || 1, 3);
  const segs = (store.segments || []).filter((s) => normalizePath(s.path) === p);
  if (!segs.length) {
    const hasFeature = store.features.some((f) => normalizePath(f.path) === p);
    return {
      status: hasFeature ? 'not_indexed' : 'miss',
      mode: 'outline',
      path: p,
      blocks: [],
      budget: budgetOf(0),
      fallback: FALLBACK_OUTLINE,
    };
  }
  const hash = segs[0].hash;
  const disk = diskHash(p);
  if (disk === null) {
    return {
      status: 'miss',
      mode: 'outline',
      path: p,
      hash,
      blocks: [],
      budget: budgetOf(0),
      fallback: FALLBACK_OUTLINE,
    };
  }
  const stale = disk !== hash;
  let blocksSrc = segs.filter((s) => s.kind !== 'file' && (s.depth ?? 1) <= maxDepth);
  blocksSrc = blocksSrc.slice(0, limit);
  const blocks = blocksSrc.map((s) => ({
    id: s.id,
    symbol: s.symbol,
    kind: s.kind,
    depth: s.depth,
    parentId: s.parentId,
    startLine: s.startLine,
    endLine: s.endLine,
    preview: s.preview,
    complete: stale ? false : s.complete,
    confidence: s.confidence,
    ...(stale ? { stale: true, snapshotHash: s.hash } : {}),
  }));
  const payload = {
    status: stale ? 'stale' : 'ok',
    mode: 'outline',
    path: p,
    hash: stale ? undefined : hash,
    blocks,
  };
  return {
    ...payload,
    budget: budgetOf(jsonSize(payload), {
      candidateLimit: limit,
      candidatesReturned: blocks.length,
    }),
    fallback: stale
      ? 'Outline is stale (disk hash changed). Do not use segmentId for extract; ' + FALLBACK_OUTLINE
      : undefined,
  };
}

/** Max items per batch tool call (keeps output bounded). */
const MAX_BATCH = 12;

function asStringArray(v) {
  if (v == null || v === '') return [];
  if (Array.isArray(v)) return v.map((x) => String(x ?? '').trim()).filter(Boolean);
  const s = String(v).trim();
  return s ? [s] : [];
}

function batchWrap(mode, items) {
  const sliced = items.slice(0, MAX_BATCH);
  return {
    status: 'ok',
    batch: true,
    mode,
    count: sliced.length,
    truncated: items.length > MAX_BATCH || undefined,
    items: sliced,
  };
}

function wciSearch(args) {
  const mode =
    args?.mode ||
    ((args?.path || (Array.isArray(args?.paths) && args.paths.length)) &&
    !args?.query &&
    !(Array.isArray(args?.queries) && args.queries.length)
      ? 'outline'
      : 'discover');

  if (mode === 'outline') {
    const pathsArr = asStringArray(args?.paths);
    const paths = pathsArr.length ? pathsArr : asStringArray(args?.path);
    if (!paths.length) return outlineSearch(args);
    if (paths.length === 1) return outlineSearch({ ...args, path: paths[0] });
    return batchWrap(
      'outline',
      paths.map((path) => outlineSearch({ ...args, path, paths: undefined })),
    );
  }

  if (mode === 'symbol') {
    const queriesArr = asStringArray(args?.queries);
    const queries = queriesArr.length
      ? queriesArr
      : asStringArray(args?.query ?? args?.symbol);
    if (!queries.length) return symbolSearch(args);
    if (queries.length === 1) return symbolSearch({ ...args, query: queries[0] });
    return batchWrap(
      'symbol',
      queries.map((query) =>
        symbolSearch({ ...args, query, queries: undefined, symbol: undefined }),
      ),
    );
  }

  // discover
  {
    const queriesArr = asStringArray(args?.queries);
    const queries = queriesArr.length ? queriesArr : asStringArray(args?.query);
    if (!queries.length) return discoverSearch(args);
    if (queries.length === 1) return discoverSearch({ ...args, query: queries[0] });
    return batchWrap(
      'discover',
      queries.map((query) => discoverSearch({ ...args, query, queries: undefined })),
    );
  }
}

function wciExtract(args) {
  // Batch: items[] or segmentIds[]
  let targets = [];
  if (Array.isArray(args?.items) && args.items.length) {
    targets = args.items.map((it) =>
      typeof it === 'string'
        ? { segmentId: it }
        : {
            segmentId: it?.segmentId,
            path: it?.path,
            symbol: it?.symbol,
            maxChars: it?.maxChars ?? args?.maxChars,
          },
    );
  } else if (Array.isArray(args?.segmentIds) && args.segmentIds.length) {
    targets = args.segmentIds.map((id) => ({ segmentId: String(id) }));
  } else {
    targets = [args];
  }
  if (targets.length > 1) {
    return batchWrap(
      'extract',
      targets
        .slice(0, MAX_BATCH)
        .map((t) => wciExtractOne({ maxChars: args?.maxChars, ...t })),
    );
  }
  return wciExtractOne(targets[0] || args);
}

function wciExtractOne(args) {
  const store = loadStore();
  const maxChars = Math.min(
    Math.max(1, Number(args?.maxChars ?? DEFAULT_EXTRACT_MAX_CHARS) || DEFAULT_EXTRACT_MAX_CHARS),
    MAX_EXTRACT_MAX_CHARS,
  );
  const segs = store.segments || [];
  let segment;

  if (args?.segmentId) {
    segment = segs.find((s) => s.id === args.segmentId);
    if (!segment) {
      return { status: 'miss', fallback: FALLBACK_READ, budget: budgetOf(0, { maxChars }) };
    }
  } else if (args?.path && args?.symbol) {
    const p = normalizePath(String(args.path));
    if (!isUnderWorkspace(p)) {
      return {
        status: 'miss',
        path: p,
        fallback: 'Path outside workspace root. ' + FALLBACK_READ,
        budget: budgetOf(0, { maxChars }),
      };
    }
    const needle = String(args.symbol).toLowerCase();
    const matches = segs.filter(
      (s) =>
        normalizePath(s.path) === p &&
        s.symbol &&
        String(s.symbol).toLowerCase() === needle &&
        s.kind !== 'file',
    );
    if (!matches.length) {
      return { status: 'miss', path: p, fallback: FALLBACK_READ, budget: budgetOf(0, { maxChars }) };
    }
    if (matches.length > 1) {
      return {
        status: 'ambiguous',
        path: p,
        candidates: matches.map((m) => ({
          id: m.id,
          path: m.path,
          symbol: m.symbol,
          kind: m.kind,
          startLine: m.startLine,
        })),
        fallback: 'Call wci_search(mode: "outline", path) then extract by segmentId.',
        budget: budgetOf(0, { maxChars }),
      };
    }
    segment = matches[0];
  } else {
    return {
      status: 'miss',
      fallback: 'Provide segmentId or path+symbol. ' + FALLBACK_READ,
      budget: budgetOf(0, { maxChars }),
    };
  }

  const meta = {
    id: segment.id,
    symbol: segment.symbol,
    kind: segment.kind,
    startLine: segment.startLine,
    endLine: segment.endLine,
    complete: segment.complete,
    confidence: segment.confidence,
  };

  // Reject poisoned segment paths that escape the workspace (§8.3 / §13)
  if (!isUnderWorkspace(segment.path)) {
    return {
      status: 'miss',
      path: segment.path,
      segment: meta,
      fallback: 'Segment path outside workspace root; refusing extract. ' + FALLBACK_READ,
      budget: budgetOf(0, { maxChars }),
    };
  }

  const disk = diskHash(segment.path);
  if (disk === null) {
    return {
      status: 'miss',
      path: segment.path,
      segment: meta,
      fallback: FALLBACK_READ,
      budget: budgetOf(0, { maxChars }),
    };
  }
  if (disk !== segment.hash) {
    return {
      status: 'stale',
      path: segment.path,
      segment: { ...meta, complete: false },
      hash: disk,
      fallback: 'Index hash differs from disk. Do not use cached offsets. ' + FALLBACK_READ,
      budget: budgetOf(0, { maxChars }),
    };
  }

  if (!segment.complete) {
    return {
      status: 'partial',
      path: segment.path,
      segment: meta,
      hash: segment.hash,
      fallback: 'Segment is incomplete; ' + FALLBACK_READ,
      budget: budgetOf(0, { maxChars }),
    };
  }

  const contentFull = readFullText(segment.path);
  if (contentFull === null) {
    return {
      status: 'miss',
      path: segment.path,
      segment: meta,
      fallback: FALLBACK_READ,
      budget: budgetOf(0, { maxChars }),
    };
  }
  const liveHash = sha256Text(contentFull);
  if (liveHash !== segment.hash) {
    return {
      status: 'stale',
      path: segment.path,
      segment: { ...meta, complete: false },
      hash: liveHash,
      fallback: 'Content changed during extract. ' + FALLBACK_READ,
      budget: budgetOf(0, { maxChars }),
    };
  }

  if (
    segment.startOffset < 0 ||
    segment.endOffset > contentFull.length ||
    segment.startOffset >= segment.endOffset
  ) {
    return {
      status: 'partial',
      path: segment.path,
      segment: { ...meta, complete: false },
      hash: liveHash,
      fallback: 'Segment offsets out of range. ' + FALLBACK_READ,
      budget: budgetOf(0, { maxChars }),
    };
  }

  let content = contentFull.slice(segment.startOffset, segment.endOffset);
  let contentTruncated = false;
  if (content.length > maxChars) {
    content = content.slice(0, maxChars);
    contentTruncated = true;
  }
  if (content.length > DEFAULT_TOOL_OUTPUT_CHARS) {
    content = content.slice(0, DEFAULT_TOOL_OUTPUT_CHARS);
    contentTruncated = true;
  }

  return {
    status: contentTruncated ? 'partial' : 'ok',
    path: segment.path,
    segment: {
      ...meta,
      complete: contentTruncated ? false : meta.complete,
    },
    content,
    contentTruncated: contentTruncated || undefined,
    hash: liveHash,
    budget: budgetOf(content.length, { maxChars, truncated: contentTruncated }),
    fallback: contentTruncated
      ? 'Content truncated by budget; re-call with larger maxChars or use read_text_file.'
      : undefined,
  };
}

function queryHistoryRelated(cooccurrence, pathNorm, limit, minScore) {
  const out = [];
  for (const e of cooccurrence) {
    const src = normalizePath(e.source);
    const tgt = normalizePath(e.target);
    let other;
    if (src === pathNorm) other = e.target;
    else if (tgt === pathNorm) other = e.source;
    if (!other) continue;
    if ((e.weight ?? 0) < minScore) continue;
    out.push({
      path: other,
      score: e.weight ?? 0,
      coReadCount: e.count ?? 0,
    });
  }
  out.sort((a, b) => b.score - a.score || b.coReadCount - a.coReadCount);
  return out.slice(0, limit);
}

function collectRelatedSeeds(args) {
  const raw = [];
  for (const p of asStringArray(args?.paths)) {
    if (p) raw.push(p);
  }
  const single = String(args?.path ?? '').trim();
  if (single) raw.push(single);
  const seen = new Set();
  const out = [];
  for (const p of raw) {
    const n = normalizePath(p);
    if (!n || seen.has(n)) continue;
    seen.add(n);
    out.push(n);
    if (out.length >= MAX_RELATED_SEEDS) break;
  }
  return out;
}

function buildRelationAdjacency(relations) {
  const map = new Map();
  const add = (from, edge) => {
    const arr = map.get(from);
    if (arr) arr.push(edge);
    else map.set(from, [edge]);
  };
  for (const r of relations || []) {
    if (!r.resolved || !r.targetPath) continue;
    const src = normalizePath(r.sourcePath);
    const tgt = normalizePath(r.targetPath);
    if (!src || !tgt || src === tgt) continue;
    add(src, {
      other: tgt,
      direction: 'outgoing',
      kind: r.kind,
      line: r.line,
      resolved: true,
      targetRaw: r.targetRaw,
      recordSourcePath: src,
      hash: r.hash,
    });
    add(tgt, {
      other: src,
      direction: 'incoming',
      kind: r.kind,
      line: r.line,
      resolved: true,
      targetRaw: r.targetRaw,
      recordSourcePath: src,
      hash: r.hash,
    });
  }
  return map;
}

function wciRelated(args) {
  const mode = args?.mode === 'impact' ? 'impact' : 'neighbors';
  const seeds = collectRelatedSeeds(args);
  if (!seeds.length) {
    return {
      status: 'miss',
      path: '',
      mode,
      seedPaths: [],
      relations: [],
      fallback: FALLBACK_READ,
    };
  }
  if (mode === 'impact') {
    return wciRelatedImpact(args, seeds);
  }
  // neighbors: multi-path → independent batch (legacy)
  if (seeds.length > 1) {
    return batchWrap(
      'related',
      seeds.map((path) => wciRelatedNeighbors({ ...args, path, paths: undefined, mode: 'neighbors' })),
    );
  }
  return wciRelatedNeighbors({ ...args, path: seeds[0], paths: undefined, mode: 'neighbors' });
}

function wciRelatedNeighbors(args) {
  const store = loadStore();
  const rawPath = String(args?.path ?? '').trim();
  if (!rawPath) {
    return {
      status: 'miss',
      path: '',
      mode: 'neighbors',
      seedPaths: [],
      relations: [],
      fallback: FALLBACK_READ,
    };
  }
  const p = normalizePath(rawPath);
  const direction = args?.direction || 'both';
  const include = Array.isArray(args?.include) ? args.include : ['static', 'history'];
  const depth = Math.min(
    Math.max(1, Number(args?.depth ?? DEFAULT_RELATION_DEPTH) || DEFAULT_RELATION_DEPTH),
    MAX_RELATION_DEPTH,
  );
  const limit = Math.min(Number(args?.limit ?? 20) || 20, 50);
  const minScore = args?.minScore != null ? Number(args.minScore) : 0.3;

  const relations = [];
  const seen = new Set();
  const push = (hit) => {
    const key = `${hit.source}|${hit.path}|${hit.kind}|${hit.direction || ''}`;
    if (seen.has(key)) return;
    seen.add(key);
    relations.push(hit);
  };

  if (include.includes('static')) {
    const rels = store.relations || [];
    const frontier = new Map([[p, 0]]);
    const visited = new Set([p]);
    while (frontier.size && relations.length < limit) {
      const next = new Map();
      for (const [cur, d] of frontier) {
        if (d >= depth) continue;
        for (const r of rels) {
          const src = normalizePath(r.sourcePath);
          const tgt = r.targetPath ? normalizePath(r.targetPath) : undefined;
          let other;
          let dir;
          if ((direction === 'outgoing' || direction === 'both') && src === cur && tgt) {
            other = tgt;
            dir = 'outgoing';
          } else if ((direction === 'incoming' || direction === 'both') && tgt === cur) {
            other = src;
            dir = 'incoming';
          } else if ((direction === 'outgoing' || direction === 'both') && src === cur && !tgt) {
            let stale = false;
            const disk = diskHash(src);
            if (disk !== null && disk !== r.hash) stale = true;
            push({
              path: r.targetRaw,
              source: 'static',
              kind: r.kind,
              direction: 'outgoing',
              line: r.line,
              resolved: false,
              targetRaw: r.targetRaw,
              stale: stale || undefined,
            });
            continue;
          }
          if (!other) continue;
          let stale = false;
          const disk = diskHash(src);
          if (disk !== null && disk !== r.hash) stale = true;
          push({
            path: other,
            source: 'static',
            kind: r.kind,
            direction: dir,
            line: r.line,
            resolved: r.resolved,
            targetRaw: r.targetRaw,
            stale: stale || undefined,
          });
          if (!visited.has(other) && d + 1 < depth) {
            visited.add(other);
            next.set(other, d + 1);
          }
        }
      }
      frontier.clear();
      for (const [k, v] of next) frontier.set(k, v);
    }
  }

  if (include.includes('history')) {
    const hist = queryHistoryRelated(store.cooccurrence, p, limit, minScore);
    for (const h of hist) {
      if (relations.length >= limit * 2) break;
      push({
        path: h.path,
        source: 'history',
        kind: 'co-read',
        score: h.score,
        coReadCount: h.coReadCount,
      });
    }
  }

  const sliced = relations.slice(0, limit);
  if (!sliced.length) {
    return {
      status: 'miss',
      path: p,
      mode: 'neighbors',
      seedPaths: [p],
      relations: [],
      budget: budgetOf(0),
      fallback: FALLBACK_READ,
    };
  }
  const payload = {
    status: 'ok',
    path: p,
    mode: 'neighbors',
    seedPaths: [p],
    relations: sliced,
  };
  return {
    ...payload,
    budget: budgetOf(jsonSize(payload), {
      candidatesReturned: sliced.length,
      candidateLimit: limit,
    }),
  };
}

function wciRelatedImpact(args, seeds) {
  const store = loadStore();
  const direction = args?.direction || 'both';
  const include = Array.isArray(args?.include) ? args.include : ['static'];
  const depth = Math.min(
    Math.max(1, Number(args?.depth ?? DEFAULT_IMPACT_DEPTH) || DEFAULT_IMPACT_DEPTH),
    MAX_IMPACT_DEPTH,
  );
  const limit = Math.min(
    Math.max(1, Number(args?.limit ?? DEFAULT_IMPACT_LIMIT) || DEFAULT_IMPACT_LIMIT),
    MAX_IMPACT_LIMIT,
  );
  const minScore = args?.minScore != null ? Number(args.minScore) : 0.3;
  const primaryPath = seeds[0] || '';

  if (!include.includes('static')) {
    return {
      status: 'miss',
      path: primaryPath,
      mode: 'impact',
      seedPaths: seeds,
      relations: [],
      budget: budgetOf(0),
      fallback: 'impact mode requires static channel (include static). ' + FALLBACK_READ,
    };
  }

  const adj = buildRelationAdjacency(store.relations);
  const seedSet = new Set(seeds);
  const visited = new Set(seeds);
  const queue = seeds.map((s) => ({ path: s, dist: 0 }));
  const relations = [];
  let truncated = false;
  let qi = 0;

  while (qi < queue.length) {
    const { path: cur, dist: d } = queue[qi++];
    if (d >= depth) continue;
    const edges = adj.get(cur);
    if (!edges || !edges.length) continue;
    for (const e of edges) {
      if (direction !== 'both' && direction !== e.direction) continue;
      const other = e.other;
      if (seedSet.has(other) || visited.has(other)) continue;
      visited.add(other);
      let stale = false;
      const disk = diskHash(e.recordSourcePath);
      if (disk !== null && disk !== e.hash) stale = true;
      const hopDist = d + 1;
      if (relations.length >= limit) {
        truncated = true;
        break;
      }
      relations.push({
        path: other,
        source: 'static',
        kind: e.kind,
        direction: e.direction,
        line: e.line,
        resolved: true,
        targetRaw: e.targetRaw,
        stale: stale || undefined,
        distance: hopDist,
        via: [{ kind: e.kind, line: e.line, from: cur }],
      });
      if (hopDist < depth) queue.push({ path: other, dist: hopDist });
    }
    if (truncated) break;
  }

  if (include.includes('history') && relations.length) {
    const boost = new Map();
    for (const seed of seeds) {
      const hist = queryHistoryRelated(store.cooccurrence, seed, limit, minScore);
      for (const h of hist) {
        const np = normalizePath(h.path);
        const prev = boost.get(np);
        if (!prev || h.score > prev.score) {
          boost.set(np, { score: h.score, coReadCount: h.coReadCount });
        }
      }
    }
    for (const hit of relations) {
      const b = boost.get(normalizePath(hit.path));
      if (b) {
        hit.score = b.score;
        hit.coReadCount = b.coReadCount;
      }
    }
  }

  relations.sort((a, b) => {
    const da = a.distance ?? 99;
    const db = b.distance ?? 99;
    if (da !== db) return da - db;
    if ((b.score ?? 0) !== (a.score ?? 0)) return (b.score ?? 0) - (a.score ?? 0);
    return String(a.path).localeCompare(String(b.path));
  });

  const anySeedLinked = seeds.some((s) => (adj.get(s) || []).length > 0);
  if (!relations.length) {
    return {
      status: 'miss',
      path: primaryPath,
      mode: 'impact',
      seedPaths: seeds,
      relations: [],
      truncated: truncated || undefined,
      budget: budgetOf(0),
      fallback:
        (anySeedLinked
          ? 'No impacted neighbors within depth/direction. '
          : 'Sparse or partial graph (seeds have no resolved static edges). ') + FALLBACK_READ,
    };
  }

  const status = truncated ? 'partial' : 'ok';
  const payload = {
    status,
    path: primaryPath,
    mode: 'impact',
    seedPaths: seeds,
    relations,
    truncated: truncated || undefined,
  };
  return {
    ...payload,
    budget: budgetOf(jsonSize(payload), {
      candidatesReturned: relations.length,
      candidateLimit: limit,
      truncated: truncated || undefined,
    }),
    fallback: truncated
      ? 'Result truncated by limit; raise limit or narrow seeds. ' + FALLBACK_READ
      : undefined,
  };
}

const TOOLS = [
  {
    name: 'wci_search',
    description:
      'WCI-S discover / symbol / outline. Protocol: (1) mode=discover with query|queries to find candidate files; ' +
      '(2) mode=symbol with query|queries to locate definitions and segmentId; ' +
      '(3) mode=outline with path|paths to list extractable scopes before wci_extract. ' +
      'Batch: pass queries[] or paths[] (max 12) to run multiple searches in one call; response has batch:true and items[]. ' +
      'Prefer this before workspace-wide grep. Returns metadata and previews only — not full file bodies. ' +
      'If status is empty/miss/stale/not_indexed, fall back to normal search/read tools.',
    inputSchema: {
      type: 'object',
      properties: {
        mode: {
          type: 'string',
          enum: ['discover', 'symbol', 'outline'],
          description: 'discover (default) | symbol | outline',
        },
        query: { type: 'string', description: 'Single query for discover/symbol.' },
        queries: {
          type: 'array',
          items: { type: 'string' },
          description: 'Batch discover/symbol queries (max 12). Prefer over multiple tool calls.',
        },
        path: { type: 'string', description: 'Single path for outline; optional filter for symbol.' },
        paths: {
          type: 'array',
          items: { type: 'string' },
          description: 'Batch outline paths (max 12).',
        },
        pathPrefix: { type: 'string', description: 'Optional path prefix filter for discover.' },
        language: { type: 'string', description: 'Optional language filter.' },
        maxDepth: { type: 'number', description: 'Outline max depth (default 1, max 3).' },
        limit: {
          type: 'number',
          description: 'Max results per query (discover/symbol default 10; outline default 80).',
        },
      },
    },
  },
  {
    name: 'wci_extract',
    description:
      'Extract complete code scope(s) by segmentId (preferred) or unique path+symbol. ' +
      'Batch: items[{segmentId}|{path,symbol}] or segmentIds[] (max 12) in one call → batch:true + items[]. ' +
      'Validates live disk hash before slicing; never returns content via stale offsets. ' +
      'If status is stale/partial/ambiguous/miss, use normal read_text_file.',
    inputSchema: {
      type: 'object',
      properties: {
        segmentId: { type: 'string', description: 'Segment id from wci_search outline/symbol.' },
        segmentIds: {
          type: 'array',
          items: { type: 'string' },
          description: 'Batch segment ids (max 12).',
        },
        path: { type: 'string', description: 'File path when using path+symbol.' },
        symbol: { type: 'string', description: 'Symbol name when path is unique for that symbol.' },
        items: {
          type: 'array',
          description: 'Batch extract targets: {segmentId} or {path,symbol}[, maxChars].',
          items: {
            type: 'object',
            properties: {
              segmentId: { type: 'string' },
              path: { type: 'string' },
              symbol: { type: 'string' },
              maxChars: { type: 'number' },
            },
          },
        },
        maxChars: { type: 'number', description: 'Max content chars per item (default 12000, max 24000).' },
      },
    },
  },
  {
    name: 'wci_related',
    description:
      'Recommend related files via static imports and/or historical co-read graph. ' +
      'mode=neighbors (default): dual-channel recommend; paths[] batches independently. ' +
      'mode=impact: multi-seed static BFS with distance/via (for multi-file change fan-in/out); ' +
      'pass path or paths as seeds (from git status etc.); history only score-boosts hits. ' +
      'Not a call-graph proof. If status is miss/partial, fall back to grep/read.',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'Single absolute or workspace-relative file path.' },
        paths: {
          type: 'array',
          items: { type: 'string' },
          description:
            'Batch of paths (max 12). neighbors: independent items. impact: unified multi-source BFS seeds.',
        },
        mode: {
          type: 'string',
          enum: ['neighbors', 'impact'],
          description: 'neighbors (default) or impact multi-seed BFS.',
        },
        direction: {
          type: 'string',
          enum: ['outgoing', 'incoming', 'both'],
          description: 'Static relation direction (default both).',
        },
        include: {
          type: 'array',
          items: { type: 'string', enum: ['static', 'history'] },
          description:
            "Channels. neighbors default ['static','history']; impact default ['static'] (history=score boost only).",
        },
        depth: {
          type: 'number',
          description: 'Static hop depth (neighbors default 1 max 2; impact default 2 max 3).',
        },
        limit: {
          type: 'number',
          description: 'Max results (neighbors default 20; impact default 30 max 80).',
        },
        minScore: { type: 'number', description: 'Min history co-read score 0..1 (default 0.3).' },
      },
    },
  },
];

function respond(id, result) {
  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\n');
}

function respondError(id, code, message) {
  process.stdout.write(
    JSON.stringify({ jsonrpc: '2.0', id, error: { code, message } }) + '\n',
  );
}

function toolResult(data) {
  return {
    content: [{ type: 'text', text: JSON.stringify(data, null, 2) }],
  };
}

/**
 * Thin-client forward: one tool call → POST {bridge}/call. Returns the RAW
 * tool payload body (same top-level fields the local implementation above
 * produces); the caller wraps it with toolResult() exactly like local mode.
 */
function postCall(name, args) {
  return new Promise((resolve, reject) => {
    if (!BRIDGED) {
      reject(new Error('loopback bridge coords missing'));
      return;
    }
    // 单次 settle：req.destroy()（timeout）会同步/随后触发 'error'，谁先到谁赢，
    // 防止已 resolve 的成功体被迟到的 error 覆盖（与 workers-mcp.mjs 同款闩锁）。
    let settled = false;
    const onceResolve = (v) => { if (!settled) { settled = true; resolve(v); } };
    const onceReject = (e) => { if (!settled) { settled = true; reject(e); } };
    const url = new URL(BRIDGE_URL + '/call');
    const body = JSON.stringify({ name, arguments: { ...args, cwd: CWD } });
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
          Authorization: `Bearer ${BRIDGE_TOKEN}`,
          // Thin client: one request per tool call over the loopback.
          Connection: 'close',
        },
        timeout: 60000,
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
      onceReject(new Error(`wci bridge timeout after 60000ms`));
    });
    req.write(body);
    req.end();
  });
}

async function handle(msg) {
  if (!msg || typeof msg !== 'object') return;
  const { id, method, params } = msg;

  if (id === undefined || id === null) {
    if (method === 'notifications/initialized' || method === 'initialized') return;
    return;
  }

  try {
    if (method === 'initialize') {
      respond(id, {
        protocolVersion: params?.protocolVersion || '2024-11-05',
        capabilities: { tools: {} },
        serverInfo: { name: 'chatacp-wci', version: '2.1.0' },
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
      try {
        let data;
        if (name === 'wci_search') {
          data = BRIDGED ? await postCall(name, args) : wciSearch(args);
        } else if (name === 'wci_extract') {
          data = BRIDGED ? await postCall(name, args) : wciExtract(args);
        } else if (name === 'wci_related') {
          data = BRIDGED ? await postCall(name, args) : wciRelated(args);
        } else {
          respond(id, {
            content: [{ type: 'text', text: `Unknown tool: ${name}` }],
            isError: true,
          });
          return;
        }
        // Bridged mode can fail inside the host before producing a tool body
        // (cwd outside workspace, INTERNAL …): surface those as isError instead
        // of wrapping {"ok":false,error} into an apparently-successful result
        // (parity with context-mcp / view-image thin clients).
        if (BRIDGED && data && data.ok === false) {
          respond(id, {
            content: [{ type: 'text', text: JSON.stringify(data, null, 2) }],
            isError: true,
          });
          return;
        }
        respond(id, toolResult(data));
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

log(`ready cwd=${CWD} wci=${WCI_DIR} bridge=${BRIDGED ? 'forward' : 'local'}`);
