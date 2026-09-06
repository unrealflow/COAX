<script setup lang="ts">
// 弹窗集合（dsh Settings 成熟度：确认 400 / 表单 460 / 主题 560；标题 16/500）：
// create（duty 三段 pill tab）、新建 workflow、confirm / prompt、dirty-file 确认、
// elicitation（form schema / url）、主题（平涂预览 + 壁纸缩略）、工作区管理。
import { computed, onUnmounted, reactive, ref, watch } from 'vue';
import WcsSelect from './WcsSelect.vue';
import type { WcsOption } from './WcsSelect.vue';
import { isRpcError, rpc } from '../api/rpc';
import type {
  DirListEntry,
  DirListResult,
  ElicitationSchemaProperty,
  ServerConfigInfo,
  WorkflowStorage,
  WorkerDutyId,
} from '../api/types';
import {
  boot,
  closeModal,
  createWorker,
  createWorkflow,
  disposeConnection,
  effectiveWorkspaceId,
  findWorker,
  registerWorkspace,
  respondConfirm,
  respondElicitation,
  store,
  toast,
  toastError,
  unregisterWorkspace,
} from '../stores/store';
import {
  applyDensity,
  applyTheme,
  applyThemePack,
  clearThemePack,
  getCurrentPackId,
  getDensity,
  getTheme,
  listThemePacks,
  type ThemeDensity,
  type ThemePackMeta,
} from '../stores/theme';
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

// ── 新建 workflow ─────────────────────────────────────────────────────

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

// ── confirm / prompt ──────────────────────────────────────────────────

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

// ── dirty-file confirm（pending 队列，处理完一个自动显示下一个）────────

const dirtyConfirm = computed(() => store.pending.confirms[0] || null);

function dirtyLabel(): string {
  const c = dirtyConfirm.value;
  return c ? findWorker(c.workerId)?.label || c.workerId : '';
}

// ── elicitation ───────────────────────────────────────────────────────

const elicitation = computed(() => store.pending.elicitations[0] || null);
const eliValues = reactive<Record<string, unknown>>({});
const eliError = ref('');
/** B11：已提交（等 agent 继续；请求 resolved 后弹窗自动关）。 */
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
  // B11：提交后显示「已提交，等待 agent 继续…」（请求 resolved 后弹窗自动关闭）
  if (ok) eliSubmitted.value = true;
}

function openEliUrl(): void {
  const url = elicitation.value?.url;
  if (url) window.open(url, '_blank', 'noopener');
}

// ── 主题包（~/.chatacp/theme-packs，Codex-Dream-Skin 包格式）──────────

const themeOpen = computed(() => store.modal?.kind === 'theme');
const packs = ref<ThemePackMeta[]>([]);
const packLoading = ref(false);
const packError = ref('');
const activePack = ref<string | null>(null);
/** C5：密度档位（comfortable / standard / compact）。 */
const density = ref<ThemeDensity>(getDensity());
const DENSITIES: Array<{ id: ThemeDensity; label: string; desc: string }> = [
  { id: 'comfortable', label: '舒适', desc: '宽松间距' },
  { id: 'standard', label: '标准', desc: '默认' },
  { id: 'compact', label: '紧凑', desc: '高信息密度' },
];

function pickDensity(d: ThemeDensity): void {
  density.value = d;
  applyDensity(d);
}

watch(themeOpen, (open) => {
  if (!open) return;
  packError.value = '';
  activePack.value = getCurrentPackId();
  void loadPacks();
});

async function loadPacks(): Promise<void> {
  packLoading.value = true;
  try {
    packs.value = await listThemePacks();
  } catch (e) {
    packError.value = (e as Error).message || '读取主题包目录失败';
  } finally {
    packLoading.value = false;
  }
}

/** 回到基础 dark/light（并卸载主题包）。 */
async function pickBase(t: 'dark' | 'light'): Promise<void> {
  clearThemePack();
  applyTheme(t);
  activePack.value = null;
}

async function pickPack(id: string): Promise<void> {
  packError.value = '';
  try {
    await applyThemePack(id);
    activePack.value = id;
  } catch (e) {
    packError.value = (e as Error).message || '应用主题包失败';
  }
}

// ── 工作区自管理（primary hub）────────────────────────────────────────

const wsOpen = computed(() => store.modal?.kind === 'ws-add');
const wsState = reactive({ path: '', name: '', persistent: true, error: '', busy: false });
const wsPicker = reactive({
  open: false,
  busy: false,
  path: '',
  parent: null as string | null,
  isRoots: false,
  entries: [] as DirListEntry[],
  selected: '',
  error: '',
});
const pickerCanConfirm = computed(
  () => !!(wsPicker.selected || (!wsPicker.isRoots && wsPicker.path)),
);

watch(wsOpen, (open) => {
  if (!open) {
    wsPicker.open = false;
    return;
  }
  wsState.path = '';
  wsState.name = '';
  wsState.persistent = true;
  wsState.error = '';
  wsState.busy = false;
});

function folderNameFromPath(p: string): string {
  const t = p.replace(/[\\/]+$/, '');
  const i = Math.max(t.lastIndexOf('\\'), t.lastIndexOf('/'));
  return (i >= 0 ? t.slice(i + 1) : t) || t;
}

async function loadPicker(path?: string): Promise<void> {
  wsPicker.busy = true;
  wsPicker.error = '';
  wsPicker.selected = '';
  try {
    const res = await rpc<DirListResult>('fs.list_dir', path ? { path } : {});
    wsPicker.path = res.path ?? '';
    wsPicker.parent = res.parent ?? null;
    wsPicker.isRoots = !!res.isRoots;
    wsPicker.entries = res.entries ?? [];
  } catch (e) {
    if (path && isRpcError(e, 'NOT_FOUND')) {
      await loadPicker(undefined);
      return;
    }
    wsPicker.error = (e as Error).message || '无法列出目录';
    wsPicker.entries = [];
  } finally {
    wsPicker.busy = false;
  }
}

async function browseWs(): Promise<void> {
  wsPicker.open = true;
  const start = wsState.path.trim();
  await loadPicker(start || undefined);
}

function closePicker(): void {
  wsPicker.open = false;
}

function onWsMask(): void {
  if (wsPicker.open) return;
  closeModal();
}

// FE-24：全局 Escape（App 派发）由本组件守卫关闭——ws-picker 打开时先关 picker，
// 不再把父弹窗一并关掉；其余弹窗走统一 closeModal。
function onGlobalModalClose(): void {
  if (!store.modal) return;
  if (wsPicker.open) {
    wsPicker.open = false;
    return;
  }
  closeModal();
}
window.addEventListener('coax:modal-close', onGlobalModalClose);
onUnmounted(() => window.removeEventListener('coax:modal-close', onGlobalModalClose));

async function pickerUp(): Promise<void> {
  if (wsPicker.isRoots || wsPicker.busy) return;
  if (wsPicker.parent) await loadPicker(wsPicker.parent);
  else await loadPicker(undefined);
}

async function pickerEnter(entry: DirListEntry): Promise<void> {
  if (wsPicker.busy) return;
  await loadPicker(entry.path);
}

function pickerSelectRow(entry: DirListEntry): void {
  wsPicker.selected = entry.path;
}

function confirmPicker(): void {
  const p = wsPicker.selected || (!wsPicker.isRoots ? wsPicker.path : '');
  if (!p) {
    wsPicker.error = '请选择一个文件夹';
    return;
  }
  const prevName = folderNameFromPath(wsState.path);
  const nextName = folderNameFromPath(p);
  wsState.path = p;
  if (!wsState.name.trim() || wsState.name.trim() === prevName) {
    if (nextName) wsState.name = nextName;
  }
  closePicker();
}

async function submitWs(): Promise<void> {
  const p = wsState.path.trim();
  if (!p) {
    wsState.error = '请输入工作区绝对路径';
    return;
  }
  wsState.busy = true;
  wsState.error = '';
  try {
    await registerWorkspace(p, wsState.name || undefined, wsState.persistent);
    closeModal();
  } catch (e) {
    wsState.error = (e as Error).message || '注册失败';
  } finally {
    wsState.busy = false;
  }
}

async function removeWs(workspaceId: string): Promise<void> {
  try {
    await unregisterWorkspace(workspaceId);
  } catch (e) {
    wsState.error = (e as Error).message || '移除失败';
  }
}

// ── B15：设置弹窗（常规 / Server 只读 / 关于）────────────────────────

const settingsOpen = computed(() => store.modal?.kind === 'settings');
const serverConfig = ref<ServerConfigInfo | null>(null);
const configLoading = ref(false);
const configError = ref('');

watch(settingsOpen, (open) => {
  if (!open) return;
  serverConfig.value = null;
  configError.value = '';
  configLoading.value = true;
  rpc<ServerConfigInfo>('server.config')
    .then((c) => {
      serverConfig.value = c;
    })
    .catch((e) => {
      configError.value = (e as Error).message || '读取 server 配置失败';
    })
    .finally(() => {
      configLoading.value = false;
    });
});

const connText = computed(() =>
  store.connection === 'connected' ? '已连接'
    : store.connection === 'reconnecting' ? '重连中…'
    : '连接中…',
);
const connKind = computed(() =>
  store.connection === 'connected' ? 'ok' : store.connection === 'reconnecting' ? 'warn' : 'info',
);
// `location` 不在 Vue 模板全局白名单，须在 script 内取一次再进模板。
const hostName = window.location.host;

function openThemeFromSettings(): void {
  closeModal();
  store.modal = { kind: 'theme' };
}

async function copyConfigDir(dir: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(dir + '\\config.json');
  } catch {
    /* 剪贴板不可用时静默 */
  }
}

async function copyRuntimeJson(path: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(path);
  } catch {
    /* 剪贴板不可用时静默 */
  }
}

// B15 复核：常规区「重新连接」——重建 SSE 事件流（dispose + boot，与 gate 重载同构）。
const reconnecting = ref(false);
async function onReconnect(): Promise<void> {
  if (reconnecting.value) return;
  reconnecting.value = true;
  try {
    store.bootFailed = false;
    store.booted = false;
    disposeConnection();
    boot();
    toast('已重新连接', 'ok');
  } catch (e) {
    toastError(e, '重新连接失败');
  } finally {
    reconnecting.value = false;
  }
}
</script>

<template>
  <!-- 通用 confirm（400） -->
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

  <!-- 通用 prompt（460） -->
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

  <!-- 新建 / 复用 Worker（460；duty 三段 pill tab） -->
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

  <!-- 新建 workflow（460） -->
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

  <!-- 主题（560：基础平涂预览 + 包壁纸缩略） -->
  <div v-else-if="themeOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card xwide">
      <h3>主题</h3>
      <div class="theme-base-row">
        <button
          type="button"
          class="theme-opt"
          :class="{ active: !activePack && getTheme() === 'dark' }"
          @click="pickBase('dark')"
        >
          <span class="theme-swatch">
            <i class="sw sw-1" style="background: #1f1f1e"></i>
            <i class="sw sw-2" style="background: #2c2c2a"></i>
            <i class="sw sw-3" style="background: #417cdd"></i>
          </span>
          <span class="theme-opt-name">深色</span>
        </button>
        <button
          type="button"
          class="theme-opt"
          :class="{ active: !activePack && getTheme() === 'light' }"
          @click="pickBase('light')"
        >
          <span class="theme-swatch">
            <i class="sw sw-1" style="background: #f8f8f6"></i>
            <i class="sw sw-2" style="background: #ffffff"></i>
            <i class="sw sw-3" style="background: #417cdd"></i>
          </span>
          <span class="theme-opt-name">浅色</span>
        </button>
        <span class="spacer"></span>
        <button
          v-if="activePack"
          type="button"
          class="wcs-btn sm"
          title="卸载主题包，回到基础主题"
          @click="pickBase(getTheme())"
        >
          恢复默认
        </button>
      </div>
      <!-- C5：密度档位 -->
      <div class="theme-density-row">
        <span class="density-label">密度</span>
        <button
          v-for="d in DENSITIES"
          :key="d.id"
          type="button"
          class="density-opt"
          :class="{ active: density === d.id }"
          :title="d.desc"
          @click="pickDensity(d.id)"
        >{{ d.label }}</button>
      </div>
      <p class="wcs-field-hint">
        主题包目录：<code>~/.chatacp/theme-packs</code>（放入即用，可带壁纸 / 玻璃）
      </p>
      <div v-if="packLoading" class="wcs-empty">读取中…</div>
      <div v-else-if="packError" class="wcs-field-danger">{{ packError }}</div>
      <div v-else-if="!packs.length" class="wcs-empty">
        目录内暂无主题包<br />
        <span class="dim">将 theme.json + theme.css（+ 背景图）放入上述目录即可</span>
      </div>
      <div v-else class="theme-pack-list">
        <button
          v-for="p in packs"
          :key="p.id"
          type="button"
          class="theme-pack-item"
          :class="{ active: activePack === p.id }"
          :title="`${p.id} · ${p.appearance}`"
          @click="pickPack(p.id)"
        >
          <span class="tp-thumb">
            <img v-if="p.image" :src="p.image" alt="" loading="lazy" />
          </span>
          <span class="tp-main">
            <span class="tp-name">{{ p.name }}</span>
            <span class="tp-meta">{{ p.appearance }}{{ p.hasImage ? ' · 壁纸' : ' · 平涂' }}</span>
          </span>
          <svg
            class="tp-check"
            :class="{ show: activePack === p.id }"
            width="14"
            height="14"
            viewBox="0 0 16 16"
            fill="none"
            aria-hidden="true"
          >
            <path d="M3.5 8.5l3 3 6-6.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </button>
      </div>
    </div>
  </div>

  <!-- 工作区管理（460） -->
  <template v-else-if="wsOpen">
  <div v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="onWsMask">
    <div class="wcs-modal-card wide">
      <h3>添加 / 管理工作区</h3>
      <label class="wcs-field">
        <span>工作区路径（绝对路径）</span>
        <div class="ws-path-row">
          <input
            v-model="wsState.path"
            type="text"
            placeholder="D:\projects\my-app"
            autofocus
            @keydown.enter.prevent="submitWs"
          />
          <button
            type="button"
            class="wcs-btn"
            title="打开文件夹选择窗口"
            @click="browseWs"
          >浏览…</button>
        </div>
      </label>
      <label class="wcs-field">
        <span>显示名（可选）</span>
        <input v-model="wsState.name" type="text" placeholder="例如 主项目" />
      </label>
      <label class="wcs-chk wcs-field">
        <input v-model="wsState.persistent" type="checkbox" />
        <span>常驻（写入 workspaces.json，重启 server 仍在）</span>
      </label>
      <p v-if="wsState.error" class="wcs-field-danger">{{ wsState.error }}</p>
      <div v-if="store.workspaces.length" class="ws-list">
        <div v-for="w in store.workspaces" :key="w.workspaceId" class="ws-item">
          <span class="ws-item-main" :title="w.workspacePath">
            {{ w.name || w.workspacePath }}
            <span class="dim">{{ w.workspaceId }}</span>
          </span>
          <button
            type="button"
            class="wcs-btn danger sm"
            title="移除工作区（不影响磁盘目录）"
            @click="removeWs(w.workspaceId)"
          >
            移除
          </button>
        </div>
      </div>
      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn" @click="closeModal">关闭</button>
        <button type="button" class="wcs-btn primary" :disabled="wsState.busy" @click="submitWs">
          {{ wsState.busy ? '注册中…' : '添加' }}
        </button>
      </div>
    </div>
  </div>
  <div
    v-if="wsPicker.open"
    v-focus-trap
    role="dialog"
    aria-modal="true"
    aria-label="选择工作区文件夹"
    class="wcs-modal-mask ws-picker-mask"
    @mousedown.self="closePicker"
  >
    <div class="wcs-modal-card wide ws-picker-card">
      <h3>选择工作区文件夹</h3>
      <div class="ws-picker-toolbar">
        <button
          type="button"
          class="wcs-btn sm"
          title="上一级"
          :disabled="wsPicker.isRoots || wsPicker.busy"
          @click="pickerUp"
        >上一级</button>
        <div class="ws-picker-cwd" :title="wsPicker.path || '此电脑'">{{ wsPicker.path || '此电脑' }}</div>
      </div>
      <div class="ws-picker-list" role="listbox" aria-label="文件夹列表">
        <div v-if="wsPicker.busy" class="wcs-empty">读取中…</div>
        <div v-else-if="!wsPicker.entries.length" class="wcs-empty">（空目录）</div>
        <button
          v-for="e in wsPicker.entries"
          :key="e.path"
          type="button"
          class="ws-picker-row"
          :class="{ active: wsPicker.selected === e.path }"
          role="option"
          :aria-selected="wsPicker.selected === e.path"
          @click="pickerSelectRow(e)"
          @dblclick.prevent="pickerEnter(e)"
        >
          <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M2 3.5h4.2l1.1 1.3H14v7.7H2V3.5z" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" />
          </svg>
          <span class="ws-picker-name">{{ e.name }}</span>
        </button>
      </div>
      <p class="wcs-field-hint">单击选中，双击进入；再点「选择此文件夹」。</p>
      <p v-if="wsPicker.error" class="wcs-field-danger">{{ wsPicker.error }}</p>
      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn" @click="closePicker">取消</button>
        <button
          type="button"
          class="wcs-btn primary"
          :disabled="!pickerCanConfirm || wsPicker.busy"
          @click="confirmPicker"
        >选择此文件夹</button>
      </div>
    </div>
  </div>
  </template>

  <!-- B15：设置（560：常规 / Server 只读 / 关于） -->
  <div v-else-if="settingsOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card xwide">
      <h3>设置</h3>

      <div class="set-sec">
        <div class="set-sec-title">常规</div>
        <div class="set-row">
          <span class="set-k">连接</span>
          <span class="set-v">
            <span class="wcs-dot" :class="connKind"></span>
            {{ connText }}<template v-if="store.serverVersion"> · v{{ store.serverVersion }}</template>
            <button
              type="button"
              class="wcs-btn sm"
              :disabled="reconnecting"
              @click="onReconnect"
            >{{ reconnecting ? '重连中…' : '重新连接' }}</button>
          </span>
        </div>
        <div class="set-row">
          <span class="set-k">服务地址</span>
          <span class="set-v wcs-mono">{{ hostName }}</span>
        </div>
        <div class="set-row">
          <span class="set-k">主题包</span>
          <span class="set-v">
            {{ getCurrentPackId() || '基础主题（深色/浅色）' }}
            <button type="button" class="wcs-btn sm" @click="openThemeFromSettings">管理…</button>
          </span>
        </div>
      </div>

      <div class="set-sec">
        <div class="set-sec-title">Server</div>
        <p class="wcs-field-hint">
          以下为只读配置（config.json）。修改后重启 worker server 生效。
        </p>
        <div v-if="configLoading" class="wcs-empty">读取中…</div>
        <div v-else-if="configError" class="wcs-field-danger">{{ configError }}</div>
        <template v-else-if="serverConfig">
          <div class="set-row">
            <span class="set-k">配置目录</span>
            <span class="set-v wcs-mono" :title="serverConfig.configDir">{{ serverConfig.configDir }}</span>
          </div>
          <div class="set-row">
            <span class="set-k">监听</span>
            <span class="set-v wcs-mono">{{ serverConfig.host }}:{{ serverConfig.port }}</span>
          </div>
          <div class="set-row">
            <span class="set-k">Worker 上限</span>
            <span class="set-v">{{ serverConfig.maxWorkers }}（进程 {{ serverConfig.maxAgentProcesses }}）</span>
          </div>
          <div class="set-row">
            <span class="set-k">主题包目录</span>
            <span class="set-v wcs-mono" :title="serverConfig.themePacksDir">{{ serverConfig.themePacksDir || '（默认）' }}</span>
          </div>
          <div class="set-row">
            <span class="set-k">脏文件策略</span>
            <span class="set-v">{{ serverConfig.dirtyFilePolicy }}</span>
          </div>
          <div class="set-row">
            <span class="set-k">config.json</span>
            <span class="set-v">
              <code>{{ serverConfig.configDir }}\config.json</code>
              <button
                type="button"
                class="wcs-btn sm"
                title="复制配置路径"
                @click="copyConfigDir(serverConfig.configDir)"
              >复制路径</button>
            </span>
          </div>
          <div class="set-row">
            <span class="set-k">runtime.json</span>
            <span class="set-v">
              <code>{{ serverConfig.runtimeJson }}</code>
              <button
                type="button"
                class="wcs-btn sm"
                title="复制 runtime.json 路径"
                @click="copyRuntimeJson(serverConfig.runtimeJson)"
              >复制路径</button>
            </span>
          </div>
        </template>
      </div>

      <div class="set-sec">
        <div class="set-sec-title">关于</div>
        <div class="set-row">
          <span class="set-k">版本</span>
          <span class="set-v">COAX Worker Server{{ store.serverVersion ? ` v${store.serverVersion}` : '' }}</span>
        </div>
        <div class="set-row">
          <span class="set-k">说明</span>
          <span class="set-v">ChatACP Worker Server 面板 — 本地 agent 编排控制台。</span>
        </div>
      </div>

      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn primary" @click="closeModal">关闭</button>
      </div>
    </div>
  </div>

  <!-- dirty-file confirm -->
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

  <!-- elicitation -->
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
        <!-- B11：已提交态（等 agent 继续；请求 resolved 后弹窗自动关） -->
        <p v-if="eliSubmitted" class="eli-submitted">
          <span class="wcs-dot running"></span> 已提交，等待 agent 继续…
        </p>
        <div v-if="!eliSubmitted" class="wcs-modal-actions">
          <button type="button" class="wcs-btn" @click="respondElicitation(elicitation.requestId, { cancelled: true })">取消</button>
          <button type="button" class="wcs-btn primary" @click="submitElicitation">提交</button>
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
</template>

<style scoped>
.wcs-modal-desc.danger {
  color: var(--wcs-alias-err);
}
.dirty-path {
  margin: 8px 0;
  padding: 8px 10px;
  background: var(--wcs-alias-code-bg);
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  font-size: var(--wcs-text-12);
  word-break: break-all;
  color: var(--wcs-alias-err);
}
.eli-message {
  white-space: pre-wrap;
  word-break: break-word;
}
.eli-url {
  margin: 8px 0;
  padding: 8px 10px;
  background: var(--wcs-alias-code-bg);
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  font-size: var(--wcs-text-12);
  word-break: break-all;
}
/* B11：elicitation 已提交态 */
.eli-submitted {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 8px 0;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
}
.spacer {
  flex: 1;
}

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

/* ── 主题：基础平涂预览（无壁纸）── */
.theme-base-row {
  display: flex;
  align-items: center;
  gap: 10px;
  margin: 10px 0 8px;
}
.theme-opt {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 6px;
  padding: 10px;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  background: transparent;
  cursor: pointer;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.theme-opt:hover {
  border-color: var(--wcs-alias-fg-faint);
}
.theme-opt.active {
  border-color: var(--wcs-alias-focus-ring);
}
.theme-swatch {
  display: flex;
  width: 72px;
  height: 40px;
  border-radius: var(--wcs-specific-radius-control);
  overflow: hidden;
}
.sw {
  flex: 1;
}
.theme-opt-name {
  font-size: var(--wcs-text-13);
  font-weight: 500;
}
/* C5：密度档位 */
.theme-density-row {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 10px 0 8px;
}
.density-label {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
  flex: none;
}
.density-opt {
  padding: 3px 12px;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-btn);
  background: transparent;
  color: var(--wcs-alias-fg-muted);
  font-size: var(--wcs-text-12);
  cursor: pointer;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.density-opt:hover {
  color: var(--wcs-alias-fg);
  background: var(--wcs-alias-hover);
}
.density-opt.active {
  color: var(--wcs-alias-fg);
  border-color: var(--wcs-alias-focus-ring);
  background: color-mix(in srgb, var(--wcs-alias-accent) 12%, transparent);
}

/* ── 主题包列表：64 高 + 72×40 缩略 ── */
.theme-pack-list {
  max-height: 280px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
  margin-top: 8px;
}
.theme-pack-item {
  display: flex;
  align-items: center;
  gap: 12px;
  width: 100%;
  min-height: 64px;
  text-align: left;
  padding: 8px 12px;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-card);
  background: transparent;
  cursor: pointer;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.theme-pack-item:hover {
  background: var(--wcs-specific-row-hover);
}
/* 选中 = 1px focus 描边（非蓝块） */
.theme-pack-item.active {
  border-color: var(--wcs-alias-focus-ring);
}
.tp-thumb {
  width: 72px;
  height: 40px;
  flex: none;
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-chip);
  overflow: hidden;
  display: block;
}
.tp-thumb img {
  width: 100%;
  height: 100%;
  object-fit: cover;
  display: block;
}
.tp-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.tp-name {
  font-size: var(--wcs-text-13);
  font-weight: 500;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.tp-meta {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.tp-check {
  flex: none;
  color: var(--wcs-alias-accent);
  visibility: hidden;
}
.tp-check.show {
  visibility: visible;
}

/* ── 工作区管理 ── */
.ws-path-row {
  display: flex;
  gap: 8px;
  align-items: center;
}
.wcs-field .ws-path-row input[type='text'] {
  flex: 1;
  width: auto;
  min-width: 0;
}
.ws-path-row .wcs-btn {
  height: 32px;
  flex: none;
  padding: 0 12px;
}
.ws-picker-mask {
  z-index: 210;
}
.ws-picker-card {
  width: min(520px, calc(100vw - 48px));
  max-height: min(640px, calc(100vh - 48px));
  display: flex;
  flex-direction: column;
}
.ws-picker-toolbar {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 12px;
}
.ws-picker-cwd {
  flex: 1;
  min-width: 0;
  height: 32px;
  display: flex;
  align-items: center;
  padding: 0 12px;
  font-size: var(--wcs-text-12);
  font-family: var(--wcs-font-mono, inherit);
  color: var(--wcs-alias-fg-muted);
  background: var(--wcs-specific-input-bg);
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-btn);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.ws-picker-list {
  margin-top: 10px;
  max-height: 320px;
  overflow: auto;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-specific-input-bg);
}
.ws-picker-row {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 7px 10px;
  border: 0;
  background: transparent;
  color: var(--wcs-alias-fg);
  font: inherit;
  font-size: var(--wcs-text-13);
  text-align: left;
  cursor: pointer;
}
.ws-picker-row:hover {
  background: var(--wcs-specific-row-hover);
}
.ws-picker-row.active {
  background: color-mix(in srgb, var(--wcs-alias-accent) 16%, transparent);
}
.ws-picker-row svg {
  flex: none;
  color: var(--wcs-alias-fg-muted);
}
.ws-picker-name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.ws-list {
  max-height: 180px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 4px;
  margin: 8px 0 2px;
  border-top: 1px solid var(--wcs-alias-line);
  padding-top: 10px;
}
.ws-item {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 8px;
  border-radius: var(--wcs-specific-radius-control);
}
.ws-item:hover {
  background: var(--wcs-specific-row-hover);
}
.ws-item-main {
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-13);
  display: flex;
  flex-direction: column;
  overflow: hidden;
}
.ws-item-main .dim {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}

/* ── B15：设置弹窗 ── */
.set-sec {
  margin-bottom: 14px;
}
.set-sec-title {
  font-size: var(--wcs-text-12);
  font-weight: 600;
  color: var(--wcs-alias-fg-muted);
  margin-bottom: 6px;
  padding-bottom: 4px;
  border-bottom: 1px solid var(--wcs-alias-line);
}
.set-row {
  display: flex;
  align-items: baseline;
  gap: 10px;
  padding: 3px 0;
  font-size: var(--wcs-text-13);
}
.set-k {
  flex: none;
  width: 96px;
  color: var(--wcs-alias-fg-dim);
}
.set-v {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  display: inline-flex;
  align-items: center;
  gap: 8px;
}
.set-v.wcs-mono {
  font-family: var(--wcs-font-mono);
  font-size: var(--wcs-text-12);
}
.set-v code {
  font-family: var(--wcs-font-mono);
  font-size: var(--wcs-text-12);
  background: var(--wcs-alias-code-bg);
  padding: 1px 6px;
  border-radius: var(--wcs-specific-radius-control);
}
</style>
