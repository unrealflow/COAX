<script setup lang="ts">
// D2：工具批组行（ChatACP batchConsecutive / cindy 动词聚合语义）——
// 连续同 toolKind 的 tool 记录（≥2）合并为单行摘要「kind × N」，点击展开
// 逐条 MessageRow。聚合状态：任一 running → running；否则任一 failed → failed；否则 done。
import { computed, ref } from 'vue';
import MessageRow from './MessageRow.vue';
import type { WorkerMessageRecord } from '../api/types';
import { toolKindClass } from '../util/format';

const props = defineProps<{
  records: WorkerMessageRecord[];
  /** 组内是否有流式记录（running）——影响聚合 sweep。 */
  streaming?: boolean;
}>();

const expanded = ref(false);
/** T1：批组 kind 语义色（取组首条 toolKind，与单条行同一套）。 */
const kindCls = computed(() => toolKindClass(props.records[0]?.toolKind));

function stateOf(rec: WorkerMessageRecord): 'running' | 'failed' | 'done' {
  const s = String(rec.status || '').toLowerCase();
  if (s === 'running' || s === 'in_progress' || s === 'pending') return 'running';
  if (s === 'failed' || s === 'error' || s === 'cancelled') return 'failed';
  return 'done';
}

const aggState = computed<'running' | 'failed' | 'done'>(() => {
  const states = props.records.map(stateOf);
  if (states.includes('running')) return 'running';
  if (states.includes('failed')) return 'failed';
  return 'done';
});

const failedCount = computed(() => props.records.filter((r) => stateOf(r) === 'failed').length);
const kind = computed(() => props.records[0]?.toolKind || 'tool');
const label = computed(() => props.records[0]?.label || kind.value);
const summaryText = computed(() => {
  const n = props.records.length;
  const tail = failedCount.value ? ` · ${failedCount.value} 失败` : '';
  return `${label.value} × ${n}${tail}`;
});
</script>

<template>
  <div class="tool-group wcs-kind" :class="kindCls" :data-state="aggState">
    <button type="button" class="tg-head tool-kind-line" :aria-expanded="expanded" @click="expanded = !expanded">
      <span class="tg-slot">
        <span v-if="aggState === 'running'" class="tg-sweep"><span class="tg-sweep-bar"></span></span>
        <span v-else class="tg-dot" :class="aggState"></span>
      </span>
      <span class="tg-kind wcs-badge tool-kind-badge">{{ kind }}</span>
      <span class="tg-summary">{{ summaryText }}</span>
      <span class="tg-status" :class="aggState">
        {{ aggState === 'running' ? '运行中' : aggState === 'failed' ? '部分失败' : '完成' }}
      </span>
      <svg class="tg-chev" :class="{ up: expanded }" width="10" height="10" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M4 6l4 4 4-4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
      </svg>
    </button>
    <div v-if="expanded" class="tg-body">
      <MessageRow
        v-for="(rec, i) in records"
        :key="rec.id"
        :record="rec"
        :streaming="streaming && i === records.length - 1"
      />
    </div>
  </div>
</template>

<style scoped>
/* 与单条 tool-row 同族：12px 容器 + 头行同密度；展开体左 rail 缩进 */
.tool-group {
  min-width: 0;
}
.tg-head {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 6px 10px;
  text-align: left;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-card);
  background: var(--wcs-specific-tool-bg);
  cursor: pointer;
  min-width: 0;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.tg-head:hover {
  border-color: var(--wcs-alias-line-strong);
}
.tg-head:focus-visible {
  outline: 2px solid var(--wcs-specific-focus-ring);
  outline-offset: 1px;
}
.tg-slot {
  width: 24px;
  flex: none;
  display: flex;
  align-items: center;
}
.tg-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--wcs-alias-fg-faint);
}
.tg-dot.done {
  background: var(--wcs-alias-ok);
}
.tg-dot.failed {
  background: var(--wcs-alias-err);
  box-shadow: 0 0 0 2px color-mix(in srgb, var(--wcs-alias-err) 25%, transparent);
}
.tg-sweep {
  width: 22px;
  height: 4px;
  border-radius: var(--wcs-specific-radius-btn);
  background: var(--wcs-alias-hover);
  overflow: hidden;
  position: relative;
}
.tg-sweep-bar {
  position: absolute;
  inset: 0;
  background: var(--wcs-specific-sweep);
  animation: tg-sweep 1.1s linear infinite;
}
@keyframes tg-sweep {
  0% {
    transform: translateX(-100%);
  }
  100% {
    transform: translateX(100%);
  }
}
.tg-summary {
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-13);
  color: var(--wcs-alias-fg);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.tg-status {
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.tg-status.done {
  color: var(--wcs-alias-ok);
}
.tg-status.failed {
  color: var(--wcs-alias-err);
}
.tg-chev {
  flex: none;
  color: var(--wcs-alias-fg-faint);
  transition: transform var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.tg-chev.up {
  transform: rotate(180deg);
}
/* T1：kind 徽章前景吃语义色 */
.tool-kind-badge {
  color: var(--wcs-kind-color, var(--wcs-alias-fg-muted));
}
/* 展开体：左 2px rail + 缩进（ChatACP 批组展开语义） */
.tg-body {
  display: flex;
  flex-direction: column;
  gap: 4px;
  margin: 4px 0 0 12px;
  padding-left: 10px;
  border-left: 2px solid var(--wcs-alias-line);
}
</style>
