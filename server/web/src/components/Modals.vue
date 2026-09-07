<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import WcsSelect from './WcsSelect.vue';
import type { WcsOption } from './WcsSelect.vue';
import type {
 ElicitationSchemaProperty,
 WorkflowStorage,
 WorkerDutyId,
} from '../api/types';
import {
 closeModal,
 createWorker,
 createWorkflow,
 effectiveWorkspaceId,
 findWorker,
 respondConfirm,
 respondElicitation,
 store,
} from '../stores/store';
import { vFocusTrap } from '../util/focusTrap';
import ModalsExtra from './ModalsExtra.vue';
import './Modals.styles.css';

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

const wfNewState = reactive({ name: '', storage: 'workspace' as WorkflowStorage, error: '' });
const wfNewOpen = computed(() => store.modal?.kind === 'wf-new');
watch(wfNewOpen, (open) => {
 if (open) {
  wfNewState.name = '';
  wfNewState.storage = 'workspace';
  wfNewState.error = '';
 }
});
const wfNewStorageOptions = computed<WcsOption[]>(() => [
 { value: 'workspace', label: '工作区（.wci/workflows）' },
 { value: 'global', label: '全局（~/.chatacp/workflows）' },
]);

async function submitWfNew(): Promise<void> {
 const name = wfNewState.name.trim();
 if (!name) return;
 try {
  await createWorkflow(name, wfNewState.storage);
  closeModal();
 } catch (e) {
  wfNewState.error = (e as Error).message || '创建失败';
 }
}

const confirmModalState = computed(() =>
 store.modal && store.modal.kind === 'confirm' ? store.modal : null,
);
const promptModalState = computed(() =>
 store.modal && store.modal.kind === 'prompt' ? store.modal : null,
);

const promptValue = ref('');
watch(promptModalState, (m) => {
 if (m) promptValue.value = m.value;
});

function submitPrompt(): void {
 const m = promptModalState.value;
 if (!m) return;
 const v = promptValue.value;
 closeModal();
 m.onOk(v);
}

const dirtyConfirm = computed(() => store.pending.confirms[0] || null);

function dirtyLabel(): string {
 const c = dirtyConfirm.value;
 return c ? findWorker(c.workerId)?.label || c.workerId : '';
}

const elicitation = computed(() => store.pending.elicitations[0] || null);
const eliValues = reactive<Record<string, unknown>>({});
const eliError = ref('');

const eliSubmitted = ref(false);

const eliFields = computed(() => {
 const schema = elicitation.value?.schema;
 if (!schema) return [];
 const props = schema.properties || {};
 const required = new Set(schema.required || []);
 return Object.entries(props).map(([key, p]) => {
  const prop: ElicitationSchemaProperty = p || {};
  let type = 'string';
  if (prop.enum?.length) type = 'enum';
  else if (prop.type === 'boolean') type = 'boolean';
  else if (prop.type === 'number' || prop.type === 'integer') type = 'number';
  return { key, prop, type, required: required.has(key) };
 });
});

watch(elicitation, (e) => {
 for (const k of Object.keys(eliValues)) delete eliValues[k];
 eliError.value = '';
 eliSubmitted.value = false;
 if (!e) return;
 const schema = e.schema;
 for (const f of Object.keys(schema?.properties || {})) {
  const p: ElicitationSchemaProperty = schema?.properties?.[f] || {};
  if (p.default !== undefined) eliValues[f] = p.default;
  else if (p.type === 'boolean') eliValues[f] = false;
  else if (p.type === 'number' || p.type === 'integer') eliValues[f] = 0;
  else if (p.enum?.length) eliValues[f] = p.enum[0];
  else eliValues[f] = '';
 }
});

function eliEnumOptions(p: ElicitationSchemaProperty): WcsOption[] {
 return (p.enum || []).map((v) => ({ value: String(v), label: String(v) }));
}

async function submitElicitation(): Promise<void> {
 const e = elicitation.value;
 if (!e) return;
 for (const f of eliFields.value) {
  if (f.required) {
   const v = eliValues[f.key];
   if (v === '' || v === undefined || v === null) {
    eliError.value = `请填写必填项：${f.prop.title || f.key}`;
    return;
   }
  }
 }
 const ok = await respondElicitation(e.requestId, { values: { ...eliValues } });
 if (ok) {
  eliSubmitted.value = true;
  eliError.value = '';
 } else {
  eliError.value = '提交失败，请重试';
 }
}

function openEliUrl(): void {
 const url = elicitation.value?.url;
 if (url) window.open(url, '_blank', 'noopener');
}

</script>

<template>


<div v-if="confirmModalState" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
<div class="wcs-modal-card">
<h3>{{ confirmModalState.title }}</h3>
<p class="wcs-modal-desc" :class="{ danger: confirmModalState.danger }">{{ confirmModalState.message }}</p>
<div class="wcs-modal-actions">
<button type="button" class="wcs-btn" @click="closeModal">取消</button>
<button
type="button"
class="wcs-btn"
:class="confirmModalState.danger ? 'danger' : 'primary'"
@click="confirmModalState.onOk(); closeModal()"
>
{{ confirmModalState.confirmText || '确定' }}
</button>
</div>
</div>
</div>

<div v-else-if="promptModalState" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
<div class="wcs-modal-card wide">
<h3>{{ promptModalState.title }}</h3>
<label class="wcs-field">
<span v-if="promptModalState.label">{{ promptModalState.label }}</span>
<input
v-model="promptValue"
type="text"
:placeholder="promptModalState.placeholder || ''"
autofocus
@keydown.enter.prevent="submitPrompt"
/>
</label>
<div class="wcs-modal-actions">
<button type="button" class="wcs-btn" @click="closeModal">取消</button>
<button type="button" class="wcs-btn primary" @click="submitPrompt">确定</button>
</div>
</div>
</div>

<div v-else-if="createOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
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

<div v-else-if="wfNewOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
<div class="wcs-modal-card wide">
<h3>新建工作流</h3>
<label class="wcs-field">
<span>名称</span>
<input
v-model="wfNewState.name"
type="text"
placeholder="例如 my-workflow"
autofocus
@keydown.enter.prevent="submitWfNew"
/>
</label>
<label class="wcs-field">
<span>保存位置</span>
<WcsSelect v-model="wfNewState.storage" :options="wfNewStorageOptions" block />
</label>
<p v-if="wfNewState.error" class="wcs-field-danger">{{ wfNewState.error }}</p>
<div class="wcs-modal-actions">
<button type="button" class="wcs-btn" @click="closeModal">取消</button>
<button type="button" class="wcs-btn primary" @click="submitWfNew">创建</button>
</div>
</div>
</div>

<div v-if="dirtyConfirm" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask">
<div class="wcs-modal-card">
<h3>脏文件写入确认</h3>
<p class="wcs-modal-desc">
Worker「{{ dirtyLabel() }}」想要写入一个在主会话中存在未保存更改的文件。批准可能覆盖你未保存的编辑。
</p>
<p class="dirty-path wcs-mono">{{ dirtyConfirm.path }}</p>
<div class="wcs-modal-actions">
<button type="button" class="wcs-btn danger" @click="respondConfirm(dirtyConfirm.requestId, false)">拒绝</button>
<button type="button" class="wcs-btn primary" @click="respondConfirm(dirtyConfirm.requestId, true)">批准写入</button>
</div>
</div>
</div>

<div v-if="elicitation" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask">
<div class="wcs-modal-card wide">
<h3>Agent 请求输入</h3>
<p v-if="elicitation.message" class="wcs-modal-desc eli-message">{{ elicitation.message }}</p>

<template v-if="elicitation.mode === 'form'">
<label v-for="f in eliFields" :key="f.key" class="wcs-field">
<span>{{ f.prop.title || f.key }}{{ f.required ? ' *' : '' }}<template v-if="f.prop.description"> — {{ f.prop.description }}</template></span>
<WcsSelect
v-if="f.type === 'enum'"
:model-value="String(eliValues[f.key] ?? '')"
:options="eliEnumOptions(f.prop)"
block
@update:model-value="eliValues[f.key] = $event"
/>
<input
v-else-if="f.type === 'number'"
v-model="eliValues[f.key]"
type="number"
:min="f.prop.minimum"
:max="f.prop.maximum"
/>
<WcsSelect
v-else-if="f.type === 'boolean'"
:model-value="eliValues[f.key] ? 'yes' : 'no'"
:options="[{ value: 'yes', label: '是' }, { value: 'no', label: '否' }]"
block
@update:model-value="eliValues[f.key] = $event === 'yes'"
/>
<input v-else v-model="eliValues[f.key]" type="text" />
</label>
<p v-if="!eliFields.length && !eliError" class="wcs-field-hint">（该请求未携带可填写字段）</p>
<p v-if="eliError" class="wcs-field-danger">{{ eliError }}</p>

<p v-if="eliSubmitted" class="eli-submitted">
<span class="wcs-dot running"></span> 已提交，等待 agent 继续…
</p>
<div v-if="!eliSubmitted" class="wcs-modal-actions">
<button type="button" class="wcs-btn" @click="respondElicitation(elicitation.requestId, { cancelled: true })">取消</button>
<button type="button" class="wcs-btn primary" @click="submitElicitation">{{ eliError && eliError.startsWith('提交失败') ? '重试' : '提交' }}</button>
</div>
</template>

<template v-else>
<p class="eli-url wcs-mono">{{ elicitation.url || '' }}</p>
<div class="wcs-modal-actions">
<button type="button" class="wcs-btn" @click="respondElicitation(elicitation.requestId, { cancelled: true })">取消请求</button>
<button type="button" class="wcs-btn primary" @click="openEliUrl">在新标签页打开</button>
</div>
</template>
</div>
</div>

<ModalsExtra />
</template>
