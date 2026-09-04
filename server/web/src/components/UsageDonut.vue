<script setup lang="ts">
// Usage donut（SVG 环形）：usageDisplay + contextWindow；点击展开明细。
// T11（dsh ContextMeter 语义）：无数据也渲染 0% 灰环；明细分「本轮 / 会话」两节，
// 本轮构成三段条（输入 / 输出 / 缓存读），补缓存写与命中率。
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
  if (!window_.value) return 'var(--wcs-specific-donut-track)'; // T11：无窗口数据 → 灰环
  if (pct.value >= 90) return 'var(--wcs-alias-err)';
  if (pct.value >= 70) return 'var(--wcs-alias-run)';
  return 'var(--wcs-specific-donut-ring)';
});

// T11：中心恒显百分比（无数据 0%），不再显示「—」
const centerLabel = computed(() => `${Math.round(pct.value)}%`);

const turnInput = computed(() => display.value?.turnInputTokens ?? usage.value?.inputTokens ?? 0);
const turnOutput = computed(() => display.value?.turnOutputTokens ?? usage.value?.outputTokens ?? 0);
const cacheRead = computed(() => usage.value?.cacheReadTokens ?? 0);
const cacheWrite = computed(() => usage.value?.cacheWriteTokens ?? 0);

/** T11：本轮构成三段（输入 / 输出 / 缓存读；互为占比，无数据时不渲染）。 */
const turnParts = computed(() => {
  const parts = [
    { k: '输入', v: turnInput.value, color: 'var(--wcs-alias-accent)' },
    { k: '输出', v: turnOutput.value, color: 'var(--wcs-alias-ok)' },
    { k: '缓存读', v: cacheRead.value, color: 'var(--wcs-alias-primary-inject)' },
  ].filter((p) => p.v > 0);
  const total = parts.reduce((s, p) => s + p.v, 0);
  if (!total) return null;
  return { parts: parts.map((p) => ({ ...p, pct: (p.v / total) * 100 })), total };
});

const cacheRatePct = computed(() =>
  display.value?.cacheReadRate !== undefined
    ? `${Math.round((display.value.cacheReadRate || 0) * 100)}%`
    : '',
);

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
      :title="`上下文 ${fmtTokens(contextTokens)}${window_ ? ` / 窗口 ${fmtTokens(window_)}` : ' · 暂无窗口数据'}`"
      :aria-label="`上下文用量 ${Math.round(pct)}%`"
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
    <div v-if="open" class="donut-pop" role="dialog" aria-label="上下文用量明细">
      <!-- T11：dsh ContextMeter 头部——大百分比 + 绝对值 -->
      <div class="donut-hero">
        <span class="donut-big">{{ Math.round(pct) }}<i>%</i></span>
        <span class="donut-abs wcs-mono">{{ fmtTokens(contextTokens) }}{{ window_ ? ` / ${fmtTokens(window_)}` : '' }}</span>
      </div>
      <div class="donut-sep">本轮</div>
      <div class="donut-row"><span class="k">输入</span><span class="v wcs-mono">{{ fmtTokens(turnInput) }}</span></div>
      <div class="donut-row"><span class="k">输出</span><span class="v wcs-mono">{{ fmtTokens(turnOutput) }}</span></div>
      <template v-if="turnParts">
        <div class="donut-bar" aria-hidden="true">
          <span
            v-for="p in turnParts.parts"
            :key="p.k"
            class="donut-bar-seg"
            :style="{ width: `${p.pct}%`, background: p.color }"
          ></span>
        </div>
        <div class="donut-legend">
          <span v-for="p in turnParts.parts" :key="p.k" class="donut-legend-item">
            <i :style="{ background: p.color }"></i>{{ p.k }} {{ Math.round(p.pct) }}%
          </span>
        </div>
      </template>
      <template v-if="cacheRatePct || cacheRead || cacheWrite">
        <div class="donut-sep">缓存</div>
        <div v-if="cacheRatePct" class="donut-row"><span class="k">命中率</span><span class="v wcs-mono">{{ cacheRatePct }}</span></div>
        <div v-if="cacheRead" class="donut-row"><span class="k">缓存读</span><span class="v wcs-mono">{{ fmtTokens(cacheRead) }}</span></div>
        <div v-if="cacheWrite" class="donut-row"><span class="k">缓存写</span><span class="v wcs-mono">{{ fmtTokens(cacheWrite) }}</span></div>
      </template>
      <div class="donut-sep">会话</div>
      <div class="donut-row"><span class="k">累计上下文</span><span class="v wcs-mono">{{ fmtTokens(contextTokens) }}</span></div>
      <div v-if="window_" class="donut-row"><span class="k">窗口上限</span><span class="v wcs-mono">{{ fmtTokens(window_) }}</span></div>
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
  width: 248px;
  background: var(--wcs-specific-popover-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-menu);
  padding: 10px 12px;
  z-index: 140;
}
/* T11：dsh ContextMeter 头部（大百分比 + tabular-nums 绝对值） */
.donut-hero {
  display: flex;
  align-items: baseline;
  gap: 8px;
  margin-bottom: 4px;
}
.donut-big {
  font-size: var(--wcs-text-20);
  font-weight: 600;
  line-height: 1.1;
  color: var(--wcs-alias-fg);
  font-variant-numeric: tabular-nums;
}
.donut-big i {
  font-style: normal;
  font-size: var(--wcs-text-12);
  font-weight: 500;
  color: var(--wcs-alias-fg-dim);
  margin-left: 1px;
}
.donut-abs {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  font-variant-numeric: tabular-nums;
}
.donut-sep {
  margin: 8px 0 3px;
  padding-top: 6px;
  border-top: 1px solid var(--wcs-alias-line);
  font-size: var(--wcs-text-10);
  font-weight: 500;
  letter-spacing: 0.04em;
  color: var(--wcs-alias-fg-faint);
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
/* T11：本轮构成三段条 + 图例 */
.donut-bar {
  display: flex;
  height: 5px;
  border-radius: var(--wcs-specific-radius-btn);
  overflow: hidden;
  margin: 6px 0 4px;
  background: var(--wcs-alias-hover);
}
.donut-bar-seg {
  display: block;
  height: 100%;
  min-width: 2px;
}
.donut-legend {
  display: flex;
  flex-wrap: wrap;
  gap: 4px 10px;
  font-size: var(--wcs-text-10);
  color: var(--wcs-alias-fg-dim);
}
.donut-legend-item {
  display: inline-flex;
  align-items: center;
  gap: 4px;
}
.donut-legend-item i {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  display: inline-block;
}
</style>
