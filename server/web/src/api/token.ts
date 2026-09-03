// ─────────────────────────────────────────────────────────────────────────────
// 面板 token 引导（设计文档 §8.1）：插件打开 http://127.0.0.1:P/#token=…
// 页面 JS 读 hash → localStorage('wcs_token') → history.replaceState 抹掉。
// ─────────────────────────────────────────────────────────────────────────────

const TOKEN_KEY = 'wcs_token';

/** 解析 location.hash 中的 #token=…（兼容 #token=xxx&foo 形式）。 */
function readHashToken(): string | null {
  const hash = window.location.hash || '';
  if (!hash.startsWith('#')) return null;
  const params = new URLSearchParams(hash.slice(1));
  const t = params.get('token');
  return t && t.trim() ? t.trim() : null;
}

export interface TokenBootResult {
  token: string | null;
  /** token 是否来自 URL hash（本次刚写入 localStorage）。 */
  fromHash: boolean;
}

/**
 * 启动期 token 解析：hash > localStorage。拿到 hash token 后立即抹掉 URL
 * （token 不入历史/地址栏，设计文档 §15.7）。
 */
export function resolveToken(): TokenBootResult {
  const fromHash = readHashToken();
  if (fromHash) {
    try {
      localStorage.setItem(TOKEN_KEY, fromHash);
    } catch {
      /* localStorage 不可用时本次会话仍可用 */
    }
    history.replaceState(null, '', window.location.pathname + window.location.search);
    return { token: fromHash, fromHash: true };
  }
  let saved: string | null = null;
  try {
    saved = localStorage.getItem(TOKEN_KEY);
  } catch {
    saved = null;
  }
  return { token: saved && saved.trim() ? saved.trim() : null, fromHash: false };
}

export function getToken(): string {
  try {
    return localStorage.getItem(TOKEN_KEY) || '';
  } catch {
    return '';
  }
}

export function hasToken(): boolean {
  return !!getToken();
}

export function clearToken(): void {
  try {
    localStorage.removeItem(TOKEN_KEY);
  } catch {
    /* ignore */
  }
}
