// ─────────────────────────────────────────────────────────────────────────────
// 单例 reactive store（无 pinia）+ SSE 合流（设计文档 §8.5 / §12.5）。
//  - state 快照合流：worker/changed 合并、worker/messages 整表替换、
//    worker/chunk tail upsert（revision 防回退）、worker/removed、workflow 整表、
//    pending 请求表、metrics
//  - 订阅切换：workers.select 在选中变化时调用；切选先清空转录区再等整表
//    （messagesOmitted 语义）
//  - attention 未读点：running→done 且非聚焦 = 绿点，聚焦即清
// ─────────────────────────────────────────────────────────────────────────────

import { reactive } from 'vue';
import {
  connectSse,
  type SseClient,
  type SseFrame,
} from '../api/sse';
import { rpc, rpcOk, isRpcError } from '../api/rpc';
import { clearToken, resolveToken } from '../api/token';
import { initThemePack, scheduleThemeSync } from './theme';
import type {
  AgentNameEntry,
  AttachImage,
  FileDiffResult,
  NotificationsPollResult,
  PendingConfirmInfo,
  PendingElicitationInfo,
  PendingInteractions,
  PendingPermissionInfo,
  PendingPlanInfo,
  SessionListResult,
  SubagentSpectatorUi,
  WorkerDutyInfo,
  WorkerDutyId,
  WorkerListItem,
  WorkerMetrics,
  WorkerMessageRecord,
  WorkerNotifyMode,
  WorkerSendData,
  WorkerSlotStatus,
  WorkerUiConfig,
  WorkerUiEntry,
  WorkerUiSnapshot,
  WorkerCompletionNotice,
  WorkflowDiagnosticsInfo,
  WorkflowListItem,
  WorkflowRun,
  WorkflowStorage,
  WfRunSummary,
  WorkspaceFilesResult,
  WorkspaceInfo,
} from '../api/types';

export type ConnectionState = 'connecting' | 'connected' | 'reconnecting';

export interface ToastItem {
  id: number;
  kind: 'info' | 'error' | 'ok';
  text: string;
  /** C3：error toast 操作槽（如「查看日志」）；点击后 toast 自动关闭。 */
  action?: { label: string; run: () => void };
  /** D12：hover 暂停计时的内部状态（非响应式语义，勿依赖渲染）。 */
  timer?: number;
  remainMs?: number;
  startedAt?: number;
}

export interface LogItem {
  /** FE-15：自增 id（shift 滚动淘汰时保证 v-for key 稳定）。 */
  id: number;
  at: number;
  level: string;
  message: string;
}

export type UiModal =
  | { kind: 'create'; hub?: boolean }
  | { kind: 'wf-new' }
  | { kind: 'theme' }
  | { kind: 'ws-add' }
  | { kind: 'settings' }
  | {
      kind: 'confirm';
      title: string;
      message: string;
      danger?: boolean;
      confirmText?: string;
      onOk: () => void;
    }
  | {
      kind: 'prompt';
      title: string;
      label?: string;
      value: string;
      placeholder?: string;
      onOk: (value: string) => void;
    }
  | null;

/** workflow 脚本编辑器本地状态（单活动项）。 */
export interface WfEditorState {
  workflowId: string | null;
  script: string;
  metaName: string;
  metaDescription: string;
  diagnostics: WorkflowDiagnosticsInfo | null;
  filePath: string;
  storage: WorkflowStorage | '';
  /** 本地有未落盘改动（防抖中）。 */
  dirty: boolean;
  /** 已发 workflow.select，等待 workflow/script 帧。 */
  loading: boolean;
}

/** worker/chunk 流式 tail（revision 防回退）。 */
export interface StreamTail {
  workerId: string | null;
  revision: number;
  records: Record<string, WorkerMessageRecord>;
  order: string[];
}

interface StoreShape {
  booted: boolean;
  hasToken: boolean;
  connection: ConnectionState;
  serverVersion: string;
  stateSeq: number;
  /** C2：启动 15s 未收敛（server 未响应 / 鉴权失败）→ gate 引导重载或清 token。 */
  bootFailed: boolean;

  workspaces: WorkspaceInfo[];
  workspaceFilter: string; // '__all__' 或 workspaceId
  workers: WorkerUiEntry[];
  spectators: SubagentSpectatorUi[];
  workflows: WorkflowListItem[];
  workflowScripts: Array<{
    scriptFile: string;
    stem: string;
    storage: WorkflowStorage;
    updatedAt: number;
  }>;

  selectedWorkerId: string | null;
  selectedWorkflowId: string | null;

  agentNames: AgentNameEntry[];
  duties: WorkerDutyInfo[];
  defaultDuty: string;
  config: WorkerUiConfig;
  pending: PendingInteractions;

  metrics: Record<string, WorkerMetrics>;
  attention: Record<string, boolean>;
  /** 本地补充的 run 计时起点（run.startedAt 缺失时）。 */
  wfStartOverride: Record<string, number>;
  /** B14：workflow run 历史（workflowId → 最近 5 次终态摘要，本地累积）。 */
  wfRunHistory: Record<string, WfRunSummary[]>;
  /** R3-P0-1：最近完成回合耗时（ms），key = `${workerId}:${localId}`。 */
  lastTurnElapsedMs: Record<string, number>;

  tail: StreamTail;
  logs: LogItem[];
  /** FE-09：已 pin 的 workerId（reactive；localStorage 为持久化镜像）。 */
  pinnedWorkers: string[];
  lastError: string;
  toasts: ToastItem[];
  modal: UiModal;
  /** A1：busy 期间 Composer 排队待发的消息（workerId → 队列）。 */
  pendingQueue: Record<string, Array<{ id: number; text: string; at: number; images?: AttachImage[] }>>;
  /** B6：完成通知中心（铃铛弹出列表 + 未读角标）。 */
  notifications: WorkerCompletionNotice[];
  notifUnread: number;
  notifOpen: boolean;

  wf: WfEditorState;

  ui: {
    sidebarCollapsed: boolean;
    sidebarWidth: number;
    /** 主区视图：chat（worker/workflow）| new-hub（新建 Hub 页面）| logs（运行轨迹大页）。 */
    mainView: 'chat' | 'new-hub' | 'logs';
    /** T10：当前观察的 subagent spectator id（只读视图；null = 未观察）。 */
    spectatorId: string | null;
    /** B9：命令面板开关（App.vue 渲染，Composer `/` 斜杠亦触发）。 */
    cmdkOpen: boolean;
    /** B9：日志面板开关（footer LogsPanel 弹出，命令面板「打开日志」命令可触发）。 */
    logsOpen: boolean;
    /** D14：composer 预填充（空态建议提示词点击 → 填入对应 worker 输入框）。 */
    prefill: { workerId: string; text: string; seq: number } | null;
  };
}

const SELECTED_KEY = 'wcs_selected';
const FILTER_KEY = 'wcs_filter';
const SIDEBAR_W_KEY = 'wcs_sidebar_w';
const COLLAPSED_KEY = 'wcs_collapsed';

function lsGet(key: string): string {
  try {
    return localStorage.getItem(key) || '';
  } catch {
    return '';
  }
}

function lsSet(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch {
    /* ignore */
  }
}

export const store = reactive<StoreShape>({
  booted: false,
  hasToken: false,
  connection: 'connecting',
  serverVersion: '',
  stateSeq: 0,
  bootFailed: false,

  workspaces: [],
  workspaceFilter: lsGet(FILTER_KEY) || '__all__',
  workers: [],
  spectators: [],
  workflows: [],
  workflowScripts: [],

  selectedWorkerId: lsGet(SELECTED_KEY) || null,
  selectedWorkflowId: null,

  agentNames: [],
  duties: [],
  defaultDuty: 'designer',
  config: { maxWorkers: 0, maxAgentProcesses: 0, enabled: true },
  pending: { permissions: [], confirms: [], elicitations: [], plans: [] },

  metrics: {},
  attention: {},
  wfStartOverride: {},
  wfRunHistory: {},
  lastTurnElapsedMs: {},

  tail: { workerId: null, revision: 0, records: {}, order: [] },
  logs: [],
  /** FE-09：pin 集合（localStorage 镜像持久化，变更即时驱动排序/图标）。 */
  pinnedWorkers: loadPinnedFromStorage(),
  lastError: '',
  toasts: [],
  modal: null,
  pendingQueue: {},
  notifications: [],
  notifUnread: 0,
  notifOpen: false,

  wf: {
    workflowId: null,
    script: '',
    metaName: '',
    metaDescription: '',
    diagnostics: null,
    filePath: '',
    storage: '',
    dirty: false,
    loading: false,
  },

  ui: {
    sidebarCollapsed: lsGet(COLLAPSED_KEY) === '1',
    sidebarWidth: clampWidth(Number(lsGet(SIDEBAR_W_KEY)) || 260),
    mainView: 'chat',
    spectatorId: null,
    cmdkOpen: false,
    logsOpen: false,
    prefill: null,
  },
});

function clampWidth(w: number): number {
  if (!Number.isFinite(w)) return 260;
  // 侧栏区间 220–320（窄栏信息过载 / 宽栏侵占对话列，Cindy rail 密度契约）
  return Math.min(320, Math.max(220, w));
}

// ── 非响应式模块级状态 ────────────────────────────────────────────────
let sseClient: SseClient | null = null;
let bootDone = false;
let toastSeq = 1;
let refreshTimer: number | null = null;
let selectSafetyTimer: number | null = null;
let scriptDebounceTimer: number | null = null;
let validateDebounceTimer: number | null = null;
/** C2：启动 15s 未收敛 → bootFailed（gate 引导）。 */
let bootTimeoutTimer: number | null = null;
/** 上一次 busy 状态（attention 判定）。 */
const prevBusy = new Map<string, boolean>();

// ── Toast / 日志 / 错误 ───────────────────────────────────────────────

const TOAST_MS = 3600;

export function toast(
  text: string,
  kind: ToastItem['kind'] = 'info',
  action?: { label: string; run: () => void },
): void {
  const item: ToastItem = { id: toastSeq++, kind, text, action, remainMs: TOAST_MS };
  store.toasts.push(item);
  if (store.toasts.length > 4) {
    // FE-26：挤掉最旧的非 error（error 要留给人看）；被挤掉的 toast 计时器同步清掉
    const evictIdx = store.toasts.findIndex((t) => t.kind !== 'error');
    const idx = evictIdx >= 0 ? evictIdx : 0;
    const evicted = store.toasts.splice(idx, 1)[0];
    if (evicted?.timer !== undefined) window.clearTimeout(evicted.timer);
  }
  armToast(item);
}

/** D12：toast 计时（hover 暂停 → 剩余时长续走）。 */
function armToast(item: ToastItem): void {
  if (item.timer !== undefined) window.clearTimeout(item.timer);
  item.startedAt = Date.now();
  item.timer = window.setTimeout(() => {
    const idx = store.toasts.findIndex((t) => t.id === item.id);
    if (idx >= 0) store.toasts.splice(idx, 1);
  }, item.remainMs ?? TOAST_MS);
}

export function pauseToast(id: number): void {
  const item = store.toasts.find((t) => t.id === id);
  if (!item || item.timer === undefined) return;
  window.clearTimeout(item.timer);
  item.timer = undefined;
  item.remainMs = Math.max(400, (item.remainMs ?? TOAST_MS) - (Date.now() - (item.startedAt ?? Date.now())));
}

export function resumeToast(id: number): void {
  const item = store.toasts.find((t) => t.id === id);
  if (item && item.timer === undefined) armToast(item);
}

/** C3：手动关闭 toast（移除时同步清掉计时器）。 */
export function dismissToast(id: number): void {
  const idx = store.toasts.findIndex((t) => t.id === id);
  if (idx >= 0) {
    const item = store.toasts[idx];
    if (item.timer !== undefined) window.clearTimeout(item.timer);
    store.toasts.splice(idx, 1);
  }
}

export function toastError(
  e: unknown,
  fallback = '操作失败',
  action?: { label: string; run: () => void },
): void {
  const err = e as { code?: string; message?: string };
  const text = err?.message ? `${err.message}${err.code ? ` (${err.code})` : ''}` : fallback;
  toast(text, 'error', action);
}

let logSeq = 1;
/** 运行轨迹页缓冲上限（dsh 轨迹页语义：整页视图承载更长回溯）。 */
const LOG_MAX = 2000;
export function pushLog(level: string, message: string): void {
  store.logs.push({ id: logSeq++, at: Date.now(), level, message });
  while (store.logs.length > LOG_MAX) store.logs.shift();
  if (level === 'error') {
    store.lastError = message;
    toast(message, 'error');
  }
}

// ── 查询辅助 ──────────────────────────────────────────────────────────

export function findWorker(workerId: string | null | undefined): WorkerUiEntry | null {
  if (!workerId) return null;
  return store.workers.find((w) => w.workerId === workerId) || null;
}

export function findWorkflow(workflowId: string | null | undefined): WorkflowListItem | null {
  if (!workflowId) return null;
  return store.workflows.find((w) => w.workflowId === workflowId) || null;
}

export function selectedWorker(): WorkerUiEntry | null {
  return findWorker(store.selectedWorkerId);
}

/** 整表 + chunk tail 合流后的转录（导出等场景使用；渲染流在 MessageStream 内合并）。 */
export function mergedMessagesOf(w: WorkerUiEntry | null): WorkerMessageRecord[] {
  if (!w || w.messagesOmitted) return [];
  const list = (w.messages ?? []).slice();
  if (store.tail.workerId === w.workerId) {
    for (const id of store.tail.order) {
      const rec = store.tail.records[id];
      if (!rec) continue;
      const idx = list.findIndex((m) => m.id === id);
      if (idx >= 0) list[idx] = rec;
      else list.push(rec);
    }
  }
  return list;
}

export function selectedWorkflow(): WorkflowListItem | null {
  return findWorkflow(store.selectedWorkflowId);
}

export function activeSessionOf(w: WorkerUiEntry | null) {
  if (!w) return null;
  const sessions = w.sessions || [];
  return sessions.find((s) => s.localId === w.activeLocalId) || sessions[0] || null;
}

export function contextWindowOf(w: WorkerUiEntry | null): number | undefined {
  if (w) {
    const ws = store.workspaces.find((x) => x.workspaceId === w.workspaceId);
    if (ws?.contextWindow) return ws.contextWindow;
  }
  return store.workspaces.length === 1 ? store.workspaces[0]?.contextWindow : undefined;
}

/** duty worker 全量（sidebar 按「项目」分组渲染；hub 单列）。 */
export function visibleWorkers(): WorkerUiEntry[] {
  return store.workers.filter((w) => w.role !== 'hub');
}

/** 当前过滤范围下的 hubs（每工作区至多 1 个）。 */
export function visibleHubs(): WorkerUiEntry[] {
  const pool = store.workspaceFilter === '__all__'
    ? store.workers
    : store.workers.filter((w) => w.workspaceId === store.workspaceFilter);
  return pool.filter((w) => w.role === 'hub');
}

/** 项目分组（cindy ProjectsSection 语义）：每工作区一组，hub 置顶 + duty workers。 */
export interface ProjectGroup {
  workspace: WorkspaceInfo;
  hubs: WorkerUiEntry[];
  workers: WorkerUiEntry[];
}

export function projectGroups(): ProjectGroup[] {
  const groups: ProjectGroup[] = store.workspaces.map((ws) => ({ workspace: ws, hubs: [], workers: [] }));
  const byId = new Map(groups.map((g) => [g.workspace.workspaceId, g]));
  for (const w of store.workers) {
    const g = byId.get(w.workspaceId);
    if (!g) continue;
    if (w.role === 'hub') g.hubs.push(w);
    else g.workers.push(w);
  }
  return groups;
}

// ── B5：侧栏 pin / 搜索 / 排序 ────────────────────────────────────────────
const PIN_KEY = 'wcs_pinned_workers';

function loadPinnedFromStorage(): string[] {
  try {
    const v = JSON.parse(localStorage.getItem(PIN_KEY) || '[]');
    return Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : [];
  } catch {
    return [];
  }
}

/** FE-09：pin 集合进 reactive store（此前只写 localStorage，图标/排序不即时刷新）。 */
export function pinnedWorkerIds(): string[] {
  return store.pinnedWorkers;
}

export function isWorkerPinned(workerId: string): boolean {
  return store.pinnedWorkers.includes(workerId);
}

export function toggleWorkerPin(workerId: string): void {
  const next = store.pinnedWorkers.includes(workerId)
    ? store.pinnedWorkers.filter((x) => x !== workerId)
    : [...store.pinnedWorkers, workerId];
  store.pinnedWorkers = next;
  try { localStorage.setItem(PIN_KEY, JSON.stringify(next)); } catch { /* ignore */ }
}

/** 侧栏搜索：label / agentName / duty / cwd / workerId 包含匹配（大小写不敏感）。 */
export function workerMatchesQuery(w: WorkerUiEntry, q: string): boolean {
  const needle = q.trim().toLowerCase();
  if (!needle) return true;
  const hay = [w.label, w.agentName, w.duty, w.cwd, w.workerId].filter(Boolean).join(' ').toLowerCase();
  return hay.includes(needle);
}

/** B5 排序：pin 优先，其次最近活跃降序（lastActiveAt 由 ToListItem 下发）。 */
export function sortWorkersForSidebar(list: WorkerUiEntry[]): WorkerUiEntry[] {
  const pinned = new Set(store.pinnedWorkers);
  return [...list].sort((a, b) => {
    const ap = pinned.has(a.workerId) ? 1 : 0;
    const bp = pinned.has(b.workerId) ? 1 : 0;
    if (ap !== bp) return bp - ap;
    return (b.lastActiveAt || 0) - (a.lastActiveAt || 0);
  });
}

/** 重命名 worker（服务端 workers.set_label；lastUsed[duty].label 持久化由服务端完成）。 */
export async function renameWorker(workerId: string, label: string): Promise<void> {
  const name = (label ?? '').trim();
  if (!name) {
    toast('名称不能为空', 'error');
    return;
  }
  try {
    await rpc('workers.set_label', { workerId, label: name });
    toast('已重命名');
  } catch (e) {
    toastError(e, '重命名失败');
  }
}

/** 打开「新建 Hub」主区页面。 */
export function openNewHubView(): void {
  store.ui.mainView = 'new-hub';
}

/** 回到聊天主区。 */
export function closeNewHubView(): void {
  store.ui.mainView = 'chat';
}

export function visibleWorkflows(): WorkflowListItem[] {
  if (store.workspaceFilter === '__all__') return store.workflows;
  return store.workflows.filter((w) => w.workspaceId === store.workspaceFilter);
}

export function workflowById(id: string | undefined | null): WorkflowListItem | null {
  return findWorkflow(id);
}

/** 有效 workspace 过滤（'__all__' 时取唯一/第一个工作区，供创建类操作用）。 */
export function effectiveWorkspaceId(): string | null {
  if (store.workspaceFilter !== '__all__') return store.workspaceFilter;
  return store.workspaces[0]?.workspaceId ?? null;
}

// ── attention / busy 迁移 ─────────────────────────────────────────────

function noteBusyTransition(w: { workerId: string; busy?: boolean }): void {
  const prev = prevBusy.get(w.workerId);
  const now = !!w.busy;
  prevBusy.set(w.workerId, now);
  if (prev === true && !now && store.selectedWorkerId !== w.workerId) {
    store.attention[w.workerId] = true;
  }
  if (now) delete store.attention[w.workerId];
  // A1：busy→idle → 防风暴 flush 排队消息（300ms 合并连续转换）。
  if (prev === true && !now) scheduleQueueFlush(w.workerId);
}

// ── A1：busy 排队 ────────────────────────────────────────────────────

let queueSeq = 1;
/** FE-07：per-worker flush 计时（全局单 timer 会吞掉 300ms 内第二个 idle 的 flush）。 */
const flushTimers = new Map<string, number>();

/** 入队（busy 时 Composer 不丢消息；images 为 B3 附件图片）。 */
export function enqueuePendingText(workerId: string, text: string, images?: AttachImage[]): void {
  const body = text.trim();
  if (!body && !images?.length) return;
  const list = store.pendingQueue[workerId] ?? [];
  list.push({ id: queueSeq++, text: body, at: Date.now(), images });
  store.pendingQueue = { ...store.pendingQueue, [workerId]: list };
}

/** 取消单条排队消息。 */
export function cancelPendingText(workerId: string, id: number): void {
  const list = (store.pendingQueue[workerId] ?? []).filter((x) => x.id !== id);
  store.pendingQueue = { ...store.pendingQueue, [workerId]: list };
}

/** busy→idle 后 300ms 防风暴 flush（连续转换只触发一次；per-worker 计时）。 */
function scheduleQueueFlush(workerId: string): void {
  const prev = flushTimers.get(workerId);
  if (prev !== undefined) window.clearTimeout(prev);
  const t = window.setTimeout(() => {
    flushTimers.delete(workerId);
    void flushPendingQueue(workerId);
  }, 300);
  flushTimers.set(workerId, t);
}

/** 依序发送排队消息（失败保留在队列头部，等下次 idle 重试）。 */
export async function flushPendingQueue(workerId: string): Promise<void> {
  const list = store.pendingQueue[workerId] ?? [];
  if (!list.length) return;
  const w = store.workers.find((x) => x.workerId === workerId);
  if (!w || w.busy) return;
  const head = list[0];
  store.pendingQueue = { ...store.pendingQueue, [workerId]: list.slice(1) };
  try {
    await rpc<WorkerSendData>('workers.send', {
      workerId,
      localId: w.activeLocalId,
      text: head.text,
      images: head.images,
      wait: false,
    });
  } catch (e) {
    // 发送失败（如 worker 中途又被占）→ 放回队首。
    store.pendingQueue = { ...store.pendingQueue, [workerId]: [head, ...(store.pendingQueue[workerId] ?? [])] };
    toastError(e, '排队消息发送失败');
  }
}

// ── tail / transcript ─────────────────────────────────────────────────

function resetTail(): void {
  store.tail = { workerId: null, revision: 0, records: {}, order: [] };
}

// ── 快照合流 ──────────────────────────────────────────────────────────

function applySnapshot(snap: WorkerUiSnapshot): void {
  store.serverVersion = snap.serverVersion || store.serverVersion;
  store.stateSeq = snap.stateSeq;
  store.workspaces = snap.workspaces || [];
  if (store.workspaceFilter !== '__all__' && !store.workspaces.some((w) => w.workspaceId === store.workspaceFilter)) {
    store.workspaceFilter = '__all__';
  }
  store.spectators = snap.spectators || [];
  // T10：快照合流后清理已消失的观察目标（防 stale id 留在只读视图）。
  if (store.ui.spectatorId && !store.spectators.some((s) => s.id === store.ui.spectatorId)) {
    store.ui.spectatorId = null;
  }
  store.agentNames = snap.agentNames || [];
  store.duties = snap.duties || [];
  store.defaultDuty = snap.defaultDuty || 'designer';
  store.config = snap.config || store.config;
  store.pending = snap.pending || { permissions: [], confirms: [], elicitations: [], plans: [] };
  store.workflowScripts = snap.workflowScripts || [];

  const prevById = new Map(store.workers.map((w) => [w.workerId, w]));
  const nextWorkers: WorkerUiEntry[] = [];
  for (const incoming of snap.workers || []) {
    const prev = prevById.get(incoming.workerId);
    noteBusyTransition(incoming);
    if (incoming.messagesOmitted) {
      // 非订阅选中者：没有可见转录，绝不复用旧副本（§8.5）。
      incoming.messages = undefined;
    } else if (incoming.messagesUnchanged && prev) {
      incoming.messages = prev.messages;
      incoming.messagesRevision = incoming.messagesRevision ?? prev.messagesRevision;
    }
    if (!incoming.sessions && prev?.sessions) incoming.sessions = prev.sessions;
    nextWorkers.push(incoming);
  }
  store.workers = nextWorkers;
  for (const w of store.workers) prevBusy.set(w.workerId, !!w.busy);
  for (const id of [...prevBusy.keys()]) {
    if (!nextWorkers.some((w) => w.workerId === id)) prevBusy.delete(id);
  }

  // workflows 整表（合流：保留仅在 state 帧里携带的 run 运行态）。
  const prevWf = new Map(store.workflows.map((w) => [w.workflowId, w]));
  for (const incoming of snap.workflows || []) {
    const prev = prevWf.get(incoming.workflowId);
    if (incoming.run === undefined && prev?.run) {
      const statusMatches = !incoming.runStatus || incoming.runStatus === prev.run.status;
      if (statusMatches) incoming.run = prev.run;
    }
    if (incoming.lastError === undefined && prev?.lastError !== undefined) {
      incoming.lastError = prev.lastError;
    }
  }
  store.workflows = snap.workflows || [];

  if (store.selectedWorkflowId && !findWorkflow(store.selectedWorkflowId)) {
    store.selectedWorkflowId = null;
    resetWfEditor(null);
  }
  // server 重启 / refetch 后选中 worker 已消失 → 回到空选中（空聊天区，不隐式回退）。
  if (store.selectedWorkerId && !nextWorkers.some((w) => w.workerId === store.selectedWorkerId)) {
    store.selectedWorkerId = null;
    resetTail();
  }
  store.lastError = '';
}

// ── 帧处理 ────────────────────────────────────────────────────────────

function mergeWorkerChanged(d: { workspaceId?: string; worker?: WorkerUiEntry }): void {
  const w = d?.worker;
  if (!w?.workerId) return;
  const idx = store.workers.findIndex((x) => x.workerId === w.workerId);
  noteBusyTransition(w);
  if (idx < 0) {
    const entry = w as WorkerUiEntry;
    entry.sessions = entry.sessions || [];
    store.workers.push(entry);
    // 轨迹投影：worker 创建（idx<0 = 首次出现在本面板）。
    pushLog('info', `Worker「${entry.label || entry.agentName || entry.workerId}」已就绪`);
    return;
  }
  const prev = store.workers[idx];
  // worker/changed 不带 sessions / messages——保留本地已有转录态。
  const merged: WorkerUiEntry = {
    ...prev,
    ...w,
    sessions: (w as WorkerUiEntry).sessions || prev.sessions,
    messages: prev.messages,
    messagesRevision: prev.messagesRevision,
    messagesOmitted: prev.messagesOmitted,
    messagesTruncated: prev.messagesTruncated,
    lastError: w.lastError ?? prev.lastError,
  };
  store.workers.splice(idx, 1, merged);
}

function removeWorker(workerId: string | undefined): void {
  if (!workerId) return;
  prevBusy.delete(workerId);
  delete store.attention[workerId];
  delete store.metrics[workerId];
  // FE-08：随 worker 移除清理本地缓存，长会话不无限增长
  if (store.pinnedWorkers.includes(workerId)) {
    store.pinnedWorkers = store.pinnedWorkers.filter((x) => x !== workerId);
    try { localStorage.setItem(PIN_KEY, JSON.stringify(store.pinnedWorkers)); } catch { /* ignore */ }
  }
  const q = { ...store.pendingQueue };
  delete q[workerId];
  store.pendingQueue = q;
  delete store.lastTurnElapsedMs[workerId];
  store.workers = store.workers.filter((w) => w.workerId !== workerId);
  if (store.selectedWorkerId === workerId) {
    selectWorker(store.workers[0]?.workerId ?? null);
  }
}

function applyWorkerMessages(d: {
  workerId?: string;
  localId?: string;
  messages?: WorkerMessageRecord[];
  truncated?: boolean;
  revision?: number;
}): void {
  if (!d?.workerId || d.workerId !== store.selectedWorkerId) return;
  const entry = findWorker(d.workerId);
  if (!entry) return;
  const rev = typeof d.revision === 'number' ? d.revision : (entry.messagesRevision ?? 0);
  entry.messages = Array.isArray(d.messages) ? d.messages : [];
  stampMessageAt(entry.messages);
  entry.messagesRevision = rev;
  entry.messagesTruncated = !!d.truncated;
  entry.messagesOmitted = false;
  if (d.localId && entry.activeLocalId !== d.localId) entry.activeLocalId = d.localId;
  // 整表到达：等高/更新 revision 时清空 tail（整表已含流式文本）；
  // 低 revision 的整表不覆盖高 revision 的局部更新（§8.5）。
  if (store.tail.workerId !== d.workerId || rev >= store.tail.revision) {
    resetTail();
  }
}

/** 消息客户端接收时间：按 id 稳定补齐（整表刷新不漂移）。 */
const messageAt = new Map<string, number>();
function stampMessageAt(records: WorkerMessageRecord[]): void {
  for (const rec of records) {
    if (typeof rec.at !== 'number') {
      const at = messageAt.get(rec.id) ?? Date.now();
      rec.at = at;
      messageAt.set(rec.id, at);
    }
  }
}

function applyWorkerChunk(d: {
  workerId?: string;
  localId?: string;
  record?: WorkerMessageRecord;
  revision?: number;
}): void {
  if (!d?.workerId || d.workerId !== store.selectedWorkerId) return;
  const rec = d.record;
  if (!rec?.id) return;
  const rev = typeof d.revision === 'number' ? d.revision : 0;
  if (store.tail.workerId !== d.workerId) {
    store.tail = { workerId: d.workerId, revision: rev, records: {}, order: [] };
  } else if (rev < store.tail.revision) {
    return; // 乱序旧帧，防回退
  } else {
    store.tail.revision = rev;
  }
  stampMessageAt([rec]);
  if (!(rec.id in store.tail.records)) store.tail.order.push(rec.id);
  store.tail.records[rec.id] = rec;
}

function applyWorkerStatus(d: {
  workerId?: string;
  localId?: string;
  status?: WorkerSlotStatus;
  busy?: boolean;
}): void {
  if (!d?.workerId) return;
  const entry = findWorker(d.workerId);
  if (!entry) return;
  const prevStatus = entry.status;
  if (d.status) entry.status = d.status;
  if (d.busy !== undefined) entry.busy = d.busy;
  noteBusyTransition(entry);
  // 轨迹投影：worker 状态迁移（仅真实变化，防帧重复刷屏）。
  if (d.status && d.status !== prevStatus) {
    const name = entry.label || entry.agentName || d.workerId;
    const zh: Record<string, string> = {
      starting: '启动中', idle: '空闲', running: '运行中', error: '出错', stopped: '已停止',
    };
    pushLog(d.status === 'error' ? 'error' : 'info', `Worker「${name}」→ ${zh[d.status] ?? d.status}`);
  }
  if (d.localId) {
    const s = (entry.sessions || []).find((x) => x.localId === d.localId);
    if (s) {
      if (d.status) s.status = d.status;
      if (d.busy !== undefined) s.busy = d.busy;
    }
  }
  // 空闲即无流：busy→idle 清空该 worker 的 tail 流式覆盖（整表帧缺失/乱序时
  // 兜底，否则最后一回合的行永远 streaming——计时器不冻结、复制按钮缺失）。
  if (d.busy === false && store.tail.workerId === d.workerId) resetTail();
}

// ── workflow 帧 ───────────────────────────────────────────────────────

function noteRunTransition(run: { runId: string; status: string; startedAt?: number }): void {
  if (run.status === 'running' && !run.startedAt && !store.wfStartOverride[run.runId]) {
    store.wfStartOverride[run.runId] = Date.now();
  }
  if (run.status === 'done' || run.status === 'error' || run.status === 'stopped') {
    delete store.wfStartOverride[run.runId];
  }
}

/** B14：run 进入终态时把摘要累积进本地历史（workflowId → 最近 5 次，按 runId 去重）。 */
function noteRunHistory(workflowId: string, run: WorkflowRun): void {
  if (run.status !== 'done' && run.status !== 'error' && run.status !== 'stopped') return;
  const list = store.wfRunHistory[workflowId] ?? [];
  const idx = list.findIndex((h) => h.runId === run.runId);
  const entry: WfRunSummary = {
    runId: run.runId,
    status: run.status,
    name: run.name || '',
    startedAt: run.startedAt ?? store.wfStartOverride[run.runId],
    finishedAt: run.finishedAt,
    lastError: run.lastError,
    reportPath: run.reportPath,
    steps: (run.steps || []).length,
  };
  if (idx >= 0) list.splice(idx, 1); // 同 run 状态刷新（error 覆盖 done）→ 移到最前
  list.unshift(entry);
  store.wfRunHistory[workflowId] = list.slice(0, 5);
}

function adoptRun(prev: WorkflowRun | undefined, run: WorkflowRun): WorkflowRun {
  noteRunTransition(run);
  if (!run.startedAt && prev?.startedAt) run.startedAt = prev.startedAt;
  if (!run.reportPath && prev?.reportPath) run.reportPath = prev.reportPath;
  return run;
}

function mergeWorkflows(d: { workspaceId?: string; workflows?: WorkflowListItem[] }): void {
  if (!Array.isArray(d?.workflows)) return;
  const incomingAll = d.workflows;
  const kept = store.workflows.filter((w) => w.workspaceId !== d.workspaceId);
  const incomingIds = new Set(incomingAll.map((w) => w.workflowId));
  const prevById = new Map(
    store.workflows
      .filter((w) => w.workspaceId === d.workspaceId)
      .map((w) => [w.workflowId, w]),
  );
  for (const item of incomingAll) {
    const prev = prevById.get(item.workflowId);
    if (item.run === undefined && prev?.run) {
      const statusMatches = !item.runStatus || item.runStatus === prev.run.status;
      if (statusMatches) item.run = prev.run;
    } else if (item.run) {
      item.run = adoptRun(prev?.run, item.run);
    }
    if (item.lastError === undefined && prev?.lastError !== undefined) item.lastError = prev.lastError;
    if (item.reportPath === undefined && prev?.reportPath) item.reportPath = prev.reportPath;
  }
  // 已消失但仍在运行/暂停的条目暂留一拍（避免编辑器闪烁），下次整表覆盖。
  for (const gone of prevById.values()) {
    if (incomingIds.has(gone.workflowId)) continue;
    if (gone.run && (gone.run.status === 'running' || gone.run.status === 'paused')) {
      incomingAll.push(gone);
    }
  }
  store.workflows = [...kept, ...incomingAll];
}

function resetWfEditor(workflowId: string | null): void {
  store.wf = {
    workflowId,
    script: '',
    metaName: '',
    metaDescription: '',
    diagnostics: null,
    filePath: '',
    storage: '',
    dirty: false,
    loading: !!workflowId,
  };
}

function applyWorkflowScript(d: {
  workflowId?: string;
  script?: string;
  diagnostics?: string | null;
  metaName?: string;
  metaDescription?: string;
  filePath?: string;
  storage?: WorkflowStorage;
}): void {
  if (!d?.workflowId) return;
  if (store.selectedWorkflowId !== d.workflowId) {
    // 其它标签/连接切走了活动项：只更新目录信息，不打扰当前编辑器。
    return;
  }
  if (store.wf.workflowId !== d.workflowId) resetWfEditor(d.workflowId);
  store.wf.loading = false;
  store.wf.script = d.script ?? '';
  store.wf.metaName = d.metaName ?? store.wf.metaName ?? '';
  store.wf.metaDescription = d.metaDescription ?? store.wf.metaDescription ?? '';
  store.wf.filePath = d.filePath ?? store.wf.filePath;
  store.wf.storage = d.storage ?? store.wf.storage;
  store.wf.diagnostics = d.diagnostics ? { ok: false, error: d.diagnostics } : null;
  store.wf.dirty = false;
}

function applyWorkflowState(d: {
  workspaceId?: string;
  workflowId?: string;
  run?: WorkflowRun;
  lastError?: string;
  reportPath?: string;
}): void {
  if (!d?.workflowId) return;
  const item = findWorkflow(d.workflowId);
  if (!item) return;
  if (d.run) {
    item.run = adoptRun(item.run, d.run);
    noteRunHistory(d.workflowId, d.run);
  }
  if (d.lastError !== undefined) item.lastError = d.lastError;
  if (d.reportPath !== undefined) item.reportPath = d.reportPath;
  else if (item.run?.reportPath) item.reportPath = item.run.reportPath;
}

function applyWorkflowDiagnostics(d: {
  workspaceId?: string;
  workflowId?: string;
  ok?: boolean;
  error?: string;
  name?: string;
  description?: string;
}): void {
  if (!d) return;
  if (d.workflowId && d.workflowId !== store.selectedWorkflowId) return;
  store.wf.diagnostics = {
    ok: !!d.ok,
    error: d.error,
    name: d.name,
    description: d.description,
  };
}

// ── 帧入口 ────────────────────────────────────────────────────────────

function applyFrame(frame: SseFrame): void {
  const d = frame.data as Record<string, unknown> | null;
  switch (frame.event) {
    case 'hello':
      if (d && typeof d.serverVersion === 'string') store.serverVersion = d.serverVersion;
      if (d && typeof d.stateSeq === 'number') store.stateSeq = d.stateSeq;
      break;
    case 'workspace/changed':
      if (d && Array.isArray(d.workspaces)) store.workspaces = d.workspaces as WorkspaceInfo[];
      break;
    case 'worker/changed':
      mergeWorkerChanged(d as { workspaceId?: string; worker?: WorkerUiEntry });
      break;
    case 'worker/removed':
      pushLog('warn', `Worker「${findWorker(d?.workerId as string)?.label || d?.workerId}」已停止并移除`);
      removeWorker(d?.workerId as string | undefined);
      break;
    case 'worker/focus':
      if (d?.workerId && d.workerId !== store.selectedWorkerId) selectWorker(d.workerId as string);
      break;
    case 'worker/messages':
      applyWorkerMessages(d as Parameters<typeof applyWorkerMessages>[0]);
      break;
    case 'worker/chunk':
      applyWorkerChunk(d as Parameters<typeof applyWorkerChunk>[0]);
      break;
    case 'worker/status':
      applyWorkerStatus(d as Parameters<typeof applyWorkerStatus>[0]);
      break;
    case 'worker/metrics':
      if (d?.workerId) store.metrics[d.workerId as string] = { ...(d as unknown as WorkerMetrics), at: Date.now() };
      break;
    case 'permission/requested':
      addPendingPermission(d as unknown as PendingPermissionInfo);
      break;
    case 'permission/resolved':
      removePending('permissions', d?.requestId as string | undefined);
      break;
    case 'confirm/requested':
      addPendingConfirm(d as unknown as PendingConfirmInfo);
      break;
    case 'confirm/resolved':
      removePending('confirms', d?.requestId as string | undefined);
      break;
    case 'elicitation/requested':
      addPendingElicitation(d as unknown as PendingElicitationInfo);
      break;
    case 'elicitation/resolved':
      removePending('elicitations', d?.requestId as string | undefined);
      break;
    case 'plan/requested':
      addPendingPlan(d as unknown as PendingPlanInfo);
      break;
    case 'plan/resolved':
      removePending('plans', d?.requestId as string | undefined);
      break;
    case 'notification/available':
      onNotificationAvailable(d as { workspaceId?: string; seq?: number });
      break;
    case 'notification/consumed':
      onNotificationConsumed(d as { workspaceId?: string; seq?: number });
      break;
    case 'config/changed':
      // 与 ChatACP 共享的 agents.json 被外部（ChatACP 侧）修改 → 热同步
      // theme 视觉参数与包名跟随（theme 块为共享配置；包名选择仍 COAX 本地）
      scheduleThemeSync();
      break;
    case 'workflow/changed':
      mergeWorkflows(d as { workspaceId?: string; workflows?: WorkflowListItem[] });
      break;
    case 'workflow/script':
      applyWorkflowScript(d as Parameters<typeof applyWorkflowScript>[0]);
      break;
    case 'workflow/state':
      applyWorkflowState(d as Parameters<typeof applyWorkflowState>[0]);
      break;
    case 'workflow/focus':
      if (d?.workflowId && d.workflowId !== store.selectedWorkflowId) {
        void selectWorkflow(d.workflowId as string);
      }
      break;
    case 'workflow/diagnostics':
      applyWorkflowDiagnostics(d as Parameters<typeof applyWorkflowDiagnostics>[0]);
      break;
    case 'workflow/exported': {
      const p = (d?.path as string) || '';
      pushLog('info', p ? `workflow 已导出：${p}` : 'workflow 导出失败');
      if (p) toast(`已导出：${p}`, 'ok');
      break;
    }
    case 'spectator/changed': {
      const list = (d?.spectators as SubagentSpectatorUi[]) || [];
      store.spectators = list;
      // T10：被观察的 spectator 已结束 → 退出只读视图（不残留空页）。
      if (store.ui.spectatorId && !list.some((s) => s.id === store.ui.spectatorId)) {
        store.ui.spectatorId = null;
      }
      break;
    }
    case 'agents/changed':
      scheduleRefresh();
      break;
    case 'log':
      pushLog(String(d?.level ?? 'info'), String(d?.message ?? ''));
      break;
    default:
      break;
  }
}

function addPendingPermission(p: PendingPermissionInfo): void {
  if (!p?.requestId) return;
  if (store.pending.permissions.some((x) => x.requestId === p.requestId)) return;
  store.pending.permissions.push(p);
  toast(`权限请求 · ${p.toolName || ''}`, 'info');
}

function addPendingConfirm(p: PendingConfirmInfo): void {
  if (!p?.requestId) return;
  if (store.pending.confirms.some((x) => x.requestId === p.requestId)) return;
  store.pending.confirms.push(p);
}

function addPendingElicitation(p: PendingElicitationInfo): void {
  if (!p?.requestId) return;
  if (store.pending.elicitations.some((x) => x.requestId === p.requestId)) return;
  store.pending.elicitations.push(p);
}

function addPendingPlan(p: PendingPlanInfo): void {
  if (!p?.requestId) return;
  if (store.pending.plans.some((x) => x.requestId === p.requestId)) return;
  store.pending.plans.push(p);
}

function removePending(
  bucket: 'permissions' | 'confirms' | 'elicitations' | 'plans',
  requestId: string | undefined,
): void {
  if (!requestId) return;
  const list = store.pending[bucket] as Array<{ requestId: string }>;
  const idx = list.findIndex((x) => x.requestId === requestId);
  if (idx >= 0) list.splice(idx, 1);
}

// ── B6：完成通知中心 ─────────────────────────────────────────────────

/** 已计入未读的 (workspaceId, seq)（防重复帧重复计数）。 */
const notifiedSeqs = new Set<string>();

function onNotificationAvailable(d: { workspaceId?: string; seq?: number }): void {
  if (typeof d?.seq !== 'number') return;
  const key = `${d.workspaceId ?? ''}:${d.seq}`;
  if (notifiedSeqs.has(key)) return;
  notifiedSeqs.add(key);
  store.notifUnread += 1;
  // 面板未打开时静默计数；打开时由 pollNotifications 拉取详情。
  if (store.notifOpen) void pollNotifications();
}

function onNotificationConsumed(d: { workspaceId?: string; seq?: number }): void {
  if (typeof d?.seq !== 'number') return;
  const key = `${d.workspaceId ?? ''}:${d.seq}`;
  if (notifiedSeqs.delete(key)) store.notifUnread = Math.max(0, store.notifUnread - 1);
}

/** 打开/关闭通知中心；打开时拉取未消费通知（拉取即 ack，符合查看即消费语义）。 */
export async function toggleNotifications(): Promise<void> {
  store.notifOpen = !store.notifOpen;
  if (store.notifOpen) await pollNotifications();
}

/** 拉取未消费完成通知并合并（按 seq 去重，最新在前）。 */
export async function pollNotifications(): Promise<void> {
  try {
    const res = await rpc<NotificationsPollResult>('notifications.poll', {});
    if (!res?.notices?.length) return;
    const bySeq = new Map(store.notifications.map((n) => [n.seq, n]));
    for (const n of res.notices) bySeq.set(n.seq, n);
    store.notifications = [...bySeq.values()].sort((a, b) => b.seq - a.seq).slice(0, 200);
    store.notifUnread = 0;
    notifiedSeqs.clear();
  } catch (e) {
    toastError(e, '拉取通知失败');
  }
}

/** 单条通知：点击跳转对应 worker（若仍在列表中）。 */
export function focusNoticeWorker(workerId: string): void {
  store.notifOpen = false;
  selectWorker(workerId);
}

// ── B8：加载更早消息 ─────────────────────────────────────────────────

/** workers.load_earlier：返回 beforeId 之前的消息（逆序最新在前）。 */
export async function loadEarlier(
  workerId: string,
  beforeId?: string,
  limit = 200,
): Promise<{ messages: WorkerMessageRecord[]; more: boolean } | null> {
  try {
    const res = await rpc<{
      messages?: WorkerMessageRecord[];
      more?: boolean;
    }>('workers.load_earlier', { workerId, beforeId, limit });
    return { messages: res?.messages ?? [], more: !!res?.more };
  } catch (e) {
    toastError(e, '加载更早消息失败');
    return null;
  }
}

function scheduleRefresh(): void {
  if (refreshTimer !== null) return;
  refreshTimer = window.setTimeout(() => {
    refreshTimer = null;
    void refreshState();
  }, 300);
}

// ── 状态拉取 / 收敛 ───────────────────────────────────────────────────

async function refreshState(): Promise<number> {
  try {
    const snap = await rpc<WorkerUiSnapshot>('state');
    applySnapshot(snap);
    return snap.stateSeq;
  } catch (e) {
    // C2：UNAUTHORIZED → token 失效，清掉回引导页（避免无限重连）。
    if (isRpcError(e, 'UNAUTHORIZED')) {
      clearToken();
      store.hasToken = false;
      store.bootFailed = false;
      disposeConnection();
      store.connection = 'connecting';
    }
    throw e;
  }
}

async function onConverged(): Promise<void> {
  // 每次收敛完成都恢复 per-connection 订阅（重连后连接态丢失）。
  try {
    await rpc('workers.select', { workerId: store.selectedWorkerId });
  } catch {
    /* server 未就绪时忽略，下轮重试 */
  }
  if (store.selectedWorkerId) armSelectSafety();
  if (store.selectedWorkflowId) {
    await rpc('workflow.select', {
      workspaceId: findWorkflow(store.selectedWorkflowId)?.workspaceId ?? effectiveWorkspaceId(),
      workflowId: store.selectedWorkflowId,
    }).catch(() => undefined);
  }
  if (!bootDone) {
    bootDone = true;
    store.booted = true;
    store.bootFailed = false;
    if (bootTimeoutTimer !== null) {
      window.clearTimeout(bootTimeoutTimer);
      bootTimeoutTimer = null;
    }
    restoreInitialSelection();
  }
}

/** 整表帧迟迟不到（server 未实现推送）时的保险 refetch。 */
function armSelectSafety(): void {
  if (selectSafetyTimer !== null) window.clearTimeout(selectSafetyTimer);
  selectSafetyTimer = window.setTimeout(() => {
    selectSafetyTimer = null;
    const w = findWorker(store.selectedWorkerId);
    if (w && w.messagesOmitted) void refreshState().catch(() => undefined);
  }, 1500);
}

function restoreInitialSelection(): void {
  const saved = lsGet(SELECTED_KEY);
  if (saved && store.workers.some((w) => w.workerId === saved)) {
    selectWorker(saved);
    return;
  }
  if (store.workers.length > 0) selectWorker(store.workers[0].workerId);
}

/** 启动：token → SSE → 收敛。无 token 时停在引导页。 */
export function boot(): void {
  const t = resolveToken();
  store.hasToken = !!t.token;
  if (!t.token) return;
  store.bootFailed = false;
  // C2：15s 未收敛 → gate 引导（server 未响应）。
  if (bootTimeoutTimer !== null) window.clearTimeout(bootTimeoutTimer);
  bootTimeoutTimer = window.setTimeout(() => {
    bootTimeoutTimer = null;
    if (!store.booted) store.bootFailed = true;
  }, 15_000);
  // 主题包恢复（themes.list 需要 token；失败静默 → 基础 dark/light）
  void initThemePack().catch(() => undefined);
  sseClient = connectSse({
    getState: refreshState,
    onFrame: applyFrame,
    onStatus: (s) => {
      if (store.connection !== s) {
        // 轨迹投影：连接状态迁移（dsh 轨迹页语义：连接事件可回溯）。
        pushLog('info', `连接 → ${s === 'connected' ? '已连接' : s === 'reconnecting' ? '重连中' : '连接中'}`);
      }
      store.connection = s;
    },
    onReady: () => {
      void onConverged();
    },
  });
}

export function disposeConnection(): void {
  sseClient?.close();
  sseClient = null;
  bootDone = false;
  if (bootTimeoutTimer !== null) {
    window.clearTimeout(bootTimeoutTimer);
    bootTimeoutTimer = null;
  }
}

export async function reload(): Promise<void> {
  await refreshState();
  await onConverged();
}

// ── 订阅切换 ──────────────────────────────────────────────────────────

export function setWorkspaceFilter(id: string): void {
  store.workspaceFilter = id;
  lsSet(FILTER_KEY, id);
}

/**
 * 选择 worker（唯一选择路径）。切选瞬间先清空转录区（messagesOmitted 语义），
 * 等 server 推 worker/messages 整表后重建。
 */
export function selectWorker(workerId: string | null): void {
  store.ui.spectatorId = null; // T10：回到 worker 聊天即退出只读观察
  if (store.selectedWorkerId === workerId) return;
  store.selectedWorkerId = workerId;
  store.ui.mainView = 'chat'; // 选中行 = 回聊天主区（新建 Hub 页面自动退出）
  resetTail();
  if (workerId) {
    delete store.attention[workerId];
    const entry = findWorker(workerId);
    if (entry) {
      entry.messages = undefined;
      entry.messagesOmitted = true;
    }
    armSelectSafety();
  }
  lsSet(SELECTED_KEY, workerId ?? '');
  void rpc('workers.select', { workerId }).catch(() => undefined);
}

// ── worker 操作 ───────────────────────────────────────────────────────

export async function sendText(text: string, images?: AttachImage[]): Promise<void> {
  const w = selectedWorker();
  const body = text.trim();
  if (!w || (!body && !images?.length)) return;
  // A1：worker 正忙 → 入队（busy→idle 自动 flush），不丢消息。
  if (w.busy) {
    enqueuePendingText(w.workerId, body, images);
    return;
  }
  try {
    await rpc<WorkerSendData>('workers.send', {
      workerId: w.workerId,
      localId: w.activeLocalId,
      text: body,
      images,
      wait: false,
    });
  } catch (e) {
    // WORKER_BUSY（竞态：进入时 idle，服务端已被占）→ 入队重试。
    if (isRpcError(e, 'WORKER_BUSY')) {
      enqueuePendingText(w.workerId, body, images);
      return;
    }
    toastError(e, '发送失败');
  }
}

export async function cancelActive(): Promise<void> {
  const w = selectedWorker();
  if (!w) return;
  try {
    await rpc('workers.cancel', { workerId: w.workerId, localId: w.activeLocalId });
  } catch (e) {
    toastError(e, '取消失败');
  }
}

/** B2：编辑最后一条 user 消息并重放（rewind —— 截断该消息及之后内容，以新文本重发）。 */
export async function rewindMessage(workerId: string, localId: string | undefined, messageId: string, text: string): Promise<void> {
  const body = text.trim();
  if (!body) return;
  try {
    await rpc('workers.rewind', { workerId, localId, messageId, text: body });
    toast('已重放', 'ok');
  } catch (e) {
    toastError(e, '重放失败');
    throw e;
  }
}

/** B1：删除单条消息（confirm 由调用方负责）。 */
export async function deleteMessage(workerId: string, localId: string | undefined, messageId: string): Promise<void> {
  try {
    await rpc('workers.message.delete', { workerId, localId, messageId });
    toast('已删除', 'ok');
  } catch (e) {
    toastError(e, '删除失败');
  }
}

/** B1：Fork —— 新建会话并复制上下文（到该消息为止）。 */
export async function forkSession(workerId: string, localId: string | undefined, messageId?: string): Promise<void> {
  try {
    await rpc('workers.sessions.fork', { workerId, localId, messageId });
    toast('已创建分叉会话', 'ok');
  } catch (e) {
    toastError(e, '分叉失败');
  }
}

/** 删除 worker（busy 时由调用方先确认 force）。乐观移除（对齐 panel.js）。 */
export function stopWorker(workerId: string, force: boolean): void {
  store.workers = store.workers.filter((w) => w.workerId !== workerId);
  if (store.selectedWorkerId === workerId) {
    selectWorker(store.workers[0]?.workerId ?? null);
  }
  void rpc('workers.stop', { workerId, force }).catch((e) => {
    toastError(e, '删除失败');
    void refreshState();
  });
}

export async function setModel(modelId: string, workerId?: string): Promise<void> {
  const w = workerId ? findWorker(workerId) : selectedWorker();
  if (!w || !modelId) return;
  try {
    await rpc('workers.set_model', { workerId: w.workerId, modelId });
  } catch (e) {
    toastError(e, '切换模型失败');
  }
}

export async function setNotifyMode(mode: WorkerNotifyMode): Promise<void> {
  const w = selectedWorker();
  if (!w) return;
  try {
    const res = await rpc<{
      notifyMode?: WorkerNotifyMode;
      notifyEnabled?: boolean;
      notifyPending?: boolean;
    }>('workers.set_notify', { workerId: w.workerId, localId: w.activeLocalId, mode });
    w.notifyMode = res?.notifyMode ?? mode;
    w.notifyEnabled = res ? res.notifyEnabled ?? mode !== 'none' : mode !== 'none';
    w.notifyPending = res?.notifyPending ?? false;
  } catch (e) {
    toastError(e, '通知模式切换失败');
  }
}

export async function switchAgent(agentName: string, workerId?: string): Promise<void> {
  const w = workerId ? findWorker(workerId) : selectedWorker();
  if (!w || !agentName || agentName === w.agentName) return;
  try {
    await rpc('workers.switch_agent', { workerId: w.workerId, agentName });
  } catch (e) {
    toastError(e, '切换 Agent 失败');
  }
}

export async function focusSession(localId: string): Promise<void> {
  const w = selectedWorker();
  if (!w || !localId) return;
  try {
    await rpc('workers.focus_session', { workerId: w.workerId, localId });
    w.activeLocalId = localId;
  } catch (e) {
    toastError(e, '切换会话失败');
  }
}

export async function newSessionHere(): Promise<void> {
  const w = selectedWorker();
  if (!w) return;
  try {
    await rpc('workers.sessions.new', { workerId: w.workerId });
  } catch (e) {
    toastError(e, '新建对话失败');
  }
}

export async function addSessionTab(): Promise<void> {
  const w = selectedWorker();
  if (!w) return;
  try {
    await rpc('workers.sessions.add', { workerId: w.workerId });
  } catch (e) {
    toastError(e, '新建进程 Tab 失败');
  }
}

/** R3-P0-2：关闭会话 Tab。最后一个 Tab 服务端拒绝；前端 toast。 */
export async function closeSessionTab(localId: string): Promise<void> {
  const w = selectedWorker();
  if (!w || !localId) return;
  if ((w.sessions || []).length <= 1) {
    toast('至少保留一个会话', 'info');
    return;
  }
  try {
    await rpc('workers.sessions.close', { workerId: w.workerId, localId });
  } catch (e) {
    toastError(e, '关闭会话失败');
  }
}

export async function loadHistorySession(sessionId: string): Promise<void> {
  const w = selectedWorker();
  if (!w || !sessionId) return;
  try {
    await rpc('workers.sessions.load', { workerId: w.workerId, sessionId });
  } catch (e) {
    toastError(e, '加载会话失败');
  }
}

export async function listSessions(cursor?: string): Promise<SessionListResult> {
  const w = selectedWorker();
  if (!w) return { entries: [], hasMore: false };
  return rpc<SessionListResult>('workers.sessions.list', {
    workerId: w.workerId,
    ...(cursor ? { cursor } : {}),
  });
}

export interface CreateWorkerArgs {
  workspaceId: string;
  agentName: string;
  duty: WorkerDutyId;
  label?: string;
  forceNew?: boolean;
  /** 首选用模型 id（spawn 时传给 agent；缺省用 agent 默认模型）。 */
  modelId?: string;
  /** 'hub' = 专属 Primary 会话（仅面板；不进 duty 池、不注入 duty 提示词）。 */
  role?: 'worker' | 'hub';
}

/** 创建 Worker / Hub（role='hub'）。返回创建的 Worker 条目（SSE 慢时可立即拿到 id）。 */
export async function createWorker(args: CreateWorkerArgs): Promise<WorkerListItem | null> {
  return await rpc<WorkerListItem | null>('workers.create', args);
}

// ── 工作区自管理（v3 primary hub：面板独立添加/移除工作区）────────────

/** 注册工作区（persistent → 落盘 ~/.chatacp/worker-server/workspaces.json，重启仍在）。 */
export async function registerWorkspace(
  workspacePath: string,
  name?: string,
  persistent = true,
): Promise<void> {
  await rpcOk('workspaces.register', {
    workspacePath,
    name: name?.trim() || undefined,
    persistent,
  });
  await reload();
}

// ── B3：@ 引用文件树（工作区相对路径列表，缓存 60s） ────────────────────

let workspaceFilesCache: { at: number; files: string[] } | null = null;

/** B3：工作区文件树（@ 引用数据源）。返回相对路径数组；失败返回空并 toast。 */
export async function listWorkspaceFiles(force = false): Promise<string[]> {
  if (!force && workspaceFilesCache && Date.now() - workspaceFilesCache.at < 60_000) {
    return workspaceFilesCache.files;
  }
  try {
    const res = await rpc<WorkspaceFilesResult>('workspaces.files', {});
    workspaceFilesCache = { at: Date.now(), files: res.files ?? [] };
  } catch (e) {
    toastError(e, '获取工作区文件失败');
    workspaceFilesCache = { at: Date.now(), files: [] };
  }
  return workspaceFilesCache.files;
}

/** 移除已注册工作区（不影响磁盘目录；过滤选中该区时回退到全部）。 */
export async function unregisterWorkspace(workspaceId: string): Promise<void> {
  await rpcOk('workspaces.unregister', { workspaceId });
  if (store.workspaceFilter === workspaceId) setWorkspaceFilter('__all__');
  await reload();
}

// ── pending 响应 ──────────────────────────────────────────────────────

export async function respondPermission(requestId: string, optionId: string | null): Promise<boolean> {
  try {
    await rpc('permissions.respond', { requestId, optionId });
    return true;
  } catch (e) {
    toastError(e, '权限响应失败');
    return false;
  }
}

export async function respondConfirm(requestId: string, approved: boolean): Promise<void> {
  try {
    await rpc('confirms.respond', { requestId, approved });
  } catch (e) {
    toastError(e, '确认响应失败');
  }
}

export async function respondElicitation(
  requestId: string,
  payload: { values?: Record<string, unknown>; cancelled?: boolean },
): Promise<boolean> {
  try {
    await rpc('elicitation.respond', { requestId, ...payload });
    return true;
  } catch (e) {
    toastError(e, 'Elicitation 响应失败');
    return false;
  }
}

/** plan.respond（approve / reject / edit+text）。edit 反馈由服务端注入为 user 消息。 */
export async function respondPlan(
  requestId: string,
  action: 'approve' | 'reject' | 'edit',
  text?: string,
): Promise<void> {
  try {
    await rpc('plan.respond', { requestId, action, text });
  } catch (e) {
    toastError(e, '计划响应失败');
  }
}

// ── open file / export ────────────────────────────────────────────────

export async function openFile(path: string, workspaceId?: string): Promise<void> {
  if (!path) return;
  const wsId = workspaceId || findWorker(store.selectedWorkerId)?.workspaceId || effectiveWorkspaceId();
  try {
    const res = await rpc<{ path?: string; opened?: boolean }>('open_file', { workspaceId: wsId, path });
    if (res?.opened) {
      toast(`已在编辑器打开：${res.path ?? path}`, 'ok');
      return;
    }
    // 宿主离线 / 打开失败：诚实反馈 + 复制路径兜底（不假成功）。
    try {
      await navigator.clipboard.writeText(path);
      toast(`无法在编辑器中打开（宿主未连接），路径已复制到剪贴板：${path}`, 'error');
    } catch {
      toast(`无法在编辑器中打开（宿主未连接）。路径：${path}`, 'error');
    }
  } catch (e) {
    toastError(e, '打开文件失败');
  }
}

/** open_diff：服务端真实行级 diff（磁盘 vs agent 改动前基线）。 */
export async function openDiff(
  workerId: string,
  path: string,
  workspaceId?: string,
): Promise<FileDiffResult | null> {
  const wsId = workspaceId || findWorker(workerId)?.workspaceId || effectiveWorkspaceId();
  try {
    return await rpc<FileDiffResult>('open_diff', { workerId, workspaceId: wsId, path });
  } catch (e) {
    toastError(e, '获取 diff 失败');
    return null;
  }
}

/** workers.revert_file：写回 agent 改动前基线（新增文件 → 删除）。 */
export async function revertFile(workerId: string, path: string): Promise<boolean> {
  try {
    const res = await rpc<{ path?: string; reverted?: boolean }>('workers.revert_file', {
      workerId,
      path,
    });
    toast(res?.reverted ? `已还原：${res.path ?? path}` : '已请求还原', 'ok');
    return !!res?.reverted;
  } catch (e) {
    toastError(e, '还原失败');
    return false;
  }
}

/** R3-P0-3：Keep All — 仅清 writtenFiles banner（磁盘改动保留）。 */
export async function dismissWrites(workerId: string): Promise<boolean> {
  try {
    await rpc('workers.dismiss_writes', { workerId });
    toast('已全部保留', 'ok');
    return true;
  } catch (e) {
    toastError(e, '保留失败');
    return false;
  }
}

/** R3-P0-3：Undo All — 优先 workers.revert_all；失败时回退逐文件还原。 */
export async function revertAllWrites(workerId: string): Promise<boolean> {
  try {
    const res = await rpc<{
      ok?: boolean;
      reverted?: string[];
      errors?: Array<{ path?: string; error?: string }>;
    }>('workers.revert_all', { workerId });
    const errs = res?.errors || [];
    if (errs.length) {
      for (const e of errs.slice(0, 3)) {
        toast(`${e.path || '文件'}：${e.error || '还原失败'}`, 'error');
      }
      if (errs.length > 3) toast(`另有 ${errs.length - 3} 个文件还原失败`, 'error');
    } else {
      toast(`已全部还原（${(res?.reverted || []).length} 个文件）`, 'ok');
    }
    return errs.length === 0;
  } catch (e) {
    // 回退：顺序逐文件（老服务端无 revert_all 时）
    const w = findWorker(workerId);
    const files = [...(w?.writtenFiles || [])];
    if (!files.length) {
      toastError(e, '全部还原失败');
      return false;
    }
    let failed = 0;
    for (const f of files) {
      const ok = await revertFile(workerId, f.path);
      if (!ok) failed += 1;
    }
    if (failed === 0) toast('已全部还原', 'ok');
    return failed === 0;
  }
}

export async function exportSession(filename: string, markdown: string): Promise<void> {
  const w = selectedWorker();
  if (!w) return;
  try {
    const res = await rpc<{ path?: string }>('workers.export_session', {
      workerId: w.workerId,
      filename,
      markdown,
    });
    toast(res?.path ? `已导出：${res.path}` : '已导出', 'ok');
  } catch (e) {
    toastError(e, '导出失败');
  }
}

// ── workflow 编辑器 ───────────────────────────────────────────────────

export async function selectWorkflow(workflowId: string | null): Promise<void> {
  if (store.selectedWorkflowId === workflowId) return;
  store.selectedWorkflowId = workflowId;
  resetWfEditor(workflowId);
  if (scriptDebounceTimer !== null) window.clearTimeout(scriptDebounceTimer);
  if (validateDebounceTimer !== null) window.clearTimeout(validateDebounceTimer);
  if (!workflowId) return;
  const wf = findWorkflow(workflowId);
  try {
    await rpc('workflow.select', { workspaceId: wf?.workspaceId ?? effectiveWorkspaceId(), workflowId });
  } catch (e) {
    toastError(e, '打开工作流失败');
    store.wf.loading = false;
  }
}

/** 编辑器输入（由 WorkflowView 调用）：200ms 防抖 update_script + 400ms lint。 */
export function onWfScriptInput(script: string): void {
  store.wf.script = script;
  store.wf.dirty = true;
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  if (scriptDebounceTimer !== null) window.clearTimeout(scriptDebounceTimer);
  scriptDebounceTimer = window.setTimeout(() => {
    scriptDebounceTimer = null;
    if (store.selectedWorkflowId !== wfId) return;
    void rpc('workflow.update_script', { workflowId: wfId, script: store.wf.script })
      .then(() => {
        store.wf.dirty = false;
      })
      .catch((e) => toastError(e, '脚本保存失败'));
  }, 200);
  if (validateDebounceTimer !== null) window.clearTimeout(validateDebounceTimer);
  validateDebounceTimer = window.setTimeout(() => {
    validateDebounceTimer = null;
    if (store.selectedWorkflowId !== wfId) return;
    void rpc('workflow.validate', { workflowId: wfId }).catch(() => undefined);
  }, 400);
}

export async function validateWorkflow(deep: boolean): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  try {
    const res = await rpc<WorkflowDiagnosticsInfo>('workflow.validate', { workflowId: wfId, deep });
    store.wf.diagnostics = {
      ok: !!res?.ok,
      error: res?.error,
      name: res?.name,
      description: res?.description,
    };
  } catch (e) {
    store.wf.diagnostics = { ok: false, error: (e as Error).message };
  }
}

export async function runWorkflow(input: string, notifyPrimary = false): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  try {
    await rpc('workflow.run', { workflowId: wfId, input, wait: false, notifyPrimary });
  } catch (e) {
    toastError(e, '运行失败');
  }
}

export async function stopWorkflow(): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  try {
    await rpc('workflow.stop', { workflowId: wfId });
  } catch (e) {
    toastError(e, '停止失败');
  }
}

export async function resumeWorkflow(): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  try {
    await rpc('workflow.resume', { workflowId: wfId });
  } catch (e) {
    toastError(e, '继续失败');
  }
}

export async function createWorkflow(label: string, storage: WorkflowStorage): Promise<void> {
  const workspaceId = effectiveWorkspaceId();
  if (!workspaceId) throw new Error('无已注册工作区');
  const res = await rpc<{ workflowId?: string }>('workflow.create', { workspaceId, label, storage });
  if (res?.workflowId) await selectWorkflow(res.workflowId);
}

export async function openFromLibrary(scriptFile: string): Promise<void> {
  const workspaceId = effectiveWorkspaceId();
  if (!workspaceId) throw new Error('无已注册工作区');
  await rpc('workflow.open_from_library', { workspaceId, scriptFile });
}

export async function saveWorkflowAs(name: string): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  await rpc('workflow.save_as', { workflowId: wfId, name });
}

export async function renameWorkflow(currentStem: string, newStem: string): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  await rpc('workflow.rename', { workflowId: wfId, currentStem, newStem });
}

export async function moveWorkflow(storage: WorkflowStorage): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  await rpc('workflow.move_to', { workflowId: wfId, storage });
}

export async function importWorkflow(path: string): Promise<void> {
  const workspaceId = effectiveWorkspaceId();
  if (!workspaceId) throw new Error('无已注册工作区');
  await rpc('workflow.import', { workspaceId, path });
}

export async function deleteWorkflow(): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  await rpc('workflow.delete', { workflowId: wfId });
  await selectWorkflow(null);
}

export async function revealWorkflow(): Promise<void> {
  const wfId = store.selectedWorkflowId;
  if (!wfId) return;
  try {
    const res = await rpc<{ path?: string; shown?: boolean }>('workflow.show_in_explorer', { workflowId: wfId });
    const p = res?.path || store.wf.filePath;
    if (res?.shown && p) {
      toast(`已在资源管理器中显示：${p}`, 'ok');
      return;
    }
    if (p) {
      try {
        await navigator.clipboard.writeText(p);
        toast(`路径已复制：${p}`, 'ok');
      } catch {
        toast(`文件：${p}`, 'info');
      }
    } else {
      toast('未获取到文件路径', 'error');
    }
  } catch (e) {
    toastError(e, '显示文件失败', { label: '重试', run: () => void revealWorkflow() });
  }
}

// ── UI 状态 ───────────────────────────────────────────────────────────

/** T10：观察 subagent spectator（只读转录，不占用 Worker 选择；再次点击退出）。 */
export function selectSpectator(id: string | null): void {
  store.ui.spectatorId = store.ui.spectatorId === id ? null : id;
}

/** T10：按 id 查找 spectator。 */
export function findSpectator(id: string | null | undefined) {
  if (!id) return null;
  return store.spectators.find((s) => s.id === id) || null;
}

export function setSidebarWidth(w: number): void {
  store.ui.sidebarWidth = clampWidth(w);
  lsSet(SIDEBAR_W_KEY, String(store.ui.sidebarWidth));
}

export function toggleSidebar(): void {
  store.ui.sidebarCollapsed = !store.ui.sidebarCollapsed;
  lsSet(COLLAPSED_KEY, store.ui.sidebarCollapsed ? '1' : '0');
}

export function openModal(modal: NonNullable<UiModal>): void {
  store.modal = modal;
}

/** B9：命令面板开关（Ctrl+K / Ctrl+Shift+O / composer `/` 斜杠）。 */
export function toggleCommandPalette(open?: boolean): void {
  store.ui.cmdkOpen = open ?? !store.ui.cmdkOpen;
}

/**
 * 运行轨迹页开关（Round-7：日志从 footer 小弹层升级为独立大页；命令面板
 * 「打开日志面板」/侧栏按钮/`Esc` 关闭同走这里）。打开 = mainView 切到 logs。
 */
export function toggleLogs(open?: boolean): void {
  store.ui.logsOpen = open ?? !store.ui.logsOpen;
  if (store.ui.logsOpen) {
    store.ui.mainView = 'logs';
  } else if (store.ui.mainView === 'logs') {
    store.ui.mainView = 'chat';
  }
}

/** 运行轨迹页清空（仅本地缓冲，不影响 server 侧日志）。 */
export function clearLogs(): void {
  store.logs = [];
}

/** D14：预填充 composer（建议提示词点击；seq 递增保证同文本也能再次触发）。 */
export function prefillComposer(workerId: string, text: string): void {
  const prev = store.ui.prefill;
  store.ui.prefill = { workerId, text, seq: (prev?.seq ?? 0) + 1 };
}

export function closeModal(): void {
  store.modal = null;
}

export function confirmModal(title: string, message: string, onOk: () => void, opts?: { danger?: boolean; confirmText?: string }): void {
  store.modal = { kind: 'confirm', title, message, onOk, danger: opts?.danger, confirmText: opts?.confirmText };
}

export function promptModal(title: string, onOk: (v: string) => void, opts?: { label?: string; value?: string; placeholder?: string }): void {
  store.modal = {
    kind: 'prompt',
    title,
    onOk,
    label: opts?.label,
    value: opts?.value ?? '',
    placeholder: opts?.placeholder,
  };
}
