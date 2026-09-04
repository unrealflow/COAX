// ─────────────────────────────────────────────────────────────────────────────
// 全局快捷键注册表（B10）：单一来源定义快捷键与匹配判定。
// 组件接线处只 import matchShortcut / ShortcutId，不重复写判定逻辑。
// 说明：Ctrl+Shift+O 与 Ctrl+K 都打开命令面板（前者是 cindy 语义，后者为既有习惯）。
// ─────────────────────────────────────────────────────────────────────────────

export type ShortcutId =
  | 'cmdk'          // 命令面板（Ctrl+K / Ctrl+Shift+O）
  | 'new-hub'       // 新建 Hub（Ctrl+N）
  | 'toggle-sidebar'// 折叠/展开侧栏（Ctrl+\）
  | 'stop-turn'     // 停止当前回合（Ctrl+Shift+W）
  | 'send-alt';     // 备选发送（Ctrl+Enter，composer 内）

export interface ShortcutDef {
  id: ShortcutId;
  label: string;
  mac: string;
  win: string;
}

export const SHORTCUTS: ShortcutDef[] = [
  { id: 'cmdk', label: '命令面板', mac: '⌘K / ⌘⇧O', win: 'Ctrl+K / Ctrl+Shift+O' },
  { id: 'new-hub', label: '新建 Hub', mac: '⌘N', win: 'Ctrl+N' },
  { id: 'toggle-sidebar', label: '折叠 / 展开侧栏', mac: '⌘\\', win: 'Ctrl+\\' },
  { id: 'stop-turn', label: '停止当前回合', mac: '⌘⇧W', win: 'Ctrl+Shift+W' },
  { id: 'send-alt', label: '发送消息（备选）', mac: '⌘Enter', win: 'Ctrl+Enter' },
];

export function shortcutText(id: ShortcutId): string {
  const def = SHORTCUTS.find((s) => s.id === id);
  if (!def) return '';
  return navigator.platform.toLowerCase().includes('mac') ? def.mac : def.win;
}

function isMod(e: KeyboardEvent): boolean {
  return e.ctrlKey || e.metaKey;
}

/** 判定一次 keydown 是否命中注册表中的某个快捷键。 */
export function matchShortcut(e: KeyboardEvent, id: ShortcutId): boolean {
  const k = e.key.toLowerCase();
  switch (id) {
    case 'cmdk':
      // Cindy: mod+Shift+O；既有习惯: mod+K
      return (isMod(e) && !e.shiftKey && k === 'k') || (isMod(e) && e.shiftKey && k === 'o');
    case 'new-hub':
      return isMod(e) && !e.shiftKey && k === 'n';
    case 'toggle-sidebar':
      return isMod(e) && !e.shiftKey && k === '\\';
    case 'stop-turn':
      return isMod(e) && e.shiftKey && k === 'w';
    case 'send-alt':
      return isMod(e) && !e.shiftKey && e.key === 'Enter';
  }
}
