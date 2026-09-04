<script setup lang="ts">
// T10：Subagent spectator 只读观察视图（ChatACP WorkersApp spectator 语义）：
// 侧栏「子代理」段点击进入——header（返回 + label + 状态 + 启动时间 + 只读徽章）
// + 复用 MessageRow（readonly 模式）渲染转录：操作条与 plan 审批被 prop 硬关，
// fork/delete/编辑重放对任何 worker 均不可达，观察态真正只读。
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import MessageRow from './MessageRow.vue';
import CoaxMark from './CoaxMark.vue';
import { findSpectator, selectSpectator, store } from '../stores/store';
import { fmtDuration, wfStatusText } from '../util/format';

const spectator = computed(() => findSpectator(store.ui.spectatorId));

const scroller = ref<HTMLElement | null>(null);

function toBottom(): void {
  const el = scroller.value;
  if (el) el.scrollTop = el.scrollHeight;
}

// 新消息到达时贴底（仅当已在底部附近才跟随，避免抢滚动）。
function nearBottom(): boolean {
  const el = scroller.value;
  if (!el) return true;
  return el.scrollHeight - el.scrollTop - el.clientHeight < 48;
}
watch(
  () => spectator.value?.messages.length,
  () => {
    if (nearBottom()) void nextTick(toBottom);
  },
);
onMounted(() => void nextTick(toBottom));

// 运行中耗时每秒刷新
const nowTick = ref(Date.now());
let tickTimer: number | null = null;
watch(
  () => spectator.value?.id ?? null,
  (id) => {
    if (tickTimer !== null) window.clearInterval(tickTimer);
    tickTimer = null;
    if (id) tickTimer = window.setInterval(() => (nowTick.value = Date.now()), 1000);
  },
  { immediate: true },
);
onBeforeUnmount(() => {
  if (tickTimer !== null) window.clearInterval(tickTimer);
});

const statusText = computed(() => wfStatusText(spectator.value?.status));
const running = computed(() => {
  const s = String(spectator.value?.status || '').toLowerCase();
  return s === 'running' || s === 'in_progress' || s === 'pending';
});
const elapsed = computed(() => {
  const started = spectator.value?.startedAt;
  return started ? fmtDuration(nowTick.value - started) : '';
});
</script>

<template>
  <section v-if="spectator" class="spectator-page">
    <header class="sp-header" data-ds-part="header">
      <button
        type="button"
        class="wcs-icon-btn sm"
        title="返回（Esc）"
        @click="selectSpectator(spectator.id)"
      >
        <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M10 3.5L5.5 8 10 12.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
      </button>
      <span class="sp-avatar">{{ (spectator.label || '?').slice(0, 1) }}</span>
      <span class="sp-title" :title="spectator.id">{{ spectator.label || spectator.id }}</span>
      <span class="wcs-badge sub" title="Subagent 只读观察">SUBAGENT</span>
      <span class="wcs-badge readonly-badge" title="只读视图：不可发送消息">只读</span>
      <span class="spacer"></span>
      <span v-if="running" class="wcs-dot running" title="运行中"></span>
      <span class="sp-status" :class="{ running }">{{ statusText }}</span>
      <span v-if="elapsed" class="sp-elapsed wcs-mono">{{ elapsed }}</span>
    </header>
    <div ref="scroller" class="sp-stream" role="log" aria-live="polite" aria-relevant="additions">
      <div v-if="!spectator.messages.length" class="sp-empty">
        <CoaxMark :size="44" tile />
        <p>Subagent 尚未产生消息</p>
      </div>
      <div v-else class="sp-inner">
        <div v-if="spectator.messagesTruncated" class="sp-truncated">更早的消息已被截断 · 仅显示最近部分</div>
        <MessageRow
          v-for="rec in spectator.messages"
          :key="rec.id"
          :record="rec"
          :readonly="true"
          :streaming="running && rec.id === spectator.messages[spectator.messages.length - 1]?.id"
        />
      </div>
    </div>
  </section>
</template>

<style scoped>
.spectator-page {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
.sp-header {
  flex: none;
  min-height: 48px;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 16px;
  border-bottom: 1px solid var(--wcs-alias-line);
  background: var(--wcs-specific-header-bg);
}
.sp-avatar {
  width: 24px;
  height: 24px;
  display: grid;
  place-items: center;
  border-radius: 50%;
  background: var(--wcs-alias-chip);
  color: var(--wcs-alias-primary-inject);
  font-size: var(--wcs-text-10);
  font-weight: 500;
  user-select: none;
}
.sp-title {
  font-size: var(--wcs-text-14);
  font-weight: 500;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  max-width: 32%;
}
.wcs-badge.sub {
  color: var(--wcs-alias-primary-inject);
  border: 1px solid color-mix(in srgb, var(--wcs-alias-primary-inject) 45%, transparent);
  background: transparent;
}
.readonly-badge {
  background: transparent;
  color: var(--wcs-alias-fg-dim);
  border: 1px solid var(--wcs-alias-line-strong);
}
.spacer {
  flex: 1;
}
.sp-status {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
  flex: none;
}
.sp-status.running {
  color: var(--wcs-alias-run);
}
.sp-elapsed {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
  font-variant-numeric: tabular-nums;
  flex: none;
}
.sp-stream {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 16px 0 16px;
}
.sp-inner {
  width: min(100% - 48px, 800px);
  margin: 0 auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.sp-inner :deep(.msg.role-user) {
  margin-top: 10px;
}
.sp-truncated {
  text-align: center;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
  padding: 2px 0 6px;
}
.sp-empty {
  height: 100%;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 8px;
  color: var(--wcs-alias-fg-dim);
  font-size: var(--wcs-text-13);
}
.sp-empty p {
  margin: 0;
}
</style>
