<script setup lang="ts">
import './MessageRow.styles.css';
import { computed, onBeforeUnmount, nextTick, onMounted, ref, watch, watchEffect, type Component } from 'vue';
import type { PendingPlanInfo, WorkerMessageRecord } from '../api/types';
import { fmtFull, fmtRelative, fmtTokens, roleLabel, toolKindClass, toolStatusText } from '../util/format';
import { toolStatusIconKey } from '../util/toolIcons';
import { enhanceMarkdown, escapeHtml, renderMarkdown } from '../util/markdown';
import ToolIcon from './ToolIcon.vue';
import { Brain, ChevronRight, CircleCheck, CircleMinus, CircleX, LoaderCircle } from '@lucide/vue';
import {
  activeSessionOf,
  confirmModal,
  deleteMessage,
  findWorker,
  forkSession,
  openFile,
  prefillComposer,
  respondPlan,
  rewindMessage,
  sendText,
  store,
  toast,
} from '../stores/store';

const props = defineProps<{
  record: WorkerMessageRecord;
  streaming?: boolean;
  /** 是否 transcript 中最后一条 user 消息（B1：仅此条可编辑重放）。 */
  isLastUser?: boolean;
  /** 是否回合末最后一条 assistant 消息（B1：此处展示 usage 摘要）。 */
  isTurnEnd?: boolean;
  /** T10：只读模式（subagent spectator 观察）——隐藏操作条与 plan 审批，防作用于错误目标。 */
  readonly?: boolean;
  /** error 行重试：上一条 user 消息文本（点击回填 composer，不自动发送）。 */
  retryText?: string;
}>();

const expanded = ref(false);
const mdRoot = ref<HTMLElement | null>(null);
const planFeedback = ref(false);
const planText = ref('');

// ── T4：流式 markdown 100ms 节流（cindy 语义）──────────────────────────
// 流式期间每个 chunk 文本都不同、渲染缓存无效，全量 re-parse 会卡长回复；
// 节流到 100ms 一次，流式结束立即冲刷最终文本。
const mdText = ref(props.record.text);
let mdThrottleTimer: number | null = null;
watch(
  () => [props.record.text, props.streaming] as const,
  ([text, streaming]) => {
    if (!streaming) {
      if (mdThrottleTimer !== null) {
        window.clearTimeout(mdThrottleTimer);
        mdThrottleTimer = null;
      }
      mdText.value = text;
      return;
    }
    if (mdThrottleTimer !== null) return;
    mdThrottleTimer = window.setTimeout(() => {
      mdThrottleTimer = null;
      mdText.value = props.record.text;
    }, 100);
  },
  { immediate: true },
);
onBeforeUnmount(() => {
  if (mdThrottleTimer !== null) window.clearTimeout(mdThrottleTimer);
});

/**
 * duty 注入折叠（ChatACP UserRow dutyParts 对齐）：worker 发送的 prompt =
 * 职责注入头 + \n\n---\n\n + 用户文本；把注入头折叠成 details 卡，气泡只显用户正文。
 * 必须先于 mdHtml 定义（后者引用）。
 */
const dutyFold = computed<{ head: string; body: string } | null>(() => {
  if ((props.record.role || 'assistant') !== 'user') return null;
  const t = props.record.text || '';
  const sep = '\n\n---\n\n';
  const idx = t.indexOf(sep);
  if (idx > 0 && t.startsWith('[ChatACP Worker')) {
    return { head: t.slice(0, idx), body: t.slice(idx + sep.length) };
  }
  return null;
});

const mdHtml = computed(() => {
  if (props.record.kind === 'tool' || props.record.kind === 'error') return '';
  if (props.record.kind === 'thought') return '';
  // duty 折叠时只渲染用户正文（注入头进 details 卡）。
  const t = dutyFold.value ? dutyFold.value.body : mdText.value;
  // 超长渲染截断（legacy MAX_RENDER_CHARS 语义）：仅历史（非流式）消息，
  // 头部 120k + 提示条；完整文本仍可复制 / 导出。
  if (!props.streaming && t.length > MAX_RENDER_CHARS) {
    return (
      renderMarkdown(t.slice(0, MAX_RENDER_CHARS)) +
      '<div class="msg-truncated">… 内容过长已截断（复制按钮可获得完整内容）</div>'
    );
  }
  return renderMarkdown(t);
});

/** legacy MAX_RENDER_CHARS：超出后仅渲染头部 + 截断提示。 */
const MAX_RENDER_CHARS = 120_000;

watch(
  () => [mdHtml.value, props.streaming] as const,
  () => {
    if (!mdHtml.value) return;
    void nextTick(() => {
      if (mdRoot.value) void enhanceMarkdown(mdRoot.value, !!props.streaming);
    });
  },
  { immediate: true },
);

const thoughtPreview = computed(() => {
  const lines = String(props.record.text || '')
    .split('\n')
    .map((l) => l.trim())
    .filter(Boolean);
  if (!lines.length) return '';
  // ChatACP latestThoughtPreview 语义：折叠预览取最新输出（末行）——
  // 单行省略会截尾，取首行会把流式推进藏住。
  const preview = lines[lines.length - 1];
  return preview.length > 280 ? preview.slice(0, 280) : preview;
});

// ── thought 时长台账（ChatACP "Thought for Xs" 对齐）──────────────────
// 流式首见记录起点，转非流式冻结终点；重放记录无时长（不伪造历史）。
// 有界：超过 600 条丢弃最旧一半。

/** 计算层模块作用域：跨实例共享台账（同 record id 只记一次）。 */
const thoughtTimes = new Map<string, { start: number; end?: number }>();

function thoughtDuration(id: string, streaming: boolean): number | undefined {
  if (thoughtTimes.size > 600) {
    let drop = 300;
    for (const k of thoughtTimes.keys()) {
      thoughtTimes.delete(k);
      if (--drop <= 0) break;
    }
  }
  const now = Date.now();
  let t = thoughtTimes.get(id);
  if (streaming) {
    if (!t) {
      t = { start: now };
      thoughtTimes.set(id, t);
    }
    return now - t.start;
  }
  if (t && t.end === undefined) t.end = now;
  return t && t.end !== undefined ? t.end - t.start : undefined;
}

function fmtThinkDur(ms: number): string {
  const s = Math.max(1, Math.round(ms / 1000));
  if (s < 60) return `${s}s`;
  return `${Math.floor(s / 60)}m${s % 60 ? `${s % 60}s` : ''}`;
}

const frozenThinkDur = computed(() => {
  if (props.record.kind !== 'thought') return '';
  const dur = thoughtDuration(props.record.id, false);
  return dur !== undefined && dur >= 3000 ? ` · ${fmtThinkDur(dur)}` : '';
});

// 台账登记必须独立于渲染（computed 惰性：流式期间三元短路不会碰 frozenThinkDur，
// 台账永远记不到起点 → 结束后无冻结时长）。watchEffect 跟随 streaming 翻转幂等登记。
watchEffect(() => {
  if (props.record.kind !== 'thought') return;
  thoughtDuration(props.record.id, !!props.streaming);
});

const nowTick = ref(Date.now());
let tickTimer: number | null = null;
watch(
  () => !!props.streaming,
  (on) => {
    if (tickTimer !== null) window.clearInterval(tickTimer);
    tickTimer = null;
    if (on) tickTimer = window.setInterval(() => (nowTick.value = Date.now()), 1000);
  },
  { immediate: true },
);
onMounted(() => {
  if (props.streaming && tickTimer === null) {
    tickTimer = window.setInterval(() => (nowTick.value = Date.now()), 1000);
  }
});
onBeforeUnmount(() => {
  if (tickTimer !== null) window.clearInterval(tickTimer);
});
const thinkElapsed = computed(() => {
  if (!props.streaming || !props.record.at) return 0;
  return Math.max(0, Math.floor((nowTick.value - props.record.at) / 1000));
});

const isTool = computed(() => props.record.kind === 'tool');
const toolExpandable = computed(
  () => isTool.value && (!!props.record.detailSections?.length || !!props.record.detail),
);
/** T2：单动作行——无展开内容但有 path（read/list 点击开文件；write/edit 亦可打开定位）。 */
const toolActionable = computed(() => isTool.value && !toolExpandable.value && !!props.record.path);
const toolStatusCls = computed(() => {
  const k = toolStatusIconKey(props.record.status);
  return k === 'ok' ? 'ok' : k === 'err' ? 'err' : k === 'run' ? 'run' : '';
});
/** ChatACP statusAttr 词汇：completed / failed / running / cancelled（CSS 按 data-status 着色）。 */
const chatStatusAttr = computed(() => {
  const s = String(props.record.status || '').toLowerCase();
  if (/^(completed|done|success|ok)$/.test(s)) return 'completed';
  if (/^(error|failed)$/.test(s)) return 'failed';
  if (/^(pending|running|in_progress)$/.test(s)) return 'running';
  return undefined;
});
/** 状态图标（✓/✗/旋转弧/取消，ChatACP ToolStatus lucide 同款）；未知状态回退文字。 */
const statusIconComp = computed<Component | null>(() => {
  switch (toolStatusIconKey(props.record.status)) {
    case 'ok': return CircleCheck;
    case 'err': return CircleX;
    case 'run': return LoaderCircle;
    case 'cancelled': return CircleMinus;
    default: return null;
  }
});

/** 详情段 kind 语义（ChatACP tool-sec data-kind：input/output/content/diff/terminal/locations）。 */
function secKind(sec: { label?: string; kind?: string }): string {
  const k = String(sec.kind || sec.label || '').toLowerCase();
  if (/input|参数|命令|command/.test(k)) return 'input';
  if (/output|结果|result/.test(k)) return 'output';
  if (/content|listing|内容/.test(k)) return 'content';
  if (/diff|patch|差异/.test(k)) return 'diff';
  if (/terminal|终端/.test(k)) return 'terminal';
  if (/location|位置/.test(k)) return 'locations';
  return '';
}

/** 详情体一键复制（ChatACP DetailPre 对齐；1.2s ✓ 反馈）。 */
const copiedSec = ref<number | null>(null);
let copiedSecTimer: number | null = null;
async function copyDetail(text: string, index: number): Promise<void> {
  try {
    await navigator.clipboard.writeText(text);
    copiedSec.value = index;
    if (copiedSecTimer !== null) window.clearTimeout(copiedSecTimer);
    copiedSecTimer = window.setTimeout(() => (copiedSec.value = null), 1200);
  } catch {
    /* clipboard 不可用时静默 */
  }
}
/** T1：toolKind 语义色（色缘 + 图标前景共用 --wcs-kind-color）。 */
const kindCls = computed(() => toolKindClass(props.record.toolKind));

const sysLabel = computed(() => roleLabel(props.record));
const isUser = computed(() => (props.record.role || 'assistant') === 'user');
const isPrimaryInject = computed(() => props.record.source === 'primary');

/** plan 审批：当前 worker 活动会话的 pending plan（无则 null）。T10 只读模式下恒 null（防串到选中 worker 的 plan）。 */
const planPending = computed<PendingPlanInfo | null>(() => {
  if (props.record.kind !== 'plan' || props.readonly) return null;
  const w = findWorker(store.selectedWorkerId);
  const localId = w?.activeLocalId ?? '';
  return (
    store.pending.plans.find(
      (p) => p.workerId === store.selectedWorkerId && (p.localId ?? '') === localId,
    ) ?? null
  );
});

const planState = computed(() => {
  const s = String(props.record.status || '').toLowerCase();
  if (s === 'approved' || s === 'rejected' || s === 'edited') return s;
  return planPending.value ? 'requested' : s || 'idle';
});

const planStateLabel = computed(
  () =>
    ({ approved: '已批准', rejected: '已拒绝', edited: '已修改', requested: '待审批' } as const)[
      planState.value as 'approved' | 'rejected' | 'edited' | 'requested'
    ] ?? '',
);

// ── plan 清单解析：双词汇表对齐——
//   ① ChatACP markdown 复选框：- [ ] / - [~] / - [x]（含 1. 有序变体）
//   ② COAX 原生 plan 状态：[plan]/[pending] → 待办、[in_progress]/[running] → 进行、
//      [completed]/[done] → 完成（服务端 HandlePlan 产出 `[status] content`）
// 三态 checkbox 清单 + done/total 计数徽章；无清单语法则回落 markdown。
interface PlanItem {
  text: string;
  state: 'todo' | 'doing' | 'done';
}

function planItemState(mark: string): 'todo' | 'doing' | 'done' {
  const m = mark.trim().toLowerCase();
  if (m === '~' || m === 'in_progress' || m === 'running' || m === 'in-progress') return 'doing';
  if (['x', '✓', '✔', 'completed', 'done'].includes(m)) return 'done';
  return 'todo';
}

const planItems = computed<PlanItem[] | null>(() => {
  if (props.record.kind !== 'plan') return null;
  const items: PlanItem[] = [];
  for (const raw of String(props.record.text || '').split('\n')) {
    const line = raw.trim();
    if (!line) continue;
    const m = line.match(/^(?:[-*+]|\d+[.)])?\s*\[([^\[\]]{1,12})\]\s*(.+)$/);
    if (m) {
      items.push({ text: m[2].trim(), state: planItemState(m[1]) });
    } else {
      items.push({ text: line, state: 'todo' });
    }
  }
  return items.length ? items : null;
});

const planCountLabel = computed(() => {
  const items = planItems.value;
  if (!items || !items.length) return '';
  const done = items.filter((i) => i.state === 'done').length;
  return `${done}/${items.length}`;
});

/** error 行重试：把上一条 user 消息回填 composer（不自动发送，同建议 chip）。 */
function onRetry(): void {
  const id = store.selectedWorkerId;
  if (!id || !props.retryText) return;
  prefillComposer(id, props.retryText);
}

async function planApprove(): Promise<void> {
  const p = planPending.value;
  if (!p) return;
  await respondPlan(p.requestId, 'approve');
}

async function planReject(): Promise<void> {
  const p = planPending.value;
  if (!p) return;
  await respondPlan(p.requestId, 'reject');
}

/** 反馈/编辑：标记 edited + 把意见作为下一条消息发给 agent 继续。 */
async function planSubmitFeedback(): Promise<void> {
  const p = planPending.value;
  const t = planText.value.trim();
  if (!p || !t) return;
  await respondPlan(p.requestId, 'edit', t);
  await sendText(t);
  planFeedback.value = false;
  planText.value = '';
  toast('意见已发送给 agent', 'ok');
}

/**
 * 工具详情段 v-html 内容：patch/diff 标签按行着色，其余一律 escapeHtml。
 * 必须恒返回转义后的内容（而非空串让模板回退到原文）——工具输出（网页抓取、
 * agent 回显）可能携带 `<img onerror>` 等，原样进 v-html 即存储型 XSS。
 */
function diffHtml(body: string, label: string): string {
  if (!body) return '';
  const lines = body.split('\n');
  if (/patch|diff/i.test(label)) {
    return lines
      .map((line) => {
        const esc = escapeHtml(line);
        if (line.startsWith('+')) return `<span class="dl-add">${esc}</span>`;
        if (line.startsWith('-')) return `<span class="dl-del">${esc}</span>`;
        if (line.startsWith('@@')) return `<span class="dl-hunk">${esc}</span>`;
        return esc;
      })
      .join('\n');
  }
  return lines.map(escapeHtml).join('\n');
}

/** is-diff 类判定（与修复前的 diffHtml 非空语义一致：diff 标签且有内容）。 */
function isDiffSection(sec: { body?: string; label?: string }): boolean {
  return /patch|diff/i.test(sec.label || '') && !!(sec.body || '');
}

function onOpenPath(): void {
  if (props.record.path) void openFile(props.record.path);
}

/** T6：消息级 copy（hover 显现；icon 即时切 ✓ 1.5s，安静无 toast）。 */
const copied = ref(false);
let copiedTimer: number | null = null;
async function copyMessage(): Promise<void> {
  try {
    await navigator.clipboard.writeText(props.record.text || '');
    copied.value = true;
    if (copiedTimer !== null) window.clearTimeout(copiedTimer);
    copiedTimer = window.setTimeout(() => (copied.value = false), 1500);
  } catch {
    /* clipboard 不可用时静默 */
  }
}
onBeforeUnmount(() => {
  if (copiedTimer !== null) window.clearTimeout(copiedTimer);
});

const moreOpen = ref(false);
function closeMore(): void {
  moreOpen.value = false;
}
function onMoreClick(): void {
  moreOpen.value = !moreOpen.value;
}
function closeMoreOutside(): void {
  if (moreOpen.value) moreOpen.value = false;
}
watch(moreOpen, (open) => {
  if (open) document.addEventListener('click', closeMoreOutside);
  else document.removeEventListener('click', closeMoreOutside);
});
onBeforeUnmount(() => document.removeEventListener('click', closeMoreOutside));

/** B1：Fork —— 分叉为新会话（复制到本消息为止的上下文）。 */
function onFork(): void {
  closeMore();
  const w = findWorker(store.selectedWorkerId);
  if (!w) return;
  void forkSession(w.workerId, w.activeLocalId, props.record.id);
}

/** B1：More → 删除（confirm 由 confirmModal 负责）。 */
function onDelete(): void {
  closeMore();
  const w = findWorker(store.selectedWorkerId);
  if (!w) return;
  confirmModal(
    '删除消息',
    '确定从对话中删除这条消息？此操作只影响面板 transcript，不修改 agent 侧历史。',
    () => void deleteMessage(w.workerId, w.activeLocalId, props.record.id),
    { danger: true, confirmText: '删除' },
  );
}

/** B2：编辑最后一条 user 消息 → 原地 textarea → rewind 重放。 */
const editing = ref(false);
const editText = ref('');
const editBusy = ref(false);

/** R4-P0-5：用户气泡图片缩略图 + lightbox。 */
const imgLightbox = ref<string | null>(null);
const recordImages = computed(() => {
  const imgs = props.record.images;
  if (!imgs?.length) return [] as { src: string }[];
  return imgs
    .map((im) => {
      const src = im.dataUrl || (im.data && im.mimeType ? `data:${im.mimeType};base64,${im.data}` : im.data) || '';
      return src ? { src } : null;
    })
    .filter((x): x is { src: string } => !!x);
});
function startEdit(): void {
  // 编辑重放预填：剥离 duty 注入头（服务端 send 会重新注入，否则二次拼接）。
  editText.value = dutyFold.value ? dutyFold.value.body : props.record.text || '';
  editing.value = true;
}
async function submitEdit(): Promise<void> {
  const w = findWorker(store.selectedWorkerId);
  const body = editText.value.trim();
  if (!w || !body || editBusy.value) return;
  editBusy.value = true;
  try {
    await rewindMessage(w.workerId, w.activeLocalId, props.record.id, body);
    editing.value = false;
  } catch {
    /* 失败已 toast，保留编辑态 */
  } finally {
    editBusy.value = false;
  }
}
function cancelEdit(): void {
  editing.value = false;
  editText.value = '';
}

/** B1 / R3-P0-1：回合末 status 行（时长 + 入/出 tok + tok/s + 缓存%）。 */
const turnUsageLine = computed<string | null>(() => {
  if (!props.isTurnEnd || props.streaming) return null;
  const w = findWorker(store.selectedWorkerId);
  const sess = activeSessionOf(w);
  const d = sess?.usageDisplay;
  const input = typeof d?.turnInputTokens === 'number' ? d.turnInputTokens : null;
  const output = typeof d?.turnOutputTokens === 'number' ? d.turnOutputTokens : null;
  if ((input == null || input <= 0) && (output == null || output <= 0)) return null;

  const key = w && sess ? `${w.workerId}:${sess.localId}` : '';
  let durationSec: number | null = null;
  const storedMs = key ? store.lastTurnElapsedMs[key] : undefined;
  if (typeof storedMs === 'number' && storedMs > 0) {
    durationSec = Math.max(1, Math.round(storedMs / 1000));
  } else if (props.record.at) {
    const msgs = w?.messages || [];
    const endIdx = msgs.findIndex((m) => m.id === props.record.id);
    let userAt: number | undefined;
    const from = endIdx >= 0 ? endIdx - 1 : msgs.length - 1;
    for (let i = from; i >= 0; i--) {
      const m = msgs[i];
      if (m.role === 'user') {
        if (m.at) userAt = m.at;
        break;
      }
    }
    if (userAt && props.record.at > userAt) {
      durationSec = Math.max(1, Math.round((props.record.at - userAt) / 1000));
    }
  }

  const parts: string[] = [];
  if (durationSec != null) parts.push(`运行 ${durationSec}s`);
  const inTok = input != null && input > 0 ? fmtTokens(input) : null;
  const outTok = output != null && output > 0 ? fmtTokens(output) : null;
  if (inTok && outTok) parts.push(`入 ${inTok} / 出 ${outTok} tok`);
  else if (outTok) parts.push(`出 ${outTok} tok`);
  else if (inTok) parts.push(`入 ${inTok} tok`);

  if (durationSec != null && output != null && output > 0) {
    const rate = Math.round(output / durationSec);
    if (rate > 0) parts.push(`${fmtTokens(rate)} tok/s`);
  }
  if (typeof d?.cacheReadRate === 'number' && d.cacheReadRate > 0) {
    parts.push(`缓存 ${Math.round(d.cacheReadRate * 100)}%`);
  }
  return parts.length ? parts.join(' · ') : null;
});

// ── R7：划词引用 → composer（prefill；无 annotation 系统） ─────────────
const quoteSel = ref<{ text: string; x: number; y: number } | null>(null);
function onMsgMouseUp(e: MouseEvent): void {
  const root = e.currentTarget as HTMLElement | null;
  if (!root) return;
  const sel = window.getSelection();
  const t = sel?.toString()?.trim() || '';
  if (!t || t.length < 2) {
    quoteSel.value = null;
    return;
  }
  // 选区须落在本消息内
  try {
    const anchor = sel?.anchorNode;
    if (anchor && !root.contains(anchor)) {
      quoteSel.value = null;
      return;
    }
  } catch {
    quoteSel.value = null;
    return;
  }
  quoteSel.value = {
    text: t,
    x: Math.min(e.clientX + 8, window.innerWidth - 80),
    y: Math.max(8, e.clientY - 36),
  };
}
function applyQuote(): void {
  const q = quoteSel.value?.text?.trim();
  quoteSel.value = null;
  const id = store.selectedWorkerId;
  if (!q || !id) return;
  const quoted = q.split('\n').map((l) => `> ${l}`).join('\n') + '\n\n';
  prefillComposer(id, quoted);
}
function clearQuoteSel(): void {
  quoteSel.value = null;
}
</script>

<template>
  <!-- tool 单行卡（ChatACP 卡片形态完整复刻：fg3.5% 卡体 + kind 图标 + label +
       chevron + 状态图标锚右；kind 2px 色缘；单动作行无 chevron、hover 下划线） -->
  <div
    v-if="isTool"
    class="tool-row wcs-kind"
    :class="[kindCls, { 'is-open': expanded, openable: toolExpandable, 'tool-row--action': toolActionable }]"
    :data-kind="record.toolKind || ''"
    :data-status="chatStatusAttr"
  >
    <button
      type="button"
      class="tool-summary tool-head"
      :title="toolActionable ? `在编辑器打开：${record.path}` : (record.path || undefined)"
      @click="toolExpandable ? (expanded = !expanded) : toolActionable ? onOpenPath() : undefined"
    >
      <span class="tool-icon"><ToolIcon :kind="record.toolKind" /></span>
      <span class="tool-label">{{ record.label || record.toolKind || 'tool' }}</span>
      <span v-if="toolExpandable" class="tool-chevron"><ChevronRight :size="11" :stroke-width="2.2" /></span>
      <span class="tool-status" :class="toolStatusCls" :title="record.status || undefined">
        <component :is="statusIconComp" v-if="statusIconComp" :size="13" :stroke-width="2.1" class="tool-status-spin" />
        <template v-else>{{ toolStatusText(record.status) }}</template>
      </span>
    </button>
    <div v-if="expanded && toolExpandable" class="tool-detail">
      <div v-if="record.detail && !(record.detailSections || []).length" class="tool-detail-line">{{ record.detail }}</div>
      <div v-for="(sec, i) in record.detailSections || []" :key="i" class="tool-sec" :data-kind="secKind(sec)">
        <div v-if="sec.label" class="tool-sec-label">{{ sec.label }}</div>
        <!-- ChatACP detail-field：结构化 key-value 行（Input 参数 / exitCode / path…） -->
        <div v-for="f in sec.fields || []" :key="f.key" class="detail-field">
          <span class="field-key">{{ f.key }}</span>
          <span class="field-val" :class="{ mono: f.mono }">{{ f.value }}</span>
        </div>
        <div v-if="sec.body" class="detail-body-wrap">
          <pre class="tool-sec-body wcs-mono" :class="{ 'is-diff': isDiffSection(sec) }" v-html="diffHtml(sec.body, sec.label || '')"></pre>
          <button
            type="button"
            class="detail-copy"
            :class="{ copied: copiedSec === i }"
            :title="copiedSec === i ? '已复制' : '复制输出'"
            aria-label="复制输出"
            @click="copyDetail(sec.body, i)"
          >
            <svg v-if="copiedSec === i" width="11" height="11" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M3.5 8.5l3 3 6-6.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>
            <svg v-else width="11" height="11" viewBox="0 0 16 16" fill="none" aria-hidden="true"><rect x="5.5" y="5.5" width="8" height="8" rx="1.5" stroke="currentColor" stroke-width="1.4"/><path d="M10.5 5.5v-2a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2" stroke="currentColor" stroke-width="1.4"/></svg>
          </button>
        </div>
      </div>
    </div>
  </div>

  <!-- thought 折叠行 -->
  <div v-else-if="record.kind === 'thought'" class="thought-row" :class="{ streaming }">
    <button type="button" class="thought-head" @click="expanded = !expanded">
      <Brain :size="12" :stroke-width="1.9" class="thought-brain" aria-hidden="true" />
      <span class="thought-tag" :class="{ live: streaming }">Think</span>
      <span v-if="!streaming" class="thought-dur">{{ frozenThinkDur }}</span>
      <span v-if="!expanded" class="thought-preview">{{ thoughtPreview }}</span>
      <span v-if="streaming && !expanded && thinkElapsed >= 3" class="think-timer">{{ thinkElapsed }}s</span>
      <span v-if="streaming && !expanded && thinkElapsed < 3" class="thought-ellipsis">…</span>
      <svg class="tool-chev" :class="{ up: expanded }" width="10" height="10" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M4 6l4 4 4-4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
      </svg>
    </button>
    <pre v-if="expanded" class="thought-body">{{ record.text }}</pre>
  </div>

  <!-- error 行：12px 容器 + 浅红底 + 重试（回填上一条 user 消息，不自动发送） -->
  <div v-else-if="record.kind === 'error'" class="error-row">
    <span class="error-tag">ERROR</span>
    <pre class="error-body">{{ record.text }}</pre>
    <button v-if="retryText && !readonly" type="button" class="error-retry" title="把上一条消息填回输入框（不自动发送）" @click="onRetry">
      重试
    </button>
  </div>

  <!-- plan 行：审批卡（requested → 批准/反馈/取消；approved/rejected/edited → 徽章） -->
  <div v-else-if="record.kind === 'plan'" class="plan-row" :class="`plan-${planState}`">
    <div class="plan-head">
      Plan
      <span v-if="planCountLabel" class="plan-count">{{ planCountLabel }}</span>
      <span v-if="planState !== 'idle'" class="plan-badge" :class="`plan-badge-${planState}`">
        {{ planStateLabel }}
      </span>
    </div>
    <ul v-if="planItems" class="plan-list">
      <li v-for="(item, i) in planItems" :key="i" class="plan-item" :class="`plan-${item.state}`" :data-state="item.state">
        <span class="plan-check" :class="`plan-check-${item.state}`" aria-hidden="true"></span>
        <span class="plan-text">{{ item.text }}</span>
      </li>
    </ul>
    <div v-else class="wcs-md plan-body" ref="mdRoot" v-html="renderMarkdown(record.text)"></div>
    <div v-if="planState === 'requested' && planPending" class="plan-actions">
      <button type="button" class="plan-btn primary" @click="planApprove">批准</button>
      <button type="button" class="plan-btn" @click="planFeedback = !planFeedback">
        {{ planFeedback ? '收起反馈' : '反馈 / 编辑' }}
      </button>
      <button type="button" class="plan-btn danger" @click="planReject">取消</button>
    </div>
    <div v-if="planFeedback" class="plan-feedback">
      <textarea
        v-model="planText"
        rows="3"
        placeholder="输入修改意见，发送给 agent 继续调整计划…"
        @keydown.enter.exact.prevent="planSubmitFeedback"
      ></textarea>
      <div class="plan-feedback-actions">
        <button type="button" class="plan-btn primary" :disabled="!planText.trim()" @click="planSubmitFeedback">
          发送意见
        </button>
        <button type="button" class="plan-btn" @click="planFeedback = false">收起</button>
      </div>
    </div>
  </div>

  <!-- message：user 右对齐 chip 气泡 / assistant 铺满无底 -->
  <div
    v-else
    class="msg"
    :class="[`role-${record.role || 'assistant'}`, `src-${record.source || 'panel'}`, { streaming }]"
    data-ds-part="message"
    @mouseup="onMsgMouseUp"
  >
    <!-- meta 行：角色标 / Primary 标签 + 操作条（时间/Copy/Edit/Fork/More，hover 显现；T10 只读隐藏） -->
    <div class="msg-meta" :class="{ right: isUser }">
      <span v-if="isUser && isPrimaryInject" class="msg-role inject">Primary</span>
      <span v-else-if="!isUser" class="msg-role">{{ sysLabel }}</span>
      <span v-if="isUser && record.at" class="msg-time" :title="fmtFull(record.at)">{{ fmtRelative(record.at) }}</span>
      <div v-if="!readonly" class="msg-actions" @click.stop>
        <span v-if="!isUser && record.at && !streaming" class="msg-time" :title="fmtFull(record.at)">{{ fmtRelative(record.at) }}</span>
        <button
          v-if="record.text"
          type="button"
          class="msg-act"
          :class="{ copied }"
          :title="copied ? '已复制' : '复制消息'"
          @click="copyMessage"
        >
          <svg v-if="copied" width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M3.5 8.5l3 3 6-6.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
          <svg v-else width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <rect x="5.5" y="5.5" width="8" height="8" rx="1.5" stroke="currentColor" stroke-width="1.4" />
            <path d="M10.5 5.5v-2a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2" stroke="currentColor" stroke-width="1.4" />
          </svg>
        </button>
        <button
          v-if="isUser && isLastUser && !streaming"
          type="button"
          class="msg-act"
          title="编辑并重放（回退后续内容）"
          @click="startEdit"
        >
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M11.3 2.7a1.4 1.4 0 0 1 2 2l-7.2 7.2-2.8.6.6-2.8 7.4-7z" stroke="currentColor" stroke-width="1.4" stroke-linejoin="round" />
          </svg>
        </button>
        <button
          v-if="!isUser"
          type="button"
          class="msg-act"
          title="分叉为新会话（复制到此消息的上下文）"
          @click="onFork"
        >
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M4 3v10M4 5.5h4a2 2 0 0 1 2 2V13" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </button>
        <span class="msg-more">
          <button type="button" class="msg-act" title="更多操作" @click="onMoreClick">
            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <circle cx="8" cy="3.5" r="1.1" fill="currentColor" />
              <circle cx="8" cy="8" r="1.1" fill="currentColor" />
              <circle cx="8" cy="12.5" r="1.1" fill="currentColor" />
            </svg>
          </button>
          <div v-if="moreOpen" class="msg-more-menu">
            <button type="button" class="msg-more-item danger" @click="onDelete">删除</button>
          </div>
        </span>
      </div>
      <!-- T10：只读模式无操作条，assistant 时间单独显示 -->
      <span
        v-else-if="!isUser && record.at && !streaming"
        class="msg-time"
        :title="fmtFull(record.at)"
      >{{ fmtRelative(record.at) }}</span>
    </div>
    <div v-if="isUser" class="msg-bubble">
      <template v-if="editing">
        <textarea
          v-model="editText"
          class="msg-edit"
          rows="4"
          placeholder="编辑消息…"
          @keydown.enter.exact.prevent="submitEdit"
          @keydown.esc="cancelEdit"
        ></textarea>
        <div class="msg-edit-hint">将回退此消息之后的内容，并以编辑文本重放</div>
        <div class="msg-edit-actions">
          <button type="button" class="msg-edit-btn primary" :disabled="editBusy || !editText.trim()" @click="submitEdit">
            {{ editBusy ? '重放中…' : '重放' }}
          </button>
          <button type="button" class="msg-edit-btn" @click="cancelEdit">取消</button>
        </div>
      </template>
      <template v-else>
        <div v-if="recordImages.length" class="msg-img-strip">
          <img
            v-for="(im, i) in recordImages"
            :key="i"
            :src="im.src"
            class="msg-img-thumb"
            alt="附件"
            @click="imgLightbox = im.src"
          />
        </div>
        <details v-if="dutyFold" class="duty-details">
          <summary>职责注入 prompt（已发给 agent）</summary>
          <pre>{{ dutyFold.head }}</pre>
        </details>
        <div v-if="mdHtml" ref="mdRoot" class="wcs-md" v-html="mdHtml"></div>
        <pre v-else-if="record.text" class="msg-plain">{{ dutyFold ? dutyFold.body : record.text }}</pre>
      </template>
    </div>
    <div v-else class="msg-body">
      <div v-if="mdHtml" ref="mdRoot" class="wcs-md" v-html="mdHtml"></div>
      <pre v-else class="msg-plain">{{ record.text }}</pre>
    </div>
    <div v-if="turnUsageLine" class="msg-turn-usage">{{ turnUsageLine }}</div>

    <button
      v-if="quoteSel"
      type="button"
      class="msg-quote-btn"
      :style="{ left: quoteSel.x + 'px', top: quoteSel.y + 'px' }"
      @mousedown.prevent
      @click="applyQuote"
    >引用</button>
    <Teleport to="body">
      <div v-if="imgLightbox" class="msg-lightbox" @click.self="imgLightbox = null">
        <img :src="imgLightbox" alt="图片预览" />
      </div>
    </Teleport>
  </div>
</template>

<style scoped>
.msg-quote-btn {
  position: fixed;
  z-index: 80;
  height: 28px;
  padding: 0 10px;
  border-radius: var(--wcs-specific-radius-btn);
  border: 1px solid var(--wcs-alias-line-strong);
  background: var(--wcs-specific-popover-bg);
  color: var(--wcs-alias-fg);
  font-size: var(--wcs-text-12);
  box-shadow: var(--wcs-alias-shadow-menu);
  cursor: pointer;
}
.msg-quote-btn:hover {
  background: var(--wcs-specific-row-hover);
}
</style>
