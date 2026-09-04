<script setup lang="ts">
// 消息行（kind 分支渲染）：
//  - message：user = 右对齐 chip 气泡（12px 圆角，无色条）；assistant = 左对齐
//    铺满阅读列无底 + 11px 角色标；Primary 注入 = 11px「Primary」标签
//  - thought「Think」折叠行（streaming 用 --wcs-alias-think 字色，无橙边框）
//  - tool 单行卡（12px 容器 / running sweep / patch 详情按 diff 红绿着色）
//  - plan 实线卡 / error 浅红容器
import { computed, onBeforeUnmount, nextTick, onMounted, ref, watch } from 'vue';
import type { PendingPlanInfo, WorkerMessageRecord } from '../api/types';
import { fmtTime, fmtTokens, pathBasename, roleLabel, statusBadgeClass, toolStatusText } from '../util/format';
import { enhanceMarkdown, escapeHtml, renderMarkdown } from '../util/markdown';
import {
  activeSessionOf,
  confirmModal,
  deleteMessage,
  findWorker,
  forkSession,
  openFile,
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
}>();

const expanded = ref(false);
const mdRoot = ref<HTMLElement | null>(null);
const planFeedback = ref(false);
const planText = ref('');

const mdHtml = computed(() => {
  if (props.record.kind === 'tool' || props.record.kind === 'error') return '';
  if (props.record.kind === 'thought') return '';
  return renderMarkdown(props.record.text);
});

// markdown 渲染后增强：copy 按钮 + mermaid/mathjax 懒加载（幂等，流式重渲染安全）。
// 依赖 [mdHtml, streaming]：streaming 结束才跑 mermaid/mathjax，避免流式中途跑。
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
  return props.streaming ? lines[lines.length - 1] : lines[0];
});

// ── D5：think 流式计时（「思考中 · Xs」，≥3s 才显示） ──────────────────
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
const toolState = computed(() => {
  const s = String(props.record.status || '').toLowerCase();
  if (s === 'running' || s === 'in_progress' || s === 'pending') return 'running';
  if (s === 'failed' || s === 'error' || s === 'cancelled') return 'failed';
  if (s === 'completed' || s === 'success' || s === 'done') return 'done';
  return s || 'idle';
});
const toolExpandable = computed(
  () => isTool.value && (!!props.record.detailSections?.length || !!props.record.detail),
);
const toolStatusCls = computed(() => statusBadgeClass(props.record.status));

const sysLabel = computed(() => roleLabel(props.record));
const isUser = computed(() => (props.record.role || 'assistant') === 'user');
const isPrimaryInject = computed(() => props.record.source === 'primary');

/** plan 审批：当前 worker 活动会话的 pending plan（无则 null）。 */
const planPending = computed<PendingPlanInfo | null>(() => {
  if (props.record.kind !== 'plan') return null;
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

/** patch 类详情按 diff 行着色（+ 绿 / - 红 / @@ 青），其余纯文本转义。 */
function diffHtml(body: string, label: string): string {
  if (!/patch|diff/i.test(label)) return '';
  return body
    .split('\n')
    .map((line) => {
      const esc = escapeHtml(line);
      if (line.startsWith('+')) return `<span class="dl-add">${esc}</span>`;
      if (line.startsWith('-')) return `<span class="dl-del">${esc}</span>`;
      if (line.startsWith('@@')) return `<span class="dl-hunk">${esc}</span>`;
      return esc;
    })
    .join('\n');
}

function onOpenPath(): void {
  if (props.record.path) void openFile(props.record.path);
}

/** 消息级 copy（hover 显现，复制原始文本）。 */
async function copyMessage(): Promise<void> {
  try {
    await navigator.clipboard.writeText(props.record.text || '');
    toast('已复制', 'ok');
  } catch {
    /* clipboard 不可用时静默 */
  }
}

// ── B1/B2：操作条（Copy / Fork / Edit-rewind / More-删除） ──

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
  editText.value = props.record.text || '';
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
    // fallback：本回合最后一条 user 的 at → 本条 at（客户端接收时间）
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
</script>
