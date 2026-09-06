<script setup lang="ts">
import { computed, reactive, watch } from 'vue';
import WcsSelect from './WcsSelect.vue';
import type { WcsOption } from './WcsSelect.vue';
import type { WorkerDutyId } from '../api/types';
import {
  closeModal,
  createWorker,
  effectiveWorkspaceId,
  store,
} from '../stores/store';
import { vFocusTrap } from '../util/focusTrap';

// ── create worker ─────────────────────────────────────────────────────

const createState = reactive({
  workspaceId: '',
  agentName: '',
  duty: '' as WorkerDutyId | '',
  label: '',
  forceNew: false,
  modelId: '',
  error: '',
});

const createModalState = computed(() =>
  store.modal && store.modal.kind === 'create' ? store.modal : null,
);
const createOpen = computed(() => !!createModalState.value);
const createAsHub = computed(() => !!createModalState.value?.hub);

watch(createOpen, (open) => {
  if (open) {
    createState.workspaceId = effectiveWorkspaceId() ?? '';
    createState.agentName = store.agentNames[0]?.name ?? '';
    createState.duty =
      (store.duties.find((d) => d.isDefault)?.id as WorkerDutyId) ||
      (store.defaultDuty as WorkerDutyId) ||
      'designer';
    createState.label = '';
    createState.forceNew = false;
    createState.modelId = '';
    createState.error = '';
  }
});

const agentOptions = computed<WcsOption[]>(() =>
  store.agentNames.map((a) => ({
    value: a.name,
    label: a.displayName ? `${a.displayName} (${a.name})` : a.name,
  })),
);

/** 可注册的工作区下拉（新建 Worker / 拉起 Hub 时选择目标工作区）。 */
const workspaceOptions = computed<WcsOption[]>(() =>
  store.workspaces.map((w) => ({
    value: w.workspaceId,
    label: w.name || w.workspacePath,
    title: w.workspacePath,
  })),
);

interface DutySeg {
  id: WorkerDutyId;
  short: string;
  label: string;
  summary: string;
}

/** duty 三段 pill tab（Des / Dev / Rev；合并职责等扩展 duty 追加段）。 */
const dutySegments = computed<DutySeg[]>(() => {
  const base = store.duties.length
    ? store.duties
    : [
        { id: 'designer', label: 'designer', labelZh: '设计师', canWrite: false, summary: '方案/设计/规划', isDefault: true },
        { id: 'developer', label: 'developer', labelZh: '开发者', canWrite: true, summary: '实现改代码', isDefault: false },
        { id: 'reviewer', label: 'reviewer', labelZh: '审查者', canWrite: false, summary: '审查反馈', isDefault: false },
      ];
  const shorts: Record<string, string> = {
    designer: '设计',
    developer: '开发',
    reviewer: '审查',
    'designer+reviewer': '设+审',
  };
  return base.map((d) => ({
    id: d.id as WorkerDutyId,
    short: shorts[d.id] || d.labelZh || d.label,
    label: `${d.labelZh || d.label}（${d.id}）`,
    summary: `${d.summary || ''}${d.canWrite ? ' · 可写' : ' · 只读'}`,
  }));
});

const dutyHint = computed(() => {
  const id = createState.duty;
  const seg = dutySegments.value.find((s) => s.id === id);
  if (!seg) return '';
  return seg.summary + (id === 'developer' ? ' · 全局最多 1 个' : ' · 同职责默认复用');
});

const createWorkspace = computed(() => createState.workspaceId);

/** 模型选项：来自同工作区已拉起 hub/worker 的 availableModels（模型为运行时能力）。 */
const createModelOptions = computed<WcsOption[]>(() => {
  const wid = createState.workspaceId;
  if (!wid) return [];
  const w = store.workers.find(
    (x) => x.workspaceId === wid && (x.role === 'hub' || x.availableModels?.length),
  );
  return (w?.availableModels ?? []).map((m) => ({
    value: m.modelId,
    label: m.name || m.modelId,
    title: m.modelId,
  }));
});

async function submitCreate(): Promise<void> {
  if (!createWorkspace.value) {
    createState.error = '无已注册工作区（请先在侧栏「＋」添加工作区）';
    return;
  }
  if (!createState.agentName) {
    createState.error = '请选择 Agent';
    return;
  }
  try {
    await createWorker({
      workspaceId: createWorkspace.value,
      agentName: createState.agentName,
      duty: (createState.duty || 'designer') as WorkerDutyId,
      label: createState.label.trim() || undefined,
      forceNew: createState.forceNew,
      ...(createState.modelId ? { modelId: createState.modelId } : {}),
      role: createAsHub.value ? 'hub' : 'worker',
    });
    closeModal();
  } catch (e) {
    createState.error = (e as Error).message || '创建失败';
  }
}
</script>

<template>
  <!-- 新建 / 复用 Worker（460；duty 三段 pill tab） -->
  <div v-if="createOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card wide">
      <h3 v-if="createAsHub">拉起 Hub</h3>
      <h3 v-else>新建 Worker</h3>
      <p class="wcs-modal-desc">
        {{ createAsHub
          ? 'Hub 是托管 Primary 会话：与它对话，由它自主派活 / 编排。'
          : '同职责默认复用已有 Worker，不重复创建。' }}
      </p>
      <label class="wcs-field">
        <span>工作区</span>
        <WcsSelect v-model="createState.workspaceId" :options="workspaceOptions" block placeholder="无可用工作区" />
      </label>
      <label class="wcs-field">
        <span>Agent</span>
        <WcsSelect v-model="createState.agentName" :options="agentOptions" block />
      </label>
      <label v-if="createModelOptions.length" class="wcs-field">
        <span>模型</span>
        <WcsSelect v-model="createState.modelId" :options="createModelOptions" block placeholder="默认模型" />
        <p class="wcs-field-hint">模型为运行时能力；也可创建后在聊天页顶部切换。</p>
      </label>
      <div v-if="!createAsHub" class="wcs-field duty-field">
        <span>职责</span>
        <div class="duty-segs">
          <button
            v-for="seg in dutySegments"
            :key="seg.id"
            type="button"
            class="duty-seg"
            :class="{ active: createState.duty === seg.id }"
            :title="`${seg.label} · ${seg.summary}`"
            @click="createState.duty = seg.id"
          >
            {{ seg.short }}
          </button>
        </div>
        <p class="wcs-field-hint">{{ dutyHint }}</p>
      </div>
      <label class="wcs-field">
        <span>标签（可选）</span>
        <input v-model="createState.label" type="text" :placeholder="createAsHub ? '例如 主控' : '例如 plan-a'" @keydown.enter.prevent="submitCreate" />
      </label>
      <label v-if="!createAsHub" class="wcs-chk wcs-field">
        <input v-model="createState.forceNew" type="checkbox" />
        <span>强制新建（忽略复用）</span>
      </label>
      <p v-if="createState.error" class="wcs-field-danger">{{ createState.error }}</p>
      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn" @click="closeModal">取消</button>
        <button type="button" class="wcs-btn primary" @click="submitCreate">{{ createAsHub ? '拉起' : '创建' }}</button>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* checkbox 行内布局（覆盖 .wcs-field 的块级 label 样式） */
.wcs-chk.wcs-field {
  display: flex;
  align-items: center;
}
.wcs-chk.wcs-field > span {
  margin-bottom: 0;
}

/* ── duty 三段 pill tab ── */
.duty-field > span {
  display: block;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  margin-bottom: 6px;
}
.duty-segs {
  display: inline-flex;
  padding: 3px;
  gap: 2px;
  background: var(--wcs-alias-chip);
  border-radius: var(--wcs-specific-radius-btn);
}
.duty-seg {
  height: 28px;
  padding: 0 16px;
  border-radius: var(--wcs-specific-radius-btn);
  font-size: var(--wcs-text-12);
  font-weight: 500;
  color: var(--wcs-alias-fg-muted);
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.duty-seg:hover {
  color: var(--wcs-alias-fg);
}
.duty-seg.active {
  background: var(--wcs-specific-btn-primary-bg);
  color: var(--wcs-specific-btn-primary-fg);
}
</style>
