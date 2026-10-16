<script setup lang="ts">
// 消息流：合并 messages 整表 + chunk tail（按 id upsert）+ earlier（B8 向前翻页）。
// 阅读列 min(100% - 48, 800) 居中；回合节奏（D1：user 回合首大间距、回合内紧凑）；
// 滚动契约：底部 24px 内吸底跟随、用户上滚解除、新 user 消息强制吸底；
// B7：上滚期间到达的新消息计数 pill；B8：messagesTruncated → 加载更早；
// D2：连续同 kind 工具行批组；D4：busy 运行指示行（shimmer + ≥5s 计时）；
// D14：空态建议提示词（点击预填充 composer）。
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import MessageRow from './MessageRow.vue';
import ToolGroupRow from './ToolGroupRow.vue';
import CoaxMark from './CoaxMark.vue';
import { findWorker, loadEarlier, prefillComposer, store, type StreamTail } from '../stores/store';
import { fmtDuration } from '../util/format';
import type { WorkerMessageRecord } from '../api/types';

const scroller = ref<HTMLElement | null>(null);
const stick = ref(true);
const fabVisible = ref(false);
/** B7：上滚期间到达的新消息数（吸底自动清零）。 */
const newCount = ref(0);
/** B8：已向前加载的更早消息（本地缓冲，按 id 去重）。 */
const earlier = ref<WorkerMessageRecord[]>([]);
const earlierMore = ref(false);
const earlierLoading = ref(false);

const worker = computed(() => findWorker(store.selectedWorkerId));

/** C1：空态文案按 role 区分（hub = 编排主控；worker = 单点执行）。 */
const isHub = computed(() => worker.value?.role === 'hub');
const emptyTitle = computed(() => (isHub.value ? '开始与 Hub 对话' : '开始对话'));
const emptySub = computed(() =>
  isHub.value
    ? '发送第一条指令，Hub 会自主完成派活与编排'
    : `与「${worker.value?.label || worker.value?.agentName || 'Worker'}」直接对话，由它执行并汇报`,
);

/** D14：空态建议提示词（hub / worker 各 3 条，点击填入 composer）。 */
const SUGGESTIONS_HUB = [
  '探索这个工作区，梳理核心模块与入口',
  '为当前工作区制定一份开发计划',
  '审查最近的改动并给出风险报告',
] as const;
const SUGGESTIONS_WORKER = [
  '总结当前会话的进度',
  '继续完成上次的任务',
  '列出你遇到的问题与需要的输入',
] as const;
const suggestions = computed(() => (isHub.value ? SUGGESTIONS_HUB : SUGGESTIONS_WORKER));

function onSuggestion(text: string): void {
  const id = store.selectedWorkerId;
  if (id) prefillComposer(id, text);
}

const transcript = computed<WorkerMessageRecord[]>(() => {
  const w = worker.value;
  if (!w || w.messagesOmitted) return [];
  const list = (w.messages ?? []).slice();
  const tail: StreamTail = store.tail;
  if (tail.workerId === w.workerId) {
    for (const id of tail.order) {
      const rec = tail.records[id];
      if (!rec) continue;
      const idx = list.findIndex((m) => m.id === id);
      if (idx >= 0) list[idx] = rec;
      else list.push(rec);
    }
  }
  // earlier 与整表窗口可能重叠（id 去重，earlier 优先）。
  const earlierIds = new Set(earlier.value.map((m) => m.id));
  return [...earlier.value, ...list.filter((m) => !earlierIds.has(m.id))];
});

/** R3：本地日标签（今天 / 昨天 / YYYY-MM-DD）。 */
function dayKey(at?: number): string | null {
  if (!at) return null;
  const d = new Date(at < 1e12 ? at * 1000 : at);
  if (Number.isNaN(d.getTime())) return null;
  const p = (v: number) => String(v).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}`;
}
function dayLabel(key: string): string {
  const now = new Date();
  const p = (v: number) => String(v).padStart(2, '0');
  const today = `${now.getFullYear()}-${p(now.getMonth() + 1)}-${p(now.getDate())}`;
  const y = new Date(now);
  y.setDate(y.getDate() - 1);
  const yesterday = `${y.getFullYear()}-${p(y.getMonth() + 1)}-${p(y.getDate())}`;
  if (key === today) return '今天';
  if (key === yesterday) return '昨天';
  return key;
}

/** ChatACP 混合批组：查看族 read/list/search/fetch 可连续混组；execute 仅与自身连续。 */
function isViewFamily(kind: string): boolean {
  return /^(read|list|ls|glob|stat|search|grep|query|fetch|web|webfetch|websearch)$/i.test(kind);
}
function isExecuteFamily(kind: string): boolean {
  return /^(exec|execute|bash|sh|shell|terminal|run|command|build|test)$/i.test(kind);
}
function sameBatchFamily(a: string, b: string): boolean {
  if (isViewFamily(a) && isViewFamily(b)) return true;
  return a.toLowerCase() === b.toLowerCase() && (isExecuteFamily(a) || !isViewFamily(a));
}

/** D2：渲染分组——连续同族 tool 记录（≥2）合并批组；R3 插入日期分隔。 */
interface RenderNode {
  key: string;
  kind: 'single' | 'group' | 'day';
  record?: WorkerMessageRecord;
  records?: WorkerMessageRecord[];
  dayLabel?: string;
}
const renderNodes = computed<RenderNode[]>(() => {
  const nodes: RenderNode[] = [];
  let i = 0;
  const list = transcript.value;
  let lastDay: string | null = null;
  const pushDayIfNeeded = (rec: WorkerMessageRecord) => {
    const dk = dayKey(rec.at);
    if (!dk || dk === lastDay) return;
    lastDay = dk;
    nodes.push({ key: `day:${dk}`, kind: 'day', dayLabel: dayLabel(dk) });
  };
  while (i < list.length) {
    const rec = list[i];
    if (rec.kind !== 'tool' || !rec.toolKind) {
      pushDayIfNeeded(rec);
      nodes.push({ key: rec.id, kind: 'single', record: rec });
      i += 1;
      continue;
    }
    let j = i + 1;
    while (
      j < list.length &&
      list[j].kind === 'tool' &&
      list[j].toolKind &&
      sameBatchFamily(rec.toolKind!, list[j].toolKind!)
    ) {
      j += 1;
    }
    const group = list.slice(i, j);
    pushDayIfNeeded(rec);
    if (group.length >= 2) {
      nodes.push({ key: `g:${rec.id}`, kind: 'group', records: group });
    } else {
      for (const r of group) nodes.push({ key: r.id, kind: 'single', record: r });
    }
    i = j;
  }
  return nodes;
});

/** 组内是否含流式记录（running tail）→ 批组 sweep。 */
function isStreamingIn(records: WorkerMessageRecord[]): boolean {
  const t = store.tail;
  if (t.workerId !== store.selectedWorkerId) return false;
  return records.some((r) => r.id in t.records);
}

const lastRecord = computed(() => transcript.value[transcript.value.length - 1] || null);

/** B1：transcript 中最后一条 user 消息 id（仅此条可编辑重放）。 */
const lastUserMessageId = computed(() => {
  for (let i = transcript.value.length - 1; i >= 0; i--) {
    if (transcript.value[i].role === 'user') return transcript.value[i].id;
  }
  return null;
});

/** error 重试：最后一条 user 消息文本（回填 composer，不自动发送）。 */
const lastUserText = computed(() => {
  for (let i = transcript.value.length - 1; i >= 0; i--) {
    if (transcript.value[i].role === 'user') return transcript.value[i].text || '';
  }
  return '';
});

/** B1：回合末 = 最后一条 assistant 消息（message kind，非 thought/tool）。 */
const turnEndId = computed(() => {
  for (let i = transcript.value.length - 1; i >= 0; i--) {
    const m = transcript.value[i];
    if (m.role === 'assistant' && m.kind !== 'thought' && m.kind !== 'tool') return m.id;
  }
  return null;
});

const tailIds = computed(() =>
  store.tail.workerId === store.selectedWorkerId ? store.tail.order.join(',') : '',
);

const canLoadEarlier = computed(
  () => !!worker.value?.messagesTruncated || earlierMore.value,
);

// ── D4：运行指示行（busy 时消息流末尾 shimmer + ≥5s 计时） ──────────────
const busySince = ref<number | null>(null);
const nowTick = ref(Date.now());
let tickTimer: number | null = null;

watch(
  () => [worker.value?.busy, worker.value?.workerId, worker.value?.activeLocalId] as const,
  ([busy, wid, lid], prev) => {
    const wasBusy = prev?.[0];
    if (wasBusy && !busy && wid && lid && busySince.value != null) {
      store.lastTurnElapsedMs[`${wid}:${lid}`] = Math.max(0, Date.now() - busySince.value);
    }
    busySince.value = busy ? (busySince.value ?? Date.now()) : null;
  },
  { immediate: true },
);
watch(busySince, (v) => {
  if (tickTimer !== null) window.clearInterval(tickTimer);
  tickTimer = null;
  if (v !== null) tickTimer = window.setInterval(() => (nowTick.value = Date.now()), 1000);
});
onMounted(() => {
  if (busySince.value !== null && tickTimer === null) {
    tickTimer = window.setInterval(() => (nowTick.value = Date.now()), 1000);
  }
});
onBeforeUnmount(() => {
  if (tickTimer !== null) window.clearInterval(tickTimer);
});

const showWorking = computed(() => !!worker.value?.busy);
const workingElapsed = computed(() => {
  if (busySince.value === null) return 0;
  return Math.max(0, Math.floor((nowTick.value - busySince.value) / 1000));
});

function scrollToBottom(force = false): void {
  const el = scroller.value;
  if (!el) return;
  if (force || stick.value) el.scrollTop = el.scrollHeight;
  fabVisible.value = !stick.value;
  if (stick.value) newCount.value = 0;
}

function onScroll(): void {
  const el = scroller.value;
  if (!el) return;
  stick.value = el.scrollHeight - el.scrollTop - el.clientHeight < 24;
  fabVisible.value = !stick.value;
  if (stick.value) newCount.value = 0;
}

// 流式推进 / 整表更新 → 吸底跟随；上滚时统计新消息。
let prevLen = 0;
watch(
  () =>
    `${transcript.value.length}|${lastRecord.value?.id ?? ''}|${lastRecord.value?.text?.length ?? 0}|${
      lastRecord.value?.status ?? ''
    }|${tailIds.value}`,
  () => {
    if (!stick.value && transcript.value.length > prevLen) {
      newCount.value += transcript.value.length - prevLen;
    }
    prevLen = transcript.value.length;
    void nextTick(() => scrollToBottom());
  },
);

// 新 user 消息强制吸底。
watch(lastRecord, (rec, prev) => {
  if (rec && rec.role === 'user' && rec.id !== prev?.id) {
    stick.value = true;
    void nextTick(() => scrollToBottom(true));
  }
});

// 切 worker / 切 session → 重置为吸底并立即贴底 + 清空更早缓冲。
watch(
  () => `${store.selectedWorkerId}:${worker.value?.activeLocalId ?? ''}`,
  () => {
    stick.value = true;
    newCount.value = 0;
    earlier.value = [];
    earlierMore.value = false;
    void nextTick(() => scrollToBottom(true));
  },
);

function toBottom(): void {
  stick.value = true;
  scrollToBottom(true);
}

/** B8：向前加载更早消息（锚定当前首条可见位置，避免跳动）。 */
async function onLoadEarlier(): Promise<void> {
  const w = worker.value;
  if (!w || earlierLoading.value) return;
  earlierLoading.value = true;
  const before = earlier.value.length ? earlier.value[0].id : transcript.value[0]?.id;
  const res = await loadEarlier(w.workerId, before);
  earlierLoading.value = false;
  if (!res?.messages?.length) return;
  const el = scroller.value;
  const prevHeight = el ? el.scrollHeight : 0;
  const prevScroll = el ? el.scrollTop : 0;
  // 服务端返回按时间序的更早消息 → 前插去重。
  const known = new Set(earlier.value.map((m) => m.id));
  earlier.value = [...res.messages.filter((m) => !known.has(m.id)), ...earlier.value];
  earlierMore.value = res.more;
  await nextTick();
  if (el) el.scrollTop = prevScroll + (el.scrollHeight - prevHeight);
}

const loading = computed(() => {
  const w = worker.value;
  // 切选瞬间（messagesOmitted 瞬态）：先清空转录区，等整表重建。
  return !!w && w.messagesOmitted === true;
});

// ── T12：加载骨架 200ms 延迟浮现（cindy 语义：快路径永不闪骨架） ─────────
const loadingShown = ref(false);
let loadingDelayTimer: number | null = null;
watch(
  loading,
  (v) => {
    if (loadingDelayTimer !== null) {
      window.clearTimeout(loadingDelayTimer);
      loadingDelayTimer = null;
    }
    if (v) {
      loadingDelayTimer = window.setTimeout(() => {
        loadingDelayTimer = null;
        if (loading.value) loadingShown.value = true;
      }, 200);
    } else {
      loadingShown.value = false;
    }
  },
  { immediate: true },
);
onBeforeUnmount(() => {
  if (loadingDelayTimer !== null) window.clearTimeout(loadingDelayTimer);
});

function isStreaming(rec: WorkerMessageRecord): boolean {
  const t = store.tail;
  return t.workerId === store.selectedWorkerId && rec.id in t.records;
}
</script>

<template>
  <div class="stream-wrap" data-ds-part="thread">
    <div ref="scroller" class="stream" role="log" @scroll.passive="onScroll">
      <!-- T12：加载骨架（200ms 延迟浮现；气泡轮廓 + 灰条 pulse；快路径不闪骨架） -->
      <template v-if="loading">
        <div v-if="loadingShown" class="stream-inner skel-transcript" aria-hidden="true">
          <div class="skel-msg user">
            <span class="skel-bubble"><span class="skel-line" style="width: 70%"></span></span>
          </div>
          <div class="skel-msg agent">
            <span class="skel-line" style="width: 92%"></span>
            <span class="skel-line" style="width: 84%"></span>
            <span class="skel-line" style="width: 46%"></span>
          </div>
          <div class="skel-msg agent">
            <span class="skel-line" style="width: 60%"></span>
          </div>
        </div>
        <div v-else class="wcs-empty wcs-empty-loading" aria-busy="true">正在加载转录…</div>
      </template>
      <!-- 空态：品牌 mark + 标题 + 副文 + 快捷键芯片（C1：按 hub / worker role 区分文案） -->
      <div v-else-if="!transcript.length" class="stream-empty">
        <CoaxMark :size="64" tile class="empty-mark" />
        <h3 class="empty-title">{{ emptyTitle }}</h3>
        <p class="empty-sub">{{ emptySub }}</p>
        <div class="empty-chips">
          <button
            v-for="s in suggestions"
            :key="s"
            type="button"
            class="suggest-chip"
            @click="onSuggestion(s)"
          >{{ s }}</button>
        </div>
        <p class="empty-kbd">Enter 发送 · Shift+Enter 换行 · Ctrl+K 命令面板 · Ctrl+Shift+X 停止</p>
      </div>
      <div v-else class="stream-inner">
        <!-- B8：较早消息截断 → 加载更早 -->
        <div v-if="canLoadEarlier" class="load-earlier-row">
          <button type="button" class="load-earlier-btn" :disabled="earlierLoading" @click="onLoadEarlier">
            {{ earlierLoading ? '加载中…' : '加载更早的消息' }}
          </button>
        </div>
        <template v-for="node in renderNodes" :key="node.key">
          <div v-if="node.kind === 'day'" class="day-sep" role="separator">
            <span class="day-sep-label">{{ node.dayLabel }}</span>
          </div>
          <ToolGroupRow
            v-else-if="node.kind === 'group'"
            :records="node.records!"
            :streaming="isStreamingIn(node.records!)"
          />
          <MessageRow
            v-else
            :record="node.record!"
            :streaming="isStreaming(node.record!)"
            :is-last-user="node.record!.id === lastUserMessageId"
            :is-turn-end="node.record!.id === turnEndId"
            :retry-text="node.record!.kind === 'error' ? lastUserText : undefined"
          />
        </template>
        <!-- D4：运行指示行（busy；≥5s 显示耗时） -->
        <div v-if="showWorking" class="working-row" role="status">
          <span class="working-text">正在处理</span>
          <span v-if="workingElapsed >= 5" class="working-elapsed">{{ fmtDuration(workingElapsed * 1000) }}</span>
        </div>
      </div>
      <div class="stream-pad"></div>
    </div>
    <!-- B7：新消息 pill（上滚期间到达时显示，点击吸底；T13 aria-live 播报计数） -->
    <button
      v-if="newCount > 0"
      type="button"
      class="new-msg-pill"
      aria-live="polite"
      @click="toBottom"
    >
      {{ newCount }} 条新消息
    </button>
    <!-- 回底 FAB：32 圆 chevron SVG，无 pack 无阴影（有新消息 pill 时隐藏） -->
    <button
      v-if="fabVisible && newCount === 0"
      type="button"
      class="scroll-fab"
      title="滚动到最新"
      @click="toBottom"
    >
      <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M4 6.25L8 10.25l4-4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
      </svg>
    </button>
  </div>
</template>

<style scoped>
.stream-wrap {
  position: relative;
  flex: 1;
  min-height: 0;
  display: flex;
}
.stream {
  flex: 1;
  overflow-y: auto;
  padding: 16px 0 12px;
}
/* 阅读列：min(100% - 48, 800) 居中；D1 回合节奏 = 列 gap 8 + user 回合首 margin */
.stream-inner {
  width: min(100% - 48px, 800px);
  margin: 0 auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.stream-inner :deep(.msg.role-user) {
  margin-top: 10px;
}
.stream-pad {
  height: 12px;
}

/* ── T12：转录加载骨架（气泡轮廓 + 灰条 pulse；200ms 延迟浮现） ── */
.skel-transcript {
  padding-top: 8px;
}
.skel-msg {
  display: flex;
  flex-direction: column;
  gap: 7px;
  padding: 8px 2px;
}
.skel-msg.user {
  align-items: flex-end;
}
.skel-bubble {
  display: inline-flex;
  flex-direction: column;
  gap: 7px;
  width: 38%;
  min-width: 160px;
  padding: 10px 14px;
  border-radius: var(--wcs-specific-radius-card);
  border-bottom-right-radius: 4px;
  background: color-mix(in srgb, var(--wcs-alias-hover) 60%, transparent);
}
.skel-line {
  height: 11px;
  border-radius: var(--wcs-alias-radius-control);
  background: var(--wcs-alias-hover);
  animation: skel-transcript-pulse 1.6s ease-in-out infinite;
}
@keyframes skel-transcript-pulse {
  0%,
  100% {
    opacity: 1;
  }
  50% {
    opacity: 0.45;
  }
}

/* 空态 */
.stream-empty {
  height: 100%;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 4px;
  padding: 24px;
  text-align: center;
}
.empty-mark {
  opacity: 0.9;
  margin-bottom: 12px;
}
.empty-title {
  margin: 0;
  font-size: var(--wcs-text-18);
  font-weight: 500;
}
.empty-sub {
  margin: 2px 0 14px;
  font-size: var(--wcs-text-13);
  color: var(--wcs-alias-fg-muted);
}
/* D14：建议提示词 chip（点击预填充）+ 快捷键说明行 */
.empty-chips {
  display: flex;
  gap: 8px;
  flex-wrap: wrap;
  justify-content: center;
}
.suggest-chip {
  height: 30px;
  padding: 0 14px;
  display: inline-flex;
  align-items: center;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-btn);
  background: transparent;
  color: var(--wcs-alias-fg-muted);
  font-size: var(--wcs-text-13);
  cursor: pointer;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.suggest-chip:hover {
  border-color: color-mix(in srgb, var(--wcs-alias-accent) 45%, transparent);
  background: color-mix(in srgb, var(--wcs-alias-accent) 8%, transparent);
  color: var(--wcs-alias-fg);
}
.suggest-chip:focus-visible {
  outline: 2px solid var(--wcs-specific-focus-ring);
  outline-offset: 2px;
}
.empty-kbd {
  margin: 14px 0 0;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
}

/* D4：运行指示行（shimmer 扫光文字 + 计时；reduced-motion 静态） */
.working-row {
  display: flex;
  align-items: baseline;
  gap: 8px;
  padding: 2px 4px;
  font-size: var(--wcs-text-13);
  user-select: none;
}
.working-text {
  color: var(--wcs-alias-run);
  background: linear-gradient(
    90deg,
    color-mix(in srgb, var(--wcs-alias-run) 45%, transparent),
    var(--wcs-alias-run),
    color-mix(in srgb, var(--wcs-alias-run) 45%, transparent)
  );
  background-size: 200% 100%;
  -webkit-background-clip: text;
  background-clip: text;
  animation: working-shimmer 1.8s linear infinite;
}
@keyframes working-shimmer {
  0% {
    background-position: 150% 0;
  }
  100% {
    background-position: -50% 0;
  }
}
.working-elapsed {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  font-variant-numeric: tabular-nums;
}
@media (prefers-reduced-motion: reduce) {
  .working-text {
    animation: none;
    background: none;
    color: var(--wcs-alias-run);
  }
}

.scroll-fab {
  position: absolute;
  right: 24px;
  bottom: 16px;
  width: 32px;
  height: 32px;
  border-radius: 50%;
  background: var(--wcs-alias-panel);
  color: var(--wcs-alias-fg);
  border: 1px solid var(--wcs-alias-line-strong);
  display: grid;
  place-items: center;
  z-index: 20;
}
.scroll-fab:hover {
  border-color: var(--wcs-alias-fg-faint);
  background: var(--wcs-alias-hover);
}

/* B7：新消息 pill（上滚期间到达时居中显示，点击吸底；accent 语言对齐 A1 queue-pill） */
.new-msg-pill {
  position: absolute;
  left: 50%;
  transform: translateX(-50%);
  bottom: 24px;
  height: 32px;
  padding: 0 16px;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  border: 1px solid color-mix(in srgb, var(--wcs-alias-accent) 40%, transparent);
  border-radius: var(--wcs-specific-radius-btn);
  background: color-mix(in srgb, var(--wcs-alias-accent) 14%, var(--wcs-alias-panel));
  color: var(--wcs-alias-accent);
  font-size: var(--wcs-text-13);
  font-weight: 500;
  cursor: pointer;
  z-index: 20;
  box-shadow: var(--wcs-alias-shadow-menu);
}
.new-msg-pill:hover {
  background: color-mix(in srgb, var(--wcs-alias-accent) 20%, var(--wcs-alias-panel));
}

/* B8：加载更早消息（chip 档按钮，居中在消息流顶部） */
.load-earlier-row {
  display: flex;
  justify-content: center;
  padding: 2px 0 6px;
}
.load-earlier-btn {
  height: 28px;
  padding: 0 14px;
  display: inline-flex;
  align-items: center;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-btn);
  background: var(--wcs-alias-chip);
  color: var(--wcs-alias-fg-muted);
  font-size: var(--wcs-text-12);
  cursor: pointer;
}
.load-earlier-btn:hover:not(:disabled) {
  color: var(--wcs-alias-fg);
  background: var(--wcs-alias-hover);
}
.load-earlier-btn:disabled {
  opacity: 0.6;
  cursor: default;
}

.day-sep {
  display: flex;
  align-items: center;
  gap: 12px;
  margin: 14px 0 8px;
  color: var(--wcs-alias-fg-faint);
  font-size: var(--wcs-text-11);
  font-weight: 500;
  user-select: none;
}
.day-sep::before,
.day-sep::after {
  content: '';
  flex: 1;
  height: 1px;
  background: var(--wcs-alias-line);
}
.day-sep-label {
  flex: none;
  letter-spacing: 0.02em;
}
</style>
