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
  // B11 / R6-P0-2：成功 → 「已提交…」；失败 → 留在表单 + 错误 + 重试（不设 submitted）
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
