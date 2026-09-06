// Markdown 渲染：marked + DOMPurify（设计文档 §12.3）+ B4 增强：
//   - highlight.js 语言子集（js/ts/python/cs/cpp/java/go/rust/json/yaml/xml/css/sql/bash/shell/markdown/diff/ini/powershell）
//   - mermaid 围栏 → <div class="mermaid"> 懒加载渲染（回合结束后执行，避免流式中途跑）
//   - mathjax 公式懒加载（仅当文本含 $…$ / $$…$$ / \(…\) 时动态 import 并 typeset）
//   - 宽表格包 .md-table-wrap（overflow-x:auto）
// 渲染结果按源文本缓存（流式快照反复合并同一文本时不重复 sanitize）。

import DOMPurify from 'dompurify';
import { marked } from 'marked';
import hljs from 'highlight.js/lib/core';
import javascript from 'highlight.js/lib/languages/javascript';
import typescript from 'highlight.js/lib/languages/typescript';
import python from 'highlight.js/lib/languages/python';
import csharp from 'highlight.js/lib/languages/csharp';
import cpp from 'highlight.js/lib/languages/cpp';
import java from 'highlight.js/lib/languages/java';
import go from 'highlight.js/lib/languages/go';
import rust from 'highlight.js/lib/languages/rust';
import json from 'highlight.js/lib/languages/json';
import yaml from 'highlight.js/lib/languages/yaml';
import xml from 'highlight.js/lib/languages/xml';
import css from 'highlight.js/lib/languages/css';
import sql from 'highlight.js/lib/languages/sql';
import bash from 'highlight.js/lib/languages/bash';
import shell from 'highlight.js/lib/languages/shell';
import markdownLang from 'highlight.js/lib/languages/markdown';
import diff from 'highlight.js/lib/languages/diff';
import ini from 'highlight.js/lib/languages/ini';
import powershell from 'highlight.js/lib/languages/powershell';

hljs.registerLanguage('javascript', javascript);
hljs.registerLanguage('typescript', typescript);
hljs.registerLanguage('python', python);
hljs.registerLanguage('csharp', csharp);
hljs.registerLanguage('cpp', cpp);
hljs.registerLanguage('java', java);
hljs.registerLanguage('go', go);
hljs.registerLanguage('rust', rust);
hljs.registerLanguage('json', json);
hljs.registerLanguage('yaml', yaml);
hljs.registerLanguage('xml', xml);
hljs.registerLanguage('css', css);
hljs.registerLanguage('sql', sql);
hljs.registerLanguage('bash', bash);
hljs.registerLanguage('shell', shell);
hljs.registerLanguage('markdown', markdownLang);
hljs.registerLanguage('diff', diff);
hljs.registerLanguage('ini', ini);
hljs.registerLanguage('powershell', powershell);

marked.setOptions({ gfm: true, breaks: true });

const renderer = new marked.Renderer();

// 代码块：mermaid → 占位 div（懒加载渲染）；已知语言 → hljs 高亮；其余转义。
// pre 带 data-lang（D6：CSS 左上角语言标签；plaintext/空不显示）。
renderer.code = (token) => {
  const lang = (token.lang || '').toLowerCase();
  const raw = token.text.replace(/\n$/, '');
  if (lang === 'mermaid') {
    return `<div class="mermaid">${escapeHtml(raw)}</div>`;
  }
  if (lang && hljs.getLanguage(lang)) {
    try {
      const { value } = hljs.highlight(raw, { language: lang, ignoreIllegals: true });
      return `<pre data-lang="${escapeHtml(lang)}"><code class="language-${lang} hljs">${value}</code></pre>`;
    } catch {
      /* fallthrough 到转义输出 */
    }
  }
  return `<pre data-lang="${escapeHtml(lang || '')}"><code class="language-${lang || 'plaintext'}">${escapeHtml(raw)}</code></pre>`;
};

// 宽表格：外包 .md-table-wrap（overflow-x:auto，避免溢出阅读列）。
renderer.table = (token) => {
  const head = token.header
    .map((cell) => `<th>${cell.text}</th>`)
    .join('');
  const body = token.rows
    .map((row) => `<tr>${row.map((cell) => `<td>${cell.text}</td>`).join('')}</tr>`)
    .join('');
  return `<div class="md-table-wrap"><table><thead><tr>${head}</tr></thead><tbody>${body}</tbody></table></div>`;
};

marked.use({ renderer });

// 链接一律新标签打开。
DOMPurify.addHook('afterSanitizeAttributes', (node) => {
  if (node.tagName === 'A') {
    node.setAttribute('target', '_blank');
    node.setAttribute('rel', 'noopener noreferrer');
  }
});

const cache = new Map<string, string>();
const CACHE_MAX = 300;

function cacheGet(text: string): string | undefined {
  return cache.get(text);
}

function cachePut(text: string, html: string): void {
  if (cache.size >= CACHE_MAX) {
    const first = cache.keys().next().value;
    if (first !== undefined) cache.delete(first);
  }
  cache.set(text, html);
}

/** 渲染 markdown → 消毒后的 HTML。空文本返回空串。 */
export function renderMarkdown(text: string | undefined | null): string {
  const src = String(text ?? '');
  if (!src.trim()) return '';
  const hit = cacheGet(src);
  if (hit !== undefined) return hit;
  let html: string;
  try {
    html = marked.parse(src, { async: false });
  } catch {
    html = '';
  }
  const safe = DOMPurify.sanitize(html, {
    ADD_ATTR: ['target', 'rel'],
    FORBID_TAGS: ['style'],
  });
  cachePut(src, safe);
  return safe;
}

/** 转义纯文本展示（gutter / 详情等）。 */
export function escapeHtml(s: string): string {
  return String(s ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

/** 长代码窗帘折叠阈值（超过则默认折叠；ChatACP 500px 语义换成行数便于判断）。 */
const TALL_CODE_LINES = 26;

/**
 * 为容器内的代码块（pre）注入 copy 按钮（幂等）+ T3 长代码窗帘折叠（仅非流式）。
 * 流式重渲染后对同一容器重复调用安全；折叠状态随 DOM 重建重置（历史消息 DOM 稳定不重置）。
 */
export function enhanceCodeBlocks(container: HTMLElement, streaming = false): void {
  const pres = container.querySelectorAll('pre');
  for (const pre of pres) {
    if (!pre.querySelector('.wcs-copy-btn')) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'wcs-copy-btn';
      btn.title = '复制代码';
      btn.setAttribute('aria-label', '复制代码');
      btn.innerHTML =
        '<svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">' +
        '<rect x="5.5" y="5.5" width="8" height="8" rx="1.5" stroke="currentColor" stroke-width="1.4"/>' +
        '<path d="M10.5 5.5v-2a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2" stroke="currentColor" stroke-width="1.4"/>' +
        '</svg>';
      btn.addEventListener('click', async () => {
        const code = pre.querySelector('code')?.textContent ?? pre.textContent ?? '';
        try {
          await navigator.clipboard.writeText(code);
          btn.classList.add('done');
          window.setTimeout(() => btn.classList.remove('done'), 1200);
        } catch {
          /* clipboard 不可用（非安全上下文）时静默 */
        }
      });
      pre.appendChild(btn);
    }
    // T3：长代码窗帘折叠（流式中不注入——代码还在长，重置折叠会打扰阅读）
    if (!streaming && !pre.classList.contains('is-tall')) {
      const lineCount = (pre.querySelector('code')?.textContent ?? pre.textContent ?? '').split('\n').length;
      if (lineCount > TALL_CODE_LINES) {
        pre.classList.add('is-tall', 'collapsed');
        const exp = document.createElement('button');
        exp.type = 'button';
        exp.className = 'wcs-expand-btn';
        const total = lineCount.toLocaleString();
        const setText = (collapsed: boolean): void => {
          exp.textContent = collapsed ? `展开全部 ${total} 行` : '收起';
        };
        setText(true);
        exp.addEventListener('click', (ev) => {
          ev.stopPropagation();
          const collapsed = pre.classList.toggle('collapsed');
          setText(collapsed);
        });
        pre.appendChild(exp);
      }
    }
  }
}

// ── B4：mermaid / mathjax 懒加载 ─────────────────────────────────────

function containsMath(text: string): boolean {
  // FE-14：收紧误报——裸 `$…$` 要求定界符内侧非空白且不含换行（"价格 $5 与 $10"
  // 不再触发 MathJax 动态加载）；$$…$$ / \(…\) / \[…\] 保持宽松。
  if (/\\\[|\\\(|\$\$/.test(text)) return true;
  return /(^|[^\w$])\$(?!\s)([^$\n]+?)(?<!\s)\$(?![\w$])/.test(text);
}

/** 懒加载 mermaid 并渲染容器内未处理的 .mermaid 节点（失败静默保留源码）。 */
async function renderMermaid(container: HTMLElement): Promise<void> {
  const nodes = Array.from(container.querySelectorAll<HTMLElement>('div.mermaid')).filter(
    (n) => !n.querySelector('svg') && !n.dataset.mermaidDone,
  );
  if (!nodes.length) return;
  const mod = await import('mermaid');
  const mermaid = mod.default;
  const cs = getComputedStyle(document.documentElement);
  const v = (name: string, fb: string) => cs.getPropertyValue(name).trim() || fb;
  mermaid.initialize({
    startOnLoad: false,
    theme: 'base',
    themeVariables: {
      primaryColor: v('--wcs-alias-accent', '#4a9eff'),
      primaryTextColor: v('--wcs-alias-fg', '#d7dce2'),
      primaryBorderColor: v('--wcs-alias-accent', '#4a9eff'),
      lineColor: v('--wcs-alias-line-strong', '#8b949e'),
      textColor: v('--wcs-alias-fg', '#d7dce2'),
      fontSize: '13px',
    },
    securityLevel: 'strict',
  });
  try {
    await mermaid.run({ nodes });
  } catch {
    nodes.forEach((n) => {
      n.dataset.mermaidDone = '1';
    });
  }
}

let mathjaxReady: Promise<void> | null = null;

async function ensureMathJax(): Promise<void> {
  if (mathjaxReady) return mathjaxReady;
  mathjaxReady = (async () => {
    const w = window as unknown as {
      MathJax?: {
        tex?: { inlineMath: string[][]; displayMath: string[][] };
        options?: { skipHtmlTags: string[] };
        startup: { typeset: boolean; promise: Promise<void> };
        typesetPromise: (els: unknown[]) => Promise<void>;
      };
    };
    w.MathJax = {
      tex: {
        inlineMath: [['\\(', '\\)'], ['$', '$']],
        displayMath: [['\\[', '\\]'], ['$$', '$$']],
      },
      options: { skipHtmlTags: ['script', 'noscript', 'style', 'textarea', 'pre', 'code'] },
      startup: { typeset: false, promise: Promise.resolve() },
    } as typeof w.MathJax;
    await import('mathjax/tex-chtml.js');
    await w.MathJax!.startup.promise;
  })();
  return mathjaxReady;
}

/** 懒加载 mathjax 并对容器 typeset（幂等；重复调用无副作用）。 */
async function typesetMath(container: HTMLElement): Promise<void> {
  await ensureMathJax();
  const w = window as unknown as { MathJax?: { typesetPromise: (els: unknown[]) => Promise<void> } };
  if (!w.MathJax) return;
  await w.MathJax.typesetPromise([container]);
}

/**
 * 容器渲染后增强：代码 copy 按钮 + mermaid/mathjax 懒加载。
 * streaming 期间只做 copy 按钮（mermaid/mathjax 等回合结束再跑，避免流式中途出错）。
 */
export async function enhanceMarkdown(container: HTMLElement, streaming: boolean): Promise<void> {
  enhanceCodeBlocks(container, streaming);
  if (streaming) return;
  const text = container.textContent || '';
  const tasks: Promise<void>[] = [];
  if (container.querySelector('div.mermaid')) tasks.push(renderMermaid(container));
  if (containsMath(text)) tasks.push(typesetMath(container));
  await Promise.all(tasks);
}
