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

<template>
  <!-- tool 单行卡（12px 容器档） -->
  <div v-if="isTool" class="tool-row" :class="{ expanded, openable: toolExpandable }" :data-state="toolState">
    <button type="button" class="tool-head" @click="toolExpandable && (expanded = !expanded)">
      <span class="tool-slot">
        <span v-if="toolState === 'running'" class="tool-sweep"><span class="tool-sweep-bar"></span></span>
        <span v-else class="tool-dot" :class="toolState"></span>
      </span>
      <span v-if="record.toolKind" class="wcs-badge">{{ record.toolKind }}</span>
      <span class="tool-label">{{ record.label || record.toolKind || 'tool' }}</span>
      <span
        v-if="record.path"
        class="tool-path wcs-mono"
        title="在编辑器打开（点击）"
        @click.stop="onOpenPath"
      >{{ pathBasename(record.path) }}</span>
      <span v-if="toolStatusText(record.status)" class="tool-status" :class="toolStatusCls">{{ toolStatusText(record.status) }}</span>
      <svg v-if="toolExpandable" class="tool-chev" :class="{ up: expanded }" width="10" height="10" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M4 6l4 4 4-4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
      </svg>
    </button>
    <div v-if="expanded && toolExpandable" class="tool-detail">
      <div v-if="record.detail" class="tool-detail-line">{{ record.detail }}</div>
      <div v-for="(sec, i) in record.detailSections || []" :key="i" class="tool-section">
        <div v-if="sec.label" class="tool-section-label">{{ sec.label }}</div>
        <pre
          class="tool-section-body wcs-mono"
          :class="{ 'is-diff': !!diffHtml(sec.body || '', sec.label || '') }"
          v-html="diffHtml(sec.body || '', sec.label || '') || (sec.body || '')"
        ></pre>
      </div>
    </div>
  </div>

  <!-- thought 折叠行 -->
  <div v-else-if="record.kind === 'thought'" class="thought-row" :class="{ streaming }">
    <button type="button" class="thought-head" @click="expanded = !expanded">
      <span class="thought-tag" :class="{ live: streaming }">Think</span>
      <span v-if="!expanded" class="thought-preview">{{ thoughtPreview }}</span>
      <span v-if="streaming && !expanded && thinkElapsed >= 3" class="think-timer">{{ thinkElapsed }}s</span>
      <span v-if="streaming && !expanded && thinkElapsed < 3" class="thought-ellipsis">…</span>
      <svg class="tool-chev" :class="{ up: expanded }" width="10" height="10" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M4 6l4 4 4-4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
      </svg>
    </button>
    <pre v-if="expanded" class="thought-body">{{ record.text }}</pre>
  </div>

  <!-- error 行：12px 容器 + 浅红底 -->
  <div v-else-if="record.kind === 'error'" class="error-row">
    <span class="error-tag">ERROR</span>
    <pre class="error-body">{{ record.text }}</pre>
  </div>

  <!-- plan 行：审批卡（requested → 批准/反馈/取消；approved/rejected/edited → 徽章） -->
  <div v-else-if="record.kind === 'plan'" class="plan-row" :class="`plan-${planState}`">
    <div class="plan-head">
      Plan
      <span v-if="planState !== 'idle'" class="plan-badge" :class="`plan-badge-${planState}`">
        {{ planStateLabel }}
      </span>
    </div>
    <div class="wcs-md plan-body" ref="mdRoot" v-html="renderMarkdown(record.text)"></div>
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
  >
    <!-- meta 行：角色标 / Primary 标签 + 操作条（时间/Copy/Edit/Fork/More，hover 显现） -->
    <div class="msg-meta" :class="{ right: isUser }">
      <span v-if="isUser && isPrimaryInject" class="msg-role inject">Primary</span>
      <span v-else-if="!isUser" class="msg-role">{{ sysLabel }}</span>
      <span v-if="isUser && record.at" class="msg-time">{{ fmtTime(record.at) }}</span>
      <div class="msg-actions" @click.stop>
        <span v-if="!isUser && record.at && !streaming" class="msg-time">{{ fmtTime(record.at) }}</span>
        <button
          v-if="record.text"
          type="button"
          class="msg-act"
          title="复制消息"
          @click="copyMessage"
        >
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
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
        <div v-if="mdHtml" ref="mdRoot" class="wcs-md" v-html="mdHtml"></div>
        <pre v-else class="msg-plain">{{ record.text }}</pre>
        <span v-if="streaming" class="stream-caret" aria-hidden="true"></span>
      </template>
    </div>
    <div v-else class="msg-body">
      <div v-if="mdHtml" ref="mdRoot" class="wcs-md" v-html="mdHtml"></div>
      <pre v-else class="msg-plain">{{ record.text }}</pre>
      <span v-if="streaming" class="stream-caret" aria-hidden="true"></span>
    </div>
    <div v-if="turnUsageLine" class="msg-turn-usage">{{ turnUsageLine }}</div>
  </div>
</template>

<style scoped>
/* ── tool 行：12px 容器卡 ── */
.tool-row {
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-card);
  background: var(--wcs-specific-tool-bg);
  overflow: hidden;
}
.tool-row.openable {
  cursor: pointer;
}
.tool-head {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 6px 10px;
  text-align: left;
  min-width: 0;
}
.tool-slot {
  width: 24px;
  flex: none;
  display: flex;
  align-items: center;
}
.tool-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--wcs-alias-fg-faint);
}
.tool-dot.done {
  background: var(--wcs-alias-ok);
}
.tool-dot.failed {
  background: var(--wcs-alias-err);
  box-shadow: 0 0 0 2px color-mix(in srgb, var(--wcs-alias-err) 25%, transparent);
}
.tool-sweep {
  width: 22px;
  height: 4px;
  border-radius: var(--wcs-specific-radius-btn);
  background: var(--wcs-alias-hover);
  overflow: hidden;
  position: relative;
}
.tool-sweep-bar {
  position: absolute;
  inset: 0;
  background: var(--wcs-specific-sweep);
  animation: tool-sweep 1.1s linear infinite;
}
@keyframes tool-sweep {
  0% {
    transform: translateX(-100%);
  }
  100% {
    transform: translateX(100%);
  }
}
.tool-label {
  font-size: var(--wcs-text-13);
  color: var(--wcs-alias-fg);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  flex: 1;
  min-width: 0;
}
.tool-path {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-accent);
  background: color-mix(in srgb, var(--wcs-alias-accent) 10%, transparent);
  /* pill 档：文件路径 chip */
  border-radius: var(--wcs-specific-radius-btn);
  padding: 0 8px;
  line-height: 18px;
  cursor: pointer;
  flex: none;
  max-width: 40%;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.tool-status {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  flex: none;
}
.tool-status.done {
  color: var(--wcs-alias-ok);
}
.tool-status.failed {
  color: var(--wcs-alias-err);
}
.tool-chev {
  flex: none;
  color: var(--wcs-alias-fg-faint);
  transition: transform var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.tool-chev.up {
  transform: rotate(180deg);
}
.tool-detail {
  border-top: 1px solid var(--wcs-alias-line);
  padding: 8px 12px;
  max-height: 240px;
  overflow: auto;
}
.tool-detail-line {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  margin-bottom: 6px;
  white-space: pre-wrap;
  word-break: break-all;
}
.tool-section {
  margin-bottom: 8px;
}
.tool-section:last-child {
  margin-bottom: 0;
}
.tool-section-label {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  margin-bottom: 3px;
}
/* 展开区代码：12px 容器、单层 8px（不再 8 套 8） */
.tool-section-body {
  margin: 0;
  padding: 8px 10px;
  background: var(--wcs-alias-code-bg);
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  font-size: var(--wcs-text-12);
  line-height: 1.55;
  max-height: 180px;
  overflow: auto;
  white-space: pre-wrap;
  word-break: break-all;
}
/* diff 行底（GitHub 红绿） */
.tool-section-body.is-diff {
  white-space: pre;
}
.tool-section-body.is-diff :deep(.dl-add) {
  display: block;
  background: var(--wcs-alias-diff-add);
}
.tool-section-body.is-diff :deep(.dl-del) {
  display: block;
  background: var(--wcs-alias-diff-del);
}
.tool-section-body.is-diff :deep(.dl-hunk) {
  display: block;
  color: var(--wcs-alias-accent);
}

/* ── thought 行：streaming 仅字色（think 橙），无整行橙边 ── */
.thought-row {
  margin: 0;
}
.thought-head {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 2px 4px;
  text-align: left;
  min-width: 0;
}
.thought-tag {
  font-size: var(--wcs-text-11);
  font-weight: 500;
  color: var(--wcs-alias-fg-dim);
  background: var(--wcs-alias-chip);
  /* pill 档：标签胶囊 */
  border-radius: var(--wcs-specific-radius-btn);
  padding: 0 8px;
  line-height: 18px;
  flex: none;
}
.thought-row.streaming .thought-tag {
  color: var(--wcs-alias-think);
}
/* D5：流式 think 计时（tabular-nums，think 色） */
.think-timer {
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-think);
  font-variant-numeric: tabular-nums;
}
.thought-preview {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  flex: 1;
  min-width: 0;
}
.thought-ellipsis {
  color: var(--wcs-alias-fg-faint);
  flex: none;
}
/* 展开后 1px Board 左线 */
.thought-body {
  margin: 4px 0 4px 6px;
  padding: 4px 0 4px 12px;
  border-left: 1px solid var(--wcs-alias-line-strong);
  font-size: var(--wcs-text-12);
  line-height: 1.6;
  color: var(--wcs-alias-fg-muted);
  white-space: pre-wrap;
  word-break: break-word;
  max-height: 280px;
  overflow: auto;
}

/* ── error 行：12px 容器 + 浅红底，标签 11/500 ── */
.error-row {
  display: flex;
  gap: 8px;
  align-items: flex-start;
  padding: 8px 12px;
  border-radius: var(--wcs-specific-radius-card);
  background: color-mix(in srgb, var(--wcs-alias-err) 10%, transparent);
  border: 1px solid color-mix(in srgb, var(--wcs-alias-err) 38%, transparent);
}
.error-tag {
  color: var(--wcs-alias-err);
  font-size: var(--wcs-text-11);
  font-weight: 500;
  letter-spacing: 0.5px;
  flex: none;
  padding-top: 2px;
}
.error-body {
  margin: 0;
  font-size: var(--wcs-text-12);
  line-height: 1.55;
  color: var(--wcs-alias-err);
  white-space: pre-wrap;
  word-break: break-all;
  font-family: inherit;
}

/* ── plan 审批卡 ── */
.plan-row {
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  padding: 8px 12px;
}
.plan-row.plan-requested {
  border-color: var(--wcs-alias-accent);
  box-shadow: 0 0 0 1px color-mix(in srgb, var(--wcs-alias-accent) 35%, transparent);
}
.plan-row.plan-approved {
  border-color: var(--wcs-alias-ok);
}
.plan-row.plan-rejected {
  border-color: var(--wcs-alias-err);
  opacity: 0.82;
}
.plan-head {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: var(--wcs-text-11);
  font-weight: 500;
  color: var(--wcs-alias-accent);
  margin-bottom: 4px;
}
.plan-badge {
  font-size: var(--wcs-text-10);
  font-weight: 600;
  padding: 0 6px;
  line-height: 16px;
  border-radius: var(--wcs-specific-radius-btn);
  background: color-mix(in srgb, var(--wcs-alias-accent) 14%, transparent);
  color: var(--wcs-alias-accent);
}
.plan-badge-approved {
  background: color-mix(in srgb, var(--wcs-alias-ok) 14%, transparent);
  color: var(--wcs-alias-ok);
}
.plan-badge-rejected {
  background: color-mix(in srgb, var(--wcs-alias-err) 14%, transparent);
  color: var(--wcs-alias-err);
}
.plan-badge-edited {
  background: color-mix(in srgb, var(--wcs-alias-warn) 14%, transparent);
  color: var(--wcs-alias-warn);
}
.plan-actions {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 8px;
}
.plan-btn {
  font-size: var(--wcs-text-12);
  line-height: 24px;
  padding: 0 12px;
  border-radius: var(--wcs-specific-radius-btn);
  border: 1px solid var(--wcs-alias-line-strong);
  background: var(--wcs-specific-tool-bg);
  color: var(--wcs-alias-fg);
  cursor: pointer;
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.plan-btn:hover:not(:disabled) {
  background: var(--wcs-alias-hover);
  border-color: var(--wcs-alias-line-strong);
}
.plan-btn.primary {
  background: color-mix(in srgb, var(--wcs-alias-accent) 14%, transparent);
  border-color: color-mix(in srgb, var(--wcs-alias-accent) 45%, transparent);
  color: var(--wcs-alias-accent);
  font-weight: 600;
}
.plan-btn.primary:hover:not(:disabled) {
  background: color-mix(in srgb, var(--wcs-alias-accent) 22%, transparent);
}
.plan-btn.danger {
  color: var(--wcs-alias-err);
  border-color: color-mix(in srgb, var(--wcs-alias-err) 40%, transparent);
}
.plan-btn:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}
.plan-feedback {
  margin-top: 8px;
  border-top: 1px dashed var(--wcs-alias-line);
  padding-top: 8px;
}
.plan-feedback textarea {
  width: 100%;
  box-sizing: border-box;
  resize: vertical;
  font-family: inherit;
  font-size: var(--wcs-text-13);
  line-height: 1.5;
  padding: 6px 8px;
  border-radius: var(--wcs-specific-radius-btn);
  border: 1px solid var(--wcs-alias-line-strong);
  background: var(--wcs-specific-tool-bg);
  color: var(--wcs-alias-fg);
}
.plan-feedback textarea:focus {
  outline: none;
  border-color: var(--wcs-alias-accent);
}
.plan-feedback-actions {
  display: flex;
  gap: 8px;
  margin-top: 6px;
}

/* ── message 气泡 ── */
.msg {
  min-width: 0;
}
/* D7：长列表渲染优化（屏外行跳过布局绘制；流式中的行除外，防高度变化跳动） */
.msg:not(.streaming),
.tool-row,
.thought-row,
.plan-row,
.error-row {
  content-visibility: auto;
  contain-intrinsic-size: auto 96px;
}
.tool-row,
.thought-row,
.error-row {
  contain-intrinsic-size: auto 40px;
}
/* B1 操作条：hover 显现（meta 行内，无溢出） */
.msg-actions {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  opacity: 0;
  transition: opacity var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.msg:hover .msg-actions,
.msg:focus-within .msg-actions,
.msg-actions:focus-within {
  opacity: 1;
}
.msg-act {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 20px;
  height: 18px;
  border-radius: var(--wcs-specific-radius-btn);
  color: var(--wcs-alias-fg-dim);
  background: transparent;
  border: none;
  cursor: pointer;
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.msg-act:hover {
  background: var(--wcs-alias-hover);
  color: var(--wcs-alias-fg);
}
.msg-more {
  position: relative;
  display: inline-flex;
}
.msg-more-menu {
  position: absolute;
  top: calc(100% + 4px);
  right: 0;
  z-index: 30;
  min-width: 96px;
  padding: 4px;
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-panel);
  border: 1px solid var(--wcs-alias-line-strong);
  box-shadow: var(--wcs-alias-shadow-menu);
}
.msg-more-item {
  display: block;
  width: 100%;
  text-align: left;
  font-size: var(--wcs-text-12);
  line-height: 28px;
  padding: 0 10px;
  border: none;
  border-radius: var(--wcs-specific-radius-control);
  background: transparent;
  color: var(--wcs-alias-fg);
  cursor: pointer;
}
.msg-more-item:hover {
  background: var(--wcs-alias-hover);
}
.msg-more-item.danger {
  color: var(--wcs-alias-err);
}
.msg-more-item.danger:hover {
  background: color-mix(in srgb, var(--wcs-alias-err) 12%, transparent);
}
.msg-time {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
  margin-right: 2px;
}
.msg-meta {
  display: flex;
  align-items: center;
  gap: 6px;
  margin-bottom: 3px;
  min-height: 18px;
}
.msg-meta.right {
  justify-content: flex-end;
}
.msg-role {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.msg-role.inject {
  color: var(--wcs-alias-primary-inject);
}
/* user：右对齐、max 640、chip 底、12px 圆角、无色条 */
.msg.role-user {
  display: flex;
  flex-direction: column;
  align-items: flex-end;
}
.msg-bubble {
  max-width: 640px;
  background: var(--wcs-specific-bubble-user-bg);
  border-radius: var(--wcs-specific-radius-card);
  /* D1：右下 4px 收角（对话感，ChatACP user 气泡同源） */
  border-bottom-right-radius: 4px;
  padding: 9px 14px;
  min-width: 0;
}
/* assistant / system：铺满阅读列、无底 */
.msg.role-system {
  opacity: 0.85;
}
.msg.role-system .msg-body {
  font-size: var(--wcs-text-13);
  color: var(--wcs-alias-fg-muted);
}
.msg-body {
  min-width: 0;
}
.msg-plain {
  margin: 2px 0;
  font-family: inherit;
  white-space: pre-wrap;
  word-break: break-word;
}
/* 流式 caret：2px 竖线 */
.stream-caret {
  display: inline-block;
  width: 2px;
  height: 14px;
  vertical-align: text-bottom;
  background: var(--wcs-alias-fg-muted);
  animation: caret-blink 1s steps(1) infinite;
  margin-left: 2px;
}
@keyframes caret-blink {
  50% {
    opacity: 0;
  }
}

/* B2 编辑态：textarea + 回退提示 + 动作 */
.msg-edit {
  width: 100%;
  box-sizing: border-box;
  resize: vertical;
  font-family: inherit;
  font-size: var(--wcs-text-13);
  line-height: 1.5;
  padding: 6px 8px;
  border-radius: var(--wcs-specific-radius-btn);
  border: 1px solid var(--wcs-alias-line-strong);
  background: var(--wcs-specific-tool-bg);
  color: var(--wcs-alias-fg);
}
.msg-edit:focus {
  outline: none;
  border-color: var(--wcs-alias-accent);
}
.msg-edit-hint {
  margin-top: 6px;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.msg-edit-actions {
  display: flex;
  gap: 8px;
  margin-top: 6px;
}
.msg-edit-btn {
  font-size: var(--wcs-text-12);
  line-height: 24px;
  padding: 0 12px;
  border-radius: var(--wcs-specific-radius-btn);
  border: 1px solid var(--wcs-alias-line-strong);
  background: var(--wcs-specific-tool-bg);
  color: var(--wcs-alias-fg);
  cursor: pointer;
}
.msg-edit-btn:hover:not(:disabled) {
  background: var(--wcs-alias-hover);
}
.msg-edit-btn.primary {
  background: color-mix(in srgb, var(--wcs-alias-accent) 14%, transparent);
  border-color: color-mix(in srgb, var(--wcs-alias-accent) 45%, transparent);
  color: var(--wcs-alias-accent);
  font-weight: 600;
}
.msg-edit-btn.primary:hover:not(:disabled) {
  background: color-mix(in srgb, var(--wcs-alias-accent) 22%, transparent);
}
.msg-edit-btn:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}

/* B1 回合末 usage：消息下方 11px 摘要 */
.msg-turn-usage {
  margin-top: 4px;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
}
.msg.role-user .msg-turn-usage {
  text-align: right;
}
</style>
