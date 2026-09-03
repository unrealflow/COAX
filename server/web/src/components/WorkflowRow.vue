<script setup lang="ts">
// Workflow 单活动项行：storage 徽章 / dirty 点 / run 徽章。
import { computed } from 'vue';
import type { WorkflowListItem } from '../api/types';
import { statusBadgeClass, wfStatusText } from '../util/format';
import { selectWorkflow, store } from '../stores/store';

const props = defineProps<{ wf: WorkflowListItem }>();

const storageBadge = computed(() => {
  if (props.wf.storage === 'workspace') return '工作区';
  if (props.wf.storage === 'global') return '全局';
  if (props.wf.scriptFile) return '';
  return '内置';
});
const runStatus = computed(() => props.wf.run?.status || props.wf.runStatus || '');
</script>

<template>
  <button
    type="button"
    class="wf-row"
    :class="{ active: wf.workflowId === store.selectedWorkflowId }"
    :title="`${wf.name}${wf.description ? ' — ' + wf.description : ''}`"
    @click="selectWorkflow(wf.workflowId)"
  >
    <span class="wf-name">{{ wf.name }}</span>
    <span v-if="storageBadge" class="wcs-badge wf-storage">{{ storageBadge }}</span>
    <span v-if="wf.dirty" class="wf-dirty-dot" title="未刷盘">•</span>
    <span
      v-if="runStatus"
      class="wcs-badge"
      :class="statusBadgeClass(runStatus)"
      :data-state="runStatus"
    >{{ wfStatusText(runStatus) }}</span>
  </button>
</template>

<style scoped>
.wf-row {
  display: flex;
  align-items: center;
  gap: 6px;
  width: calc(100% - 8px);
  margin: 1px 4px;
  padding: 6px 10px;
  /* inner 档：列表行高亮 8px */
  border-radius: var(--wcs-specific-radius-control);
  text-align: left;
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.wf-row:hover {
  background: var(--wcs-specific-row-hover);
}
.wf-row.active {
  background: var(--wcs-alias-chip);
}
.wf-name {
  font-size: var(--wcs-text-13);
  color: var(--wcs-alias-fg);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  min-width: 0;
}
.wf-dirty-dot {
  color: var(--wcs-alias-run);
  flex: none;
}
</style>
