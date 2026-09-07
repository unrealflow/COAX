<script setup lang="ts">
import { computed, onUnmounted, reactive, ref, watch } from 'vue';
import { isRpcError, rpc } from '../api/rpc';
import type { DirListEntry, DirListResult, ServerConfigInfo } from '../api/types';
import {
 boot,
 closeModal,
 disposeConnection,
 registerWorkspace,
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

const themeOpen = computed(() => store.modal?.kind === 'theme');
const packs = ref<ThemePackMeta[]>([]);
const packLoading = ref(false);
const packError = ref('');
const activePack = ref<string | null>(null);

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
const hostName = window.location.host;

function openThemeFromSettings(): void {
 closeModal();
 store.modal = { kind: 'theme' };
}

async function copyConfigDir(dir: string): Promise<void> {
 try {
  await navigator.clipboard.writeText(dir + '\\config.json');
 } catch {

 }
}

async function copyRuntimeJson(path: string): Promise<void> {
 try {
  await navigator.clipboard.writeText(path);
 } catch {

 }
}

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
<div v-if="themeOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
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

<template v-if="wsOpen">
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

<div v-if="settingsOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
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

</template>
