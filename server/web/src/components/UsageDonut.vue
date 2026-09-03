<script setup lang="ts">
// Usage donut（SVG 环形）：usageDisplay + contextWindow；点击展开明细。
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import type { TurnUsage, UsageDisplay, WorkerUiEntry } from '../api/types';
import { activeSessionOf, contextWindowOf } from '../stores/store';
import { fmtTokens } from '../util/format';

const props = defineProps<{ worker: WorkerUiEntry | null }>();

const open = ref(false);
const root = ref<HTMLElement | null>(null);

const session = computed(() => activeSessionOf(props.worker));
const usage = computed<TurnUsage | undefined>(() => session.value?.usage);
const display = computed<UsageDisplay | undefined>(() => session.value?.usageDisplay);

const contextTokens = computed(
  () => display.value?.contextTokens ?? usage.value?.totalTokens ?? usage.value?.inputTokens ?? 0,
);
const window_ = computed(() => {
  const w = display.value?.contextWindow;
  if (w && w > 0) return w;
  return contextWindowOf(props.worker) ?? undefined;
});
const pct = computed(() => {
  if (!window_.value || !contextTokens.value) return 0;
  return Math.min(100, Math.max(0, (contextTokens.value / window_.value) * 100));
});

const R = 9;
const C = 2 * Math.PI * R;
const dash = computed(() => `${(pct.value / 100) * C} ${C}`);

const ringColor = computed(() => {
  if (pct.value >= 90) return 'var(--wcs-alias-err)';
  if (pct.value >= 70) return 'var(--wcs-alias-run)';
  return 'var(--wcs-specific-donut-ring)';
});

const centerLabel = computed(() =>
  contextTokens.value ? `${Math.round(pct.value)}%` : '—',
);

const detailRows = computed(() => {
  const rows: Array<{ k: string; v: string }> = [];
  rows.push({
    k: '上下文',
    v: `${fmtTokens(contextTokens.value)}${window_.value ? ` / ${fmtTokens(window_.value)}` : ''}`,
  });
  if (display.value?.turnInputTokens !== undefined || usage.value?.inputTokens !== undefined) {
    rows.push({ k: '本轮输入', v: fmtTokens(display.value?.turnInputTokens ?? usage.value?.inputTokens) });
  }
  if (display.value?.turnOutputTokens !== undefined || usage.value?.outputTokens !== undefined) {
    rows.push({ k: '本轮输出', v: fmtTokens(display.value?.turnOutputTokens ?? usage.value?.outputTokens) });
  }
  if (display.value?.cacheReadRate !== undefined) {
    rows.push({ k: '缓存命中', v: `${Math.round((display.value.cacheReadRate || 0) * 100)}%` });
  }
  if (usage.value?.cacheReadTokens !== undefined) {
    rows.push({ k: '缓存读', v: fmtTokens(usage.value.cacheReadTokens) });
  }
  return rows;
});

function onDocClick(e: MouseEvent): void {
  if (root.value && !root.value.contains(e.target as Node)) open.value = false;
}
onMounted(() => document.addEventListener('mousedown', onDocClick));
onBeforeUnmount(() => document.removeEventListener('mousedown', onDocClick));
</script>

<template>
  <div ref="root" class="donut-root">
    <button
      type="button"
      class="donut-btn"
      :title="`上下文 ${fmtTokens(contextTokens)}${window_ ? ` / 窗口 ${fmtTokens(window_)}` : ''}`"
      @click="open = !open"
    >
      <svg width="24" height="24" viewBox="0 0 24 24">
        <circle cx="12" cy="12" :r="R" fill="none" stroke="var(--wcs-specific-donut-track)" stroke-width="2.5" />
        <circle
          cx="12"
          cy="12"
          :r="R"
          fill="none"
          :stroke="ringColor"
          stroke-width="2.5"
          stroke-linecap="round"
          :stroke-dasharray="dash"
          transform="rotate(-90 12 12)"
        />
        <text x="12" y="15" text-anchor="middle" class="donut-text">{{ centerLabel }}</text>
      </svg>
    </button>
    <div v-if="open" class="donut-pop">
      <div class="donut-title">Token / 上下文用量（当前会话）</div>
      <div v-for="row in detailRows" :key="row.k" class="donut-row">
        <span class="k">{{ row.k }}</span>
        <span class="v wcs-mono">{{ row.v }}</span>
      </div>
      <div v-if="!detailRows.length" class="wcs-empty">暂无用量数据</div>
    </div>
  </div>
</template>

<style scoped>
.donut-root {
  position: relative;
  flex: none;
}
.donut-btn {
  display: inline-flex;
  border-radius: 50%;
  padding: 1px;
}
.donut-btn:hover {
  background: var(--wcs-specific-row-hover);
}
.donut-text {
  font-size: 6.6px;
  fill: var(--wcs-alias-fg-muted);
  font-family: inherit;
}
.donut-pop {
  position: absolute;
  bottom: calc(100% + 8px);
  right: 0;
  width: 230px;
  background: var(--wcs-specific-popover-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-menu);
  padding: 10px 12px;
  z-index: 140;
}
.donut-title {
  font-size: var(--wcs-text-12);
  font-weight: 500;
  color: var(--wcs-alias-fg-muted);
  margin-bottom: 6px;
}
.donut-row {
  display: flex;
  justify-content: space-between;
  gap: 10px;
  font-size: var(--wcs-text-12);
  padding: 2px 0;
}
.donut-row .k {
  color: var(--wcs-alias-fg-dim);
}
.donut-row .v {
  color: var(--wcs-alias-fg);
}
</style>
