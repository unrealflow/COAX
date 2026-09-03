// 渲染/格式化辅助（对齐 media/acp-workers/panel.js 的行为语义）。

import type { WorkerDutyId, WorkerMessageRecord, WorkerSlotStatus } from '../api/types';

/** worker 列表行状态徽章分级（对齐 statusBadgeClass）。 */
export function statusBadgeClass(status: string | undefined | null): string {
  const s = String(status || '').toLowerCase();
  if (s === 'running' || s === 'in_progress') return 'busy';
  if (s === 'waiting' || s === 'pending') return 'pending';
  if (s === 'paused') return 'paused';
  if (s === 'completed' || s === 'success' || s === 'done') return 'done';
  if (s === 'failed' || s === 'error' || s === 'cancelled') return 'failed';
  if (s === 'skipped') return 'skipped';
  return '';
}

export function wfStatusText(status: string | undefined | null): string {
  const map: Record<string, string> = {
    running: '运行中',
    paused: '已暂停',
    done: '已完成',
    error: '出错',
    stopped: '已停止',
    waiting: '等待中',
    pending: '待执行',
    skipped: '已跳过',
    starting: '启动中',
    idle: '空闲',
  };
  return map[String(status || '')] || String(status || '');
}

/** 消息角色标签（对齐 panel.js roleLabel + workers surface）。 */
export function roleLabel(m: Pick<WorkerMessageRecord, 'role' | 'text' | 'source'>): string {
  const role = m.role || 'assistant';
  if (role === 'user') {
    if (m.source === 'primary') return 'User · Primary';
    if (m.source === 'panel') return 'User · 面板';
    return 'User';
  }
  if (role === 'system') {
    const t = m.text || '';
    if (t.startsWith('[tool]')) return 'Tool';
    if (t.startsWith('[write]')) return 'Write';
    if (t.startsWith('[thought]')) return 'Thought';
    return 'System';
  }
  return 'Assistant';
}

export function fmtBytes(bytes: number | undefined | null): string {
  if (bytes === undefined || bytes === null || !Number.isFinite(bytes)) return '';
  if (bytes < 1024) return `${bytes} B`;
  const kb = bytes / 1024;
  if (kb < 1024) return `${kb.toFixed(0)} KB`;
  const mb = kb / 1024;
  if (mb < 1024) return `${mb.toFixed(mb < 10 ? 1 : 0)} MB`;
  return `${(mb / 1024).toFixed(2)} GB`;
}

export function fmtTokens(n: number | undefined | null): string {
  if (n === undefined || n === null || !Number.isFinite(n)) return '—';
  if (n < 1000) return String(n);
  if (n < 1_000_000) return `${(n / 1000).toFixed(n < 10_000 ? 1 : 0)}k`;
  return `${(n / 1_000_000).toFixed(2)}M`;
}

export function fmtDuration(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const sec = s % 60;
  const p = (v: number) => String(v).padStart(2, '0');
  return h > 0 ? `${h}:${p(m)}:${p(sec)}` : `${m}:${p(sec)}`;
}

export function fmtTime(at: number | undefined | null): string {
  if (!at) return '';
  const d = new Date(at);
  const p = (v: number) => String(v).padStart(2, '0');
  return `${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
}

/** B13：相对时间（"刚刚 / 2 分钟前 / 3 小时前 / 昨天 / M月D日"），对齐 cindy sidebar 时间列。 */
export function fmtRelative(at: number | undefined | null): string {
  if (!at) return '';
  const diff = Date.now() - at;
  if (diff < 0) return '刚刚';
  const s = Math.floor(diff / 1000);
  if (s < 60) return '刚刚';
  const m = Math.floor(s / 60);
  if (m < 60) return `${m} 分钟前`;
  const h = Math.floor(m / 60);
  if (h < 24) return `${h} 小时前`;
  const d = Math.floor(h / 24);
  if (d === 1) return '昨天';
  if (d < 7) return `${d} 天前`;
  const date = new Date(at);
  return `${date.getMonth() + 1}月${date.getDate()}日`;
}

/** duty 徽章短名（行宽有限）。 */
export function dutyShort(duty: string | undefined | null): string {
  switch (duty) {
    case 'designer':
      return 'design';
    case 'developer':
      return 'develop';
    case 'reviewer':
      return 'review';    case 'designer+reviewer':
      return 'd+r';
    default:
      return String(duty || '');
  }
}

export function dutyClass(duty: string | undefined | null): string {
  switch (duty) {
    case 'designer':
      return 'duty-designer';
    case 'developer':
      return 'duty-developer';
    case 'reviewer':
      return 'duty-reviewer';
    case 'designer+reviewer':
      return 'duty-merged';
    default:
      return '';
  }
}

/** worker 状态点分级（permission 琥珀优先、running 橙呼吸、error=ERR 药丸）。 */
export function workerDotState(w: {
  status?: WorkerSlotStatus;
  busy?: boolean;
  pendingPermission?: boolean;
}): 'permission' | 'running' | 'error' | 'starting' | 'stopped' | 'idle' {
  if (w.pendingPermission) return 'permission';
  if (w.busy || w.status === 'running') return 'running';
  if (w.status === 'error') return 'error';
  if (w.status === 'starting') return 'starting';
  if (w.status === 'stopped') return 'stopped';
  return 'idle';
}

/** 文件名部分（changes bar / tool 行展示）。 */
export function pathBasename(path: string | undefined | null): string {
  if (!path) return '';
  return path.split(/[/\\]/).pop() || path;
}

/** tool 行状态中文化（D3：全 UI 中文；未知值原样，空串返回空）。 */
export function toolStatusText(status: string | undefined | null): string {
  const map: Record<string, string> = {
    running: '运行中',
    in_progress: '运行中',
    pending: '等待中',
    waiting: '等待中',
    paused: '已暂停',
    completed: '完成',
    success: '完成',
    done: '完成',
    failed: '失败',
    error: '失败',
    cancelled: '已取消',
    skipped: '已跳过',
  };
  const s = String(status || '').toLowerCase();
  if (!s) return '';
  return map[s] ?? String(status);
}

/**
 * Worker monogram（D8：身份头像 1–2 字符）。按非字母数字/CJK 边界分段：
 * ≥2 段取前两段首字母；单段拉丁取前两字母大写；CJK 取首字符。
 */
export function monogram(label: string | undefined | null, agentName?: string | undefined | null): string {
  const src = String(label || agentName || '?').trim();
  if (!src) return '?';
  const segs = src.split(/[^0-9A-Za-z\u4e00-\u9fff]+/).filter(Boolean);
  const pick = (s: string): string => {
    const ch = s[0] || '';
    return /[\u4e00-\u9fff]/.test(ch) ? ch : ch.toUpperCase();
  };
  if (segs.length >= 2) return pick(segs[0]) + pick(segs[1]);
  const word = segs[0] ?? src;
  if (/[\u4e00-\u9fff]/.test(word[0])) return word[0];
  return word.slice(0, 2).toUpperCase();
}

/** 通知徽章文本：P (Primary) vs N (Next)。 */
export function notifyBadgeText(w: { notifyMode?: string; notifyEnabled?: boolean }): 'P' | 'N' {
  const mode = w.notifyMode || (w.notifyEnabled ? 'primary' : 'none');
  return mode === 'next' ? 'N' : 'P';
}

export function notifyBadgeTitle(w: {
  notifyMode?: string;
  notifyEnabled?: boolean;
  notifyPending?: boolean;
}): string {
  const mode = w.notifyMode || (w.notifyEnabled ? 'primary' : 'none');
  const base = mode === 'next' ? 'Next 链式通知' : 'Primary 通知';
  return w.notifyPending ? `${base} · 已注册完成回调` : base;
}

export const DUTY_LABELS: Record<WorkerDutyId, string> = {
  designer: '设计师',
  developer: '开发者',
  reviewer: '审查者',
  'designer+reviewer': '设计+审查',
};
