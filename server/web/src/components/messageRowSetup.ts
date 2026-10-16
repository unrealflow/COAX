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
import { useMsgImgLightbox, useMsgQuote } from './messageRowUi';

export type MessageRowProps = {
  record: WorkerMessageRecord;
  streaming?: boolean;
    isLastUser?: boolean;
    isTurnEnd?: boolean;
    readonly?: boolean;
    retryText?: string;
};

export function useMessageRow(props: MessageRowProps) {

  const expanded = ref(false);
  const mdRoot = ref<HTMLElement | null>(null);
  const planFeedback = ref(false);
  const planText = ref('');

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
    const t = dutyFold.value ? dutyFold.value.body : mdText.value;
    if (!props.streaming && t.length > MAX_RENDER_CHARS) {
      return (
        renderMarkdown(t.slice(0, MAX_RENDER_CHARS)) +
        '<div class="msg-truncated">… 内容过长已截断（复制按钮可获得完整内容）</div>'
      );
    }
    return renderMarkdown(t);
  });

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

  /** ChatACP latestThoughtPreview：最新两条非空行、最新在前（单行 ellipsis 下仍可见当前输出）。 */
  const thoughtPreview = computed(() => {
    const text = String(props.record.text || '').replace(/\s+$/u, '');
    if (!text) return '';
    const kept: string[] = [];
    const lines = text.split(/\r?\n/);
    for (let i = lines.length - 1; i >= 0 && kept.length < 2; i--) {
      if (lines[i].trim()) kept.push(lines[i].trimEnd());
    }
    const out = kept.join('\n');
    return out.length > 280 ? out.slice(0, 280) : out;
  });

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
    return dur !== undefined && dur >= 3000 ? fmtThinkDur(dur) : '';
  });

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

  /** ChatACP ThoughtRow 标题：流式 Thinking·Xs / 结束 Thought for Xs / 无时长 Thinking。 */
  const thoughtTitle = computed(() => {
    if (props.record.kind !== 'thought') return 'Thinking';
    if (props.streaming) {
      const s = thinkElapsed.value;
      return s > 0 ? `Thinking · ${s}s` : 'Thinking';
    }
    return frozenThinkDur.value ? `Thought for ${frozenThinkDur.value}` : 'Thinking';
  });

  const isTool = computed(() => props.record.kind === 'tool');
  const toolExpandable = computed(
    () => isTool.value && (!!props.record.detailSections?.length || !!props.record.detail),
  );
    const toolActionable = computed(() => isTool.value && !toolExpandable.value && !!props.record.path);
  const toolStatusCls = computed(() => {
    const k = toolStatusIconKey(props.record.status);
    return k === 'ok' ? 'ok' : k === 'err' ? 'err' : k === 'run' ? 'run' : '';
  });
    const chatStatusAttr = computed(() => {
    const s = String(props.record.status || '').toLowerCase();
    if (/^(completed|done|success|ok)$/.test(s)) return 'completed';
    if (/^(error|failed)$/.test(s)) return 'failed';
    if (/^(pending|running|in_progress)$/.test(s)) return 'running';
    return undefined;
  });
    const statusIconComp = computed<Component | null>(() => {
    switch (toolStatusIconKey(props.record.status)) {
      case 'ok': return CircleCheck;
      case 'err': return CircleX;
      case 'run': return LoaderCircle;
      case 'cancelled': return CircleMinus;
      default: return null;
    }
  });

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
    const kindCls = computed(() => toolKindClass(props.record.toolKind));

  const sysLabel = computed(() => roleLabel(props.record));
  const isUser = computed(() => (props.record.role || 'assistant') === 'user');
  const isPrimaryInject = computed(() => props.record.source === 'primary');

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

    function isDiffSection(sec: { body?: string; label?: string }): boolean {
    return /patch|diff/i.test(sec.label || '') && !!(sec.body || '');
  }

  function onOpenPath(): void {
    if (props.record.path) void openFile(props.record.path);
  }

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

    function onFork(): void {
    closeMore();
    const w = findWorker(store.selectedWorkerId);
    if (!w) return;
    void forkSession(w.workerId, w.activeLocalId, props.record.id);
  }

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

    const editing = ref(false);
  const editText = ref('');
  const editBusy = ref(false);

    const imgLightbox = ref<string | null>(null);
  useMsgImgLightbox(imgLightbox);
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

  const { quoteSel, onMsgMouseUp, applyQuote, clearQuoteSel } = useMsgQuote();

  return {
    expanded,
    mdRoot,
    planFeedback,
    planText,
    mdText,
    mdThrottleTimer,
    dutyFold,
    mdHtml,
    MAX_RENDER_CHARS,
    thoughtTitle,
    thoughtPreview,
    thoughtTimes,
    thoughtDuration,
    fmtThinkDur,
    frozenThinkDur,
    nowTick,
    tickTimer,
    thinkElapsed,
    isTool,
    toolExpandable,
    toolActionable,
    toolStatusCls,
    chatStatusAttr,
    statusIconComp,
    secKind,
    copiedSec,
    copiedSecTimer,
    kindCls,
    sysLabel,
    isUser,
    isPrimaryInject,
    planPending,
    planState,
    planStateLabel,
    planItemState,
    planItems,
    planCountLabel,
    onRetry,
    diffHtml,
    isDiffSection,
    onOpenPath,
    copied,
    copiedTimer,
    moreOpen,
    closeMore,
    onMoreClick,
    closeMoreOutside,
    onFork,
    onDelete,
    editing,
    editText,
    editBusy,
    imgLightbox,
    recordImages,
    startEdit,
    cancelEdit,
    turnUsageLine,
    quoteSel,
    onMsgMouseUp,
    applyQuote,
    clearQuoteSel,
    ToolIcon,
    Brain,
    ChevronRight,
    toolStatusText,
    copyDetail,
    renderMarkdown,
    planApprove,
    planReject,
    planSubmitFeedback,
    submitEdit,
    copyMessage,
    fmtFull,
    fmtRelative,
    fmtTokens
  };
}
