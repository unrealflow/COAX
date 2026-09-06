// ─────────────────────────────────────────────────────────────────────────────
// 主题（设计文档 §12.6 + v3 独立面板）：三层 CSS token（tokens.css 承载）+ 主题包层。
//
// 基础主题：dark / light（--wcs-static-* 两套色板，html[data-theme] 切换）。
// 主题包：~/.chatacp/theme-packs/<pack>/（Codex-Dream-Skin 包格式，资源共用）：
//   - theme.json  { schemaVersion, id, name, image?, appearance, art{focusX,focusY}, colors{10 色} }
//   - theme.css   [data-ds-part="…"] 部件 overlay（ChatACP classic shell 类名尽力命中）
//   - background.jpg|png（可选壁纸层）
// 应用 pack 时：
//   1) colors → 覆盖 --wcs-static-*（当前 data-theme 基座）+
//      注入 --chatacp-pack-*（ChatACP 包变量）与 --ds-theme-color-*（DreamSkin 变量）；
//   2) theme.css → <style id="wcs-theme-pack">，html 加 .wcs-theme-pack；
//   3) 背景图 → html[data-pack] 的 body::before 固定层（焦点 art.focusX/Y）。
// 不再依赖 VS Code 主题颜色（--vscode-* 全部不出现）。
// ─────────────────────────────────────────────────────────────────────────────

import { ref } from 'vue';
import { rpc } from '../api/rpc';

const THEME_KEY = 'wcs_theme';
const PACK_KEY = 'wcs_theme_pack';
const DENSITY_KEY = 'wcs_density';

/** C5：界面密度档位（主题弹窗切换；compact 收紧消息/侧栏/编辑器间距）。 */
export type ThemeDensity = 'comfortable' | 'standard' | 'compact';
let currentDensity: ThemeDensity = 'standard';

export function initDensity(): ThemeDensity {
  let saved: string | null = null;
  try {
    saved = localStorage.getItem(DENSITY_KEY);
  } catch {
    saved = null;
  }
  const d: ThemeDensity = saved === 'comfortable' || saved === 'compact' ? saved : 'standard';
  applyDensity(d);
  return d;
}

export function getDensity(): ThemeDensity {
  return currentDensity;
}

export function applyDensity(d: ThemeDensity): void {
  currentDensity = d;
  if (d === 'standard') delete document.documentElement.dataset.density;
  else document.documentElement.dataset.density = d;
  try {
    localStorage.setItem(DENSITY_KEY, d);
  } catch {
    /* ignore */
  }
}

// ── agents.json theme 块（与原 ChatACP 仓库共用 ~/.chatacp/agents.json，themePrefs.ts 同构）──

/** agents.json theme 块（ChatACP src/shared/agentConfig.ts ThemeAgentsJsonConfig）。 */
export interface ThemeAgentsJsonConfig {
  /** 面板包选择由 localStorage 覆盖（uiTheme 除外项）；此键仅作默认解析参考。 */
  uiTheme?: string;
  /** workers 面板专用主题 id；空则跟随 uiTheme。 */
  workersUiTheme?: string;
  themePackPath?: string;
  /** Pack ⇄ Classic 混合权重 0–1（所有控件色 + 壁纸强度）。 */
  imageWeight?: number;
  /** header / composer / 输入区玻璃填充 0–1。 */
  chromeOpacity?: number;
  /** 玻璃模糊半径 px。 */
  chromeBlur?: number;
  /** @deprecated 用 chromeOpacity */
  composerOpacity?: number;
  /** @deprecated 用 imageWeight */
  backgroundOpacity?: number;
  /** @deprecated 用 chromeBlur */
  composerBlur?: number;
}

export interface ThemeVisualPrefs {
  imageWeight: number;
  chromeOpacity: number;
  chromeBlurPx: number;
}

/** ChatACP themePrefs.ts DEFAULT_THEME_VISUAL_PREFS。 */
export const DEFAULT_THEME_VISUAL_PREFS: ThemeVisualPrefs = {
  imageWeight: 0.75,
  chromeOpacity: 0.55,
  chromeBlurPx: 16,
};

function clamp01(n: number, min = 0, max = 1): number {
  if (!Number.isFinite(n)) return min;
  return Math.min(max, Math.max(min, n));
}

function pickFirstNum(...vals: Array<number | undefined>): number {
  for (const v of vals) {
    if (typeof v === 'number' && Number.isFinite(v)) return v;
  }
  return 0;
}

/**
 * 归一视觉权重（ChatACP normalizeThemeVisualPrefs 移植）：
 * legacy 键 backgroundOpacity→imageWeight、composerOpacity→chromeOpacity、
 * composerBlur→chromeBlurPx；clamp01；blur 0–40 取整；默认 0.75/0.55/16。
 */
export function normalizeThemeVisualPrefs(
  partial?: Partial<ThemeAgentsJsonConfig> | null,
): ThemeVisualPrefs {
  const p = partial ?? {};
  const imageWeight = pickFirstNum(
    p.imageWeight,
    p.backgroundOpacity,
    DEFAULT_THEME_VISUAL_PREFS.imageWeight,
  );
  const chromeOpacity = pickFirstNum(
    p.chromeOpacity,
    p.composerOpacity,
    DEFAULT_THEME_VISUAL_PREFS.chromeOpacity,
  );
  const chromeBlurPx = pickFirstNum(
    p.chromeBlur,
    p.composerBlur,
    DEFAULT_THEME_VISUAL_PREFS.chromeBlurPx,
  );
  return {
    imageWeight: clamp01(imageWeight, 0, 1),
    chromeOpacity: clamp01(chromeOpacity, 0, 1),
    chromeBlurPx: Math.round(clamp01(chromeBlurPx, 0, 40)),
  };
}

export type ThemeName = 'dark' | 'light';

export interface ThemePackMeta {
  id: string;
  name: string;
  appearance: string;
  image: string | null;
  hasImage: boolean;
  focusX: number;
  focusY: number;
}

export interface ThemePackColors {
  background?: string;
  panel?: string;
  panelAlt?: string;
  accent?: string;
  accentAlt?: string;
  secondary?: string;
  highlight?: string;
  text?: string;
  muted?: string;
  line?: string;
}

/** FE-10：current 主题改为 ref —— 组件模板里的 getTheme() 随深浅色切换即时重渲染。 */
const currentRef = ref<ThemeName>('dark');
let currentPack: string | null = null;
let themePrefs: ThemeVisualPrefs = { ...DEFAULT_THEME_VISUAL_PREFS };
/** 基座色板快照（无 pack 覆盖时采集；applyPackDom 按 imageWeight 插值用）。 */
let baseStatic: Record<string, string> = {};
// 热同步去重：上次应用的视觉参数 / 上次跟随的包名（undefined = 尚未初始化）
let lastAppliedPrefsKey = '';
let lastFollowedPackId: string | null | undefined;

// ── 基础主题（dark / light）───────────────────────────────────────────────

export function initTheme(): ThemeName {
  let saved: string | null = null;
  try {
    saved = localStorage.getItem(THEME_KEY);
  } catch {
    saved = null;
  }
  let theme: ThemeName;
  if (saved === 'dark' || saved === 'light') {
    theme = saved;
  } else if (window.matchMedia?.('(prefers-color-scheme: light)').matches) {
    theme = 'light';
  } else {
    theme = 'dark';
  }
  applyTheme(theme);
  return theme;
}

export function applyTheme(theme: ThemeName): void {
  currentRef.value = theme;
  document.documentElement.dataset.theme = theme;
  try {
    localStorage.setItem(THEME_KEY, theme);
  } catch {
    /* ignore */
  }
  // 无 pack 激活时刷新基础色板快照（pack 激活期间 data-theme 变更不采样，防拿到 pack 覆盖值）
  if (!currentPack) snapshotBaseStatic();
}

/** 采集当前 --wcs-static-* 计算值（applyPackDom 按 imageWeight 插值的基准色板）。 */
function snapshotBaseStatic(): void {
  const cs = getComputedStyle(document.documentElement);
  const keys = [
    '--wcs-static-bg-0', '--wcs-static-bg-1', '--wcs-static-bg-2', '--wcs-static-bg-3', '--wcs-static-bg-4',
    '--wcs-static-fg-0', '--wcs-static-fg-1', '--wcs-static-fg-2', '--wcs-static-fg-3',
    '--wcs-static-line', '--wcs-static-line-strong',
    '--wcs-static-accent', '--wcs-static-accent-hover', '--wcs-static-accent-fg',
    '--wcs-static-ok', '--wcs-static-shadow',
  ];
  const snap: Record<string, string> = {};
  for (const k of keys) {
    const v = cs.getPropertyValue(k).trim();
    if (v) snap[k] = v;
  }
  baseStatic = snap;
}

export function getTheme(): ThemeName {
  return currentRef.value;
}

export function toggleTheme(): ThemeName {
  const next: ThemeName = currentRef.value === 'dark' ? 'light' : 'dark';
  applyTheme(next);
  return next;
}

// ── 主题包 ────────────────────────────────────────────────────────────────

/** 拉取 ~/.chatacp/theme-packs 的包元数据（服务端 themes.list）。 */
export async function listThemePacks(): Promise<ThemePackMeta[]> {
  const res = await rpc<{ packs: ThemePackMeta[] }>('themes.list');
  return res.packs ?? [];
}

export function getSavedPackId(): string | null {
  try {
    return localStorage.getItem(PACK_KEY) || null;
  } catch {
    return null;
  }
}

export function getCurrentPackId(): string | null {
  return currentPack;
}

/** 拉取 ~/.chatacp/agents.json 的 theme 块（服务端 themes.prefs；与 ChatACP 共用同一份配置）。 */
export async function loadThemePrefs(): Promise<ThemeAgentsJsonConfig> {
  const res = await rpc<{ theme: ThemeAgentsJsonConfig }>('themes.prefs');
  return res.theme ?? {};
}

/** 注入 ChatACP 同名 CSS 变量（buildThemePrefsCss 语义：imageWeight / chromeOpacity / chromeBlur + legacy 别名）。 */
export function applyThemePrefsDom(prefs: ThemeVisualPrefs): void {
  themePrefs = { ...prefs };
  const p = themePrefs;
  const chromePct = `${(p.chromeOpacity * 100).toFixed(1)}%`;
  const weightPct = `${(p.imageWeight * 100).toFixed(1)}%`;
  const fieldPct = '92%';
  const panelPct = '94%';
  upsertStyle(
    'wcs-theme-prefs',
    // --chatacp-* 全局（pack css / 壁纸权重共用）；
    // COAX 玻璃消费映射仅在 pack 激活时生效（无 pack = 实底菜单/弹窗，Cindy 契约）
    `:root{` +
      `--chatacp-image-weight:${p.imageWeight};` +
      `--chatacp-theme-weight-pct:${weightPct};` +
      `--chatacp-chrome-opacity:${p.chromeOpacity};` +
      `--chatacp-chrome-opacity-pct:${chromePct};` +
      `--chatacp-chrome-blur:${p.chromeBlurPx}px;` +
      `--chatacp-field-opacity-pct:${fieldPct};` +
      `--chatacp-panel-opacity-pct:${panelPct};` +
      `--chatacp-bg-image-opacity:${p.imageWeight};` +
      `--chatacp-composer-opacity:${p.chromeOpacity};` +
      `--chatacp-composer-opacity-pct:${chromePct};` +
      `--chatacp-composer-blur:${p.chromeBlurPx}px;` +
      `}` +
      `:root[data-pack]{` +
      // COAX 消费映射（ChatACP panel.css 语义：header/composer 玻璃=chromeOpacity，
      // 浮层=panelOpacity 94%，模糊=chromeBlur）
      `--wcs-alias-glass:color-mix(in srgb, var(--wcs-alias-raised) var(--chatacp-chrome-opacity-pct), transparent);` +
      `--wcs-specific-popover-bg:color-mix(in srgb, var(--wcs-alias-raised) var(--chatacp-panel-opacity-pct), transparent);` +
      `--wcs-alias-glass-blur:var(--chatacp-chrome-blur);` +
      `--wcs-specific-composer-blur:var(--chatacp-chrome-blur);` +
      `}`,
  );
}

export function getThemePrefs(): ThemeVisualPrefs {
  return { ...themePrefs };
}

/**
 * 同步 agents.json theme 块（与 ChatACP 共用同一份配置，ChatACP 侧修改后经
 * config/changed SSE 触发本函数热同步）：
 * 1) 视觉参数（imageWeight/chromeOpacity/chromeBlur）有变化 → 重注入 --chatacp-*，
 *    且 pack 激活时按新权重重新插值；
 * 2) 包名跟随：仅当用户从未自选（localStorage 无 PACK_KEY）时跟随
 *    agents.json 的 workersUiTheme ?? uiTheme（主题包名称是 COAX 本地选择，不回写）。
 * 失败静默保持现状。
 */
export async function syncThemeFromAgentsJson(): Promise<void> {
  try {
    const theme = await loadThemePrefs();
    const prefs = normalizeThemeVisualPrefs(theme);
    const prefsKey = JSON.stringify(prefs);
    if (prefsKey !== lastAppliedPrefsKey) {
      lastAppliedPrefsKey = prefsKey;
      applyThemePrefsDom(prefs);
      if (currentPack) await applyThemePack(currentPack);
    }
    // 自选包优先。localStorage 只存包 id —— 页面刷新后 DOM 无 pack 状态，
    // 必须重新应用（否则刷新后回退基础主题）。
    const saved = getSavedPackId();
    if (saved) {
      if (currentPack !== saved) {
        const packs = await listThemePacks();
        if (packs.some((p) => p.id === saved)) await applyThemePack(saved);
        else clearThemePack(); // 包已不存在 → 清选择
      }
      return; // 用户自选包优先，不跟随 agents.json
    }
    const defaultId = (theme.workersUiTheme || theme.uiTheme || '').trim();
    const target = defaultId.length > 0 ? defaultId : null;
    if (target !== lastFollowedPackId) {
      lastFollowedPackId = target;
      if (target) {
        const packs = await listThemePacks();
        if (packs.some((p) => p.id === target)) await applyThemePack(target);
        else lastFollowedPackId = null;
      } else if (currentPack) {
        clearThemePack();
      }
    }
  } catch {
    /* themes.prefs / themes.list 不可用 → 保持现状 */
  }
}

let syncTimer: number | null = null;
/** 防抖版（agents.json 的 lastUsed 等高频写回也会触发 OnChanged，避免抖动）。 */
export function scheduleThemeSync(delayMs = 300): void {
  if (syncTimer !== null) window.clearTimeout(syncTimer);
  syncTimer = window.setTimeout(() => {
    syncTimer = null;
    void syncThemeFromAgentsJson();
  }, delayMs);
}

/**
 * 启动钩子（等价一次强制 syncThemeFromAgentsJson）。
 * 失败静默降级为基础主题。
 */
export async function initThemePack(): Promise<void> {
  lastAppliedPrefsKey = '';
  lastFollowedPackId = undefined;
  await syncThemeFromAgentsJson();
}

/**
 * 应用主题包：colors 三套变量映射 + theme.css 注入 + 背景图层。
 * css / json 经 /themes/<pack>/ 静态服务取（免鉴权，loopback-only）。
 */
export async function applyThemePack(packId: string): Promise<void> {
  const [metaRes, cssRes] = await Promise.all([
    fetch(`/themes/${encodeURIComponent(packId)}/theme.json`),
    fetch(`/themes/${encodeURIComponent(packId)}/theme.css`),
  ]);
  if (!metaRes.ok) throw new Error(`theme.json ${metaRes.status}`);
  const json = (await metaRes.json()) as {
    colors?: ThemePackColors;
    image?: string;
    art?: { focusX?: number; focusY?: number };
  };
  const css = cssRes.ok ? await cssRes.text() : '';
  const meta: ThemePackMeta = {
    id: packId,
    name: packId,
    appearance: (json as { appearance?: string }).appearance ?? 'dark',
    image: json.image ? `/themes/${encodeURIComponent(packId)}/${json.image}` : null,
    hasImage: !!json.image,
    focusX: json.art?.focusX ?? 0.5,
    focusY: json.art?.focusY ?? 0.5,
  };
  applyPackDom(packId, json.colors ?? {}, css, meta);
  currentPack = packId;
  try {
    localStorage.setItem(PACK_KEY, packId);
  } catch {
    /* ignore */
  }
}

/** 卸载主题包 → 回到基础 dark/light。 */
export function clearThemePack(): void {
  currentPack = null;
  const root = document.documentElement;
  delete root.dataset.pack;
  root.classList.remove('wcs-theme-pack');
  document.getElementById('wcs-theme-pack')?.remove();
  document.getElementById('wcs-theme-pack-vars')?.remove();
  try {
    localStorage.removeItem(PACK_KEY);
  } catch {
    /* ignore */
  }
}

// ── 内部：DOM 应用 ────────────────────────────────────────────────────────

function upsertStyle(id: string, css: string): void {
  let node = document.getElementById(id);
  if (!node) {
    node = document.createElement('style');
    node.id = id;
    document.head.appendChild(node);
  }
  node.textContent = css;
}

function applyPackDom(packId: string, colors: ThemePackColors, css: string, meta: ThemePackMeta): void {
  const root = document.documentElement;
  root.dataset.pack = packId;
  if (css.trim()) {
    root.classList.add('wcs-theme-pack');
    upsertStyle('wcs-theme-pack', css);
  } else {
    root.classList.remove('wcs-theme-pack');
    document.getElementById('wcs-theme-pack')?.remove();
  }

  // colors → 三套变量（wcs 基座覆盖 + chatacp pack + dreamskin）
  const c = colors;
  const iw = themePrefs.imageWeight;
  // pack ⇄ 基础色板插值（ChatACP imageWeight 语义：0 = 基础 dark/light，1 = 全 pack 色）
  const blend = (baseKey: string, v?: string | null): string | undefined => {
    if (!v) return undefined;
    const base = baseStatic[baseKey];
    if (!base) return v;
    if (iw >= 1) return v;
    if (iw <= 0) return base;
    return mix(base, v, iw);
  };
  const p = {
    background: blend('--wcs-static-bg-0', c.background),
    panel: blend('--wcs-static-bg-1', c.panel),
    panelAlt: blend('--wcs-static-bg-2', c.panelAlt),
    accent: blend('--wcs-static-accent', c.accent),
    accentAlt: blend('--wcs-static-accent-hover', c.accentAlt),
    secondary: blend('--wcs-static-ok', c.secondary),
    highlight: blend('--wcs-static-fg-1', c.highlight),
    text: blend('--wcs-static-fg-0', c.text),
    muted: blend('--wcs-static-fg-1', c.muted),
    line: blend('--wcs-static-line-strong', c.line),
  };
  const vars: string[] = [];
  const push = (k: string, v?: string | null): void => {
    if (v) vars.push(`${k}:${v}`);
  };
  // 1) --wcs-static-*：覆盖当前 data-theme 基座（pack 是"整体外观"，dark/light 底板被替换）
  push('--wcs-static-bg-0', p.background);
  push('--wcs-static-bg-1', p.panel);
  push('--wcs-static-bg-2', p.panelAlt);
  push('--wcs-static-bg-3', mix(p.panelAlt ?? p.panel, p.background, 0.5));
  push('--wcs-static-bg-4', mix(p.panelAlt ?? p.panel, p.line, 0.35));
  push('--wcs-static-fg-0', p.text);
  push('--wcs-static-fg-1', p.muted);
  push('--wcs-static-fg-2', withAlpha(p.muted, 0.78));
  push('--wcs-static-fg-3', withAlpha(p.muted, 0.55));
  push('--wcs-static-line', withAlpha(p.line, 0.5));
  push('--wcs-static-line-strong', p.line);
  push('--wcs-static-accent', p.accent);
  push('--wcs-static-accent-hover', p.accentAlt);
  push('--wcs-static-accent-fg', readableOn(p.accent));
  push('--wcs-static-ok', p.secondary);
  push('--wcs-static-shadow', withAlpha(p.background, 0.55));
  push('--wcs-static-glass', withAlpha(p.panel, 0.92));
  push('--wcs-static-code-bg', withAlpha(p.background, 0.85));
  push('--wcs-static-selection', withAlpha(p.accent, 0.32));
  // 2) --chatacp-pack-*：ChatACP 主题包变量（包 css / 未来 overlay 资源共用；保留 pack 原色）
  push('--chatacp-pack-panel', c.panel);
  push('--chatacp-pack-panel-alt', c.panelAlt);
  push('--chatacp-pack-accent', c.accent);
  push('--chatacp-pack-accent-alt', c.accentAlt);
  push('--chatacp-pack-secondary', c.secondary);
  push('--chatacp-pack-highlight', c.highlight);
  push('--chatacp-pack-text', c.text);
  push('--chatacp-pack-muted', c.muted);
  push('--chatacp-pack-line', c.line);
  // 3) --ds-theme-color-*：Codex-Dream-Skin 变量（保留 pack 原色）
  push('--ds-theme-color-background', c.background);
  push('--ds-theme-color-panel', c.panel);
  push('--ds-theme-color-panel-alt', c.panelAlt);
  push('--ds-theme-color-text', c.text);
  push('--ds-theme-color-muted', c.muted);
  push('--ds-theme-color-line', c.line);
  // 4) 背景图层变量（base.css 的 html[data-pack] body::before）
  if (meta.image) {
    vars.push(`--wcs-pack-image:url('${meta.image}')`);
    vars.push(`--wcs-pack-focus-x:${meta.focusX}`);
    vars.push(`--wcs-pack-focus-y:${meta.focusY}`);
  }
  // 选择器与 tokens.css 的 :root[data-theme] 同特异度且插在其后 → pack 覆盖基座。
  upsertStyle(
    'wcs-theme-pack-vars',
    `:root,:root[data-theme='dark'],:root[data-theme='light']{${vars.join(';')}}`,
  );
}

// ── 颜色工具（#rgb / #rrggbb / rgba() 透传）────────────────────────────────

function parseHex(color: string): [number, number, number] | null {
  const t = color.trim();
  const m = /^#([0-9a-f]{6})$/i.exec(t);
  if (m) {
    const n = parseInt(m[1], 16);
    return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
  }
  const m3 = /^#([0-9a-f]{3})$/i.exec(t);
  if (m3) {
    const [r, g, b] = m3[1].split('').map((h) => parseInt(h + h, 16));
    return [r, g, b];
  }
  return null;
}

function rgbParts(color: string): [number, number, number] | null {
  const hex = parseHex(color);
  if (hex) return hex;
  const m = /rgba?\(([^)]+)\)/i.exec(color);
  if (m) {
    const parts = m[1].split(',').map((s) => parseFloat(s.trim()));
    if (parts.length >= 3 && parts.every((n) => Number.isFinite(n))) {
      return [parts[0], parts[1], parts[2]];
    }
  }
  return null;
}

function withAlpha(color: string | undefined, alpha: number): string {
  if (!color) return '';
  const rgb = rgbParts(color);
  return rgb ? `rgba(${rgb[0]}, ${rgb[1]}, ${rgb[2]}, ${alpha})` : color;
}

/** 线性插值两个颜色（色板派生 hover/active 层）。 */
function mix(a: string | undefined, b: string | undefined, t: number): string {
  const ca = a ? rgbParts(a) : null;
  const cb = b ? rgbParts(b) : null;
  if (!ca) return b ?? '';
  if (!cb) return a ?? '';
  const r = Math.round(ca[0] + (cb[0] - ca[0]) * t);
  const g = Math.round(ca[1] + (cb[1] - ca[1]) * t);
  const bl = Math.round(ca[2] + (cb[2] - ca[2]) * t);
  return `rgb(${r}, ${g}, ${bl})`;
}

/** accent 上的前景色（亮度 > 0.62 → 深字，否则白字）。 */
function readableOn(color: string | undefined): string {
  const rgb = color ? rgbParts(color) : null;
  if (!rgb) return '#ffffff';
  const luminance = (0.299 * rgb[0] + 0.587 * rgb[1] + 0.114 * rgb[2]) / 255;
  return luminance > 0.62 ? '#1a1d22' : '#ffffff';
}
