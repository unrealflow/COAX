// ─────────────────────────────────────────────────────────────────────────────
// Rhai 轻量 tokenizer（自 media/acp-workers/panel.js:410-449 移植）。
// pre 叠层高亮：关键字 / 内建变量 / API 函数 / 普通函数 / 变量 / 字符串 / 注释 / 数字。
// ─────────────────────────────────────────────────────────────────────────────

import { escapeHtml } from './markdown';

const RHAI_KEYWORDS = new Set([
  'let', 'const', 'fn', 'if', 'else', 'while', 'loop', 'do', 'for', 'in',
  'return', 'break', 'continue', 'switch', 'try', 'catch', 'throw',
  'true', 'false', 'private', 'import', 'export', 'as', 'type', 'global',
  'this', 'is', 'shared',
]);
const RHAI_BUILTINS = new Set(['meta', 'args']);
const RHAI_API_FNS = new Set([
  'agent', 'phase', 'complete', 'log', 'pause', 'await_user', 'sleep',
  'parallel', 'budget', 'write_scratch_file', 'read_scratch_file',
  'git_diff_since', 'telemetry_event', 'print',
]);

export function highlightRhai(src: string): string {
  const out: string[] = [];
  let i = 0;
  const n = src.length;
  const push = (text: string, cls: string | null) => {
    out.push(cls ? `<span class="${cls}">${escapeHtml(text)}</span>` : escapeHtml(text));
  };
  while (i < n) {
    const ch = src[i];
    if (ch === '/' && src[i + 1] === '/') {
      let j = src.indexOf('\n', i);
      if (j === -1) j = n;
      push(src.slice(i, j), 'tok-com');
      i = j;
      continue;
    }
    if (ch === '/' && src[i + 1] === '*') {
      let j = src.indexOf('*/', i + 2);
      j = j === -1 ? n : j + 2;
      push(src.slice(i, j), 'tok-com');
      i = j;
      continue;
    }
    if (ch === '"' || ch === "'") {
      let j = i + 1;
      while (j < n && src[j] !== ch && src[j] !== '\n') {
        if (src[j] === '\\') j++;
        j++;
      }
      j = Math.min(j + 1, n);
      push(src.slice(i, j), 'tok-str');
      i = j;
      continue;
    }
    if (ch === '`') {
      let j = i + 1;
      while (j < n && src[j] !== '`') {
        if (src[j] === '\\') j++;
        j++;
      }
      j = Math.min(j + 1, n);
      push(src.slice(i, j), 'tok-str');
      i = j;
      continue;
    }
    if (ch >= '0' && ch <= '9') {
      let j = i;
      while (j < n && /[0-9a-fA-FxXoObB._]/.test(src[j])) j++;
      push(src.slice(i, j), 'tok-num');
      i = j;
      continue;
    }
    if (/[A-Za-z_$]/.test(ch)) {
      let j = i;
      while (j < n && /[\w$]/.test(src[j])) j++;
      const word = src.slice(i, j);
      let k = j;
      while (k < n && /\s/.test(src[k])) k++;
      if (RHAI_KEYWORDS.has(word)) push(word, 'tok-kw');
      else if (RHAI_BUILTINS.has(word)) push(word, 'tok-builtin');
      else if (src[k] === '(') push(word, RHAI_API_FNS.has(word) ? 'tok-api' : 'tok-fn');
      else push(word, 'tok-var');
      i = j;
      continue;
    }
    if (/\s/.test(ch)) {
      let j = i;
      while (j < n && /\s/.test(src[j])) j++;
      out.push(src.slice(i, j));
      i = j;
      continue;
    }
    push(ch, null);
    i++;
  }
  return out.join('');
}
