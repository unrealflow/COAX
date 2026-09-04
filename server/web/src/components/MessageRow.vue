<script setup lang="ts">
import './MessageRow.styles.css';
import { computed, onBeforeUnmount, nextTick, onMounted, ref, watch } from 'vue';
import type { PendingPlanInfo, WorkerMessageRecord } from '../api/types';
import { fmtFull, fmtRelative, fmtTokens, pathBasename, roleLabel, statusBadgeClass, toolKindClass, toolStatusText } from '../util/format';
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
  /** T10：只读模式（subagent spectator 观察）——隐藏操作条与 plan 审批，防作用于错误目标。 */
  readonly?: boolean;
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

const mdHtml = computed(() => {
  if (props.record.kind === 'tool' || props.record.kind === 'error') return '';
  if (props.record.kind === 'thought') return '';
  return renderMarkdown(mdText.value);
});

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
/** T2：单动作行——无展开内容但有 path（read/list 点击开文件；write/edit 亦可打开定位）。 */
const toolActionable = computed(() => isTool.value && !toolExpandable.value && !!props.record.path);
const toolStatusCls = computed(() => statusBadgeClass(props.record.status));
/** T1：toolKind 语义色（色缘 + 徽章前景）。 */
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
  <!-- tool 单行卡（12px 容器档；T1 左缘 kind 色缘；T2 无详情且有 path = 单动作行点击打开） -->
  <div
    v-if="isTool"
    class="tool-row wcs-kind"
    :class="[kindCls, { expanded, openable: toolExpandable, actionable: toolActionable }]"
    :data-state="toolState"
  >
    <button
      type="button"
      class="tool-head tool-kind-line"
      :title="toolActionable ? `在编辑器打开：${record.path}` : undefined"
      @click="toolExpandable ? (expanded = !expanded) : toolActionable ? onOpenPath() : undefined"
    >
      <span class="tool-slot">
        <span v-if="toolState === 'running'" class="tool-sweep"><span class="tool-sweep-bar"></span></span>
        <span v-else class="tool-dot" :class="toolState"></span>
      </span>
      <span v-if="record.toolKind" class="wcs-badge tool-kind-badge">{{ record.toolKind }}</span>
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
        <div v-if="mdHtml" ref="mdRoot" class="wcs-md" v-html="mdHtml"></div>
        <pre v-else-if="record.text" class="msg-plain">{{ record.text }}</pre>
      </template>
    </div>
    <div v-else class="msg-body">
      <div v-if="mdHtml" ref="mdRoot" class="wcs-md" v-html="mdHtml"></div>
      <pre v-else class="msg-plain">{{ record.text }}</pre>
    </div>
    <div v-if="turnUsageLine" class="msg-turn-usage">{{ turnUsageLine }}</div>
    <Teleport to="body">
      <div v-if="imgLightbox" class="msg-lightbox" @click.self="imgLightbox = null">
        <img :src="imgLightbox" alt="图片预览" />
      </div>
    </Teleport>
  </div>
</template>
