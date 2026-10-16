<script setup lang="ts">
// D2：工具批组行（ChatACP batchConsecutive / cindy 动词聚合语义）——
// 连续同 toolKind 的 tool 记录（≥2）合并为单行摘要「kind × N」，点击展开
// 逐条 MessageRow。聚合状态：任一 running → running；否则任一 failed → failed；否则 done。
import { computed, ref, type Component } from 'vue';
import MessageRow from './MessageRow.vue';
import type { WorkerMessageRecord } from '../api/types';
import { toolKindClass } from '../util/format';
import { CircleCheck, ChevronRight, CircleX, Layers, LoaderCircle } from '@lucide/vue';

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

/** 聚合状态图标（ChatACP ToolStatus：running 旋转弧 / failed ✗ / done ✓）。 */
const aggStatusComp = computed<Component | null>(() => {
  if (aggState.value === 'running') return LoaderCircle;
  if (aggState.value === 'failed') return CircleX;
  return CircleCheck;
});
const aggStatusCls = computed(() =>
  aggState.value === 'running' ? 'run' : aggState.value === 'failed' ? 'err' : 'ok',
);

const failedCount = computed(() => props.records.filter((r) => stateOf(r) === 'failed').length);
const kind = computed(() => props.records[0]?.toolKind || 'tool');
/** kind 动词聚合（ChatACP batchLabel / 混合查看族对齐）：查看族 → 查看 N 个文件，
 *  execute → 执行 N 条命令，其余 `首条 label × N`。查看族计数只数 read。 */
const summaryText = computed(() => {
  const n = props.records.length;
  const k = kind.value.toLowerCase();
  const tail = failedCount.value ? ` · ${failedCount.value} 失败` : '';
  if (/^(read|list|ls|glob|stat|search|grep|fetch|web|webfetch|websearch|query)$/.test(k) ||
      props.records.some((r) => /^(read|list|ls|glob|stat|search|grep|fetch|web|webfetch|websearch|query)$/i.test(String(r.toolKind || '')))) {
    const reads = props.records.filter((r) => /^read$/i.test(String(r.toolKind || ''))).length;
    return `查看 ${reads > 0 ? reads : n} 个文件${tail}`;
  }
  if (/^(exec|execute|bash|sh|shell|terminal|run|command|build|test)$/.test(k)) {
    return `执行 ${n} 条命令${tail}`;
  }
  const label = props.records[0]?.label || kind.value;
  return `${label} × ${n}${tail}`;
});
</script>

<template>
  <div
    class="tool-group tool-row wcs-kind spine-row tool-row--batch"
    :class="[kindCls, { 'is-open': expanded }]"
    :data-kind="records[0]?.toolKind || 'tool'"
    :data-status="aggState"
  >
    <div class="spine-gut">
      <span class="spine-bead">
        <Layers :size="11" :stroke-width="1.9" aria-hidden="true" />
      </span>
    </div>
    <div class="spine-main">
      <button type="button" class="tg-head tool-summary" :aria-expanded="expanded" @click="expanded = !expanded">
        <span class="tool-label tg-summary">{{ summaryText }}</span>
        <span class="tool-chevron chev"><ChevronRight :size="11" :stroke-width="2.2" /></span>
      </button>
      <div v-if="expanded" class="tg-body tool-batch-list">
        <MessageRow
          v-for="(rec, i) in records"
          :key="rec.id"
          :record="rec"
          :streaming="streaming && i === records.length - 1"
        />
      </div>
    </div>
    <div class="spine-status">
      <span class="tool-status" :class="aggStatusCls">
        <component :is="aggStatusComp" v-if="aggStatusComp" :size="12" :stroke-width="2.1" class="tool-status-spin" />
      </span>
    </div>
  </div>
</template>

<style scoped>
/* ChatACP .tool-row--batch 复刻：卡体/头行样式走全局 .tool-row 族（含 weight 600
   摘要），此处只留批组特有项；内嵌行去边框规则在 MessageRow.styles.css 全局段。 */
.tool-group {
  min-width: 0;
}
.tg-summary {
  font-weight: 600;
}
.tg-head:focus-visible {
  outline: 2px solid var(--wcs-specific-focus-ring);
  outline-offset: -2px;
}
</style>
