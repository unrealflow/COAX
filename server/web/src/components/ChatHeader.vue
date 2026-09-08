<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue';
import type { WorkerUiEntry, WorkerNotifyMode } from '../api/types';
import type { WcsOption } from './WcsSelect.vue';
import WcsSelect from './WcsSelect.vue';
import HistoryPopover from './HistoryPopover.vue';
import {
  addSessionTab,
  closeSessionTab,
  confirmModal,
  exportSession,
  focusSession,
  mergedMessagesOf,
  newSessionHere,
  promptModal,
  setModel,
  setNotifyMode,
  stopWorker,
  store,
  switchAgent,
} from '../stores/store';
import { renameSessionTab } from '../stores/storeHelpers';
import { buildExportFilename, buildSessionMarkdown } from '../util/exportMd';
import { dutyClass, dutyDotClass, dutyShort, monogram, workerDotState } from '../util/format';

const props = defineProps<{ worker: WorkerUiEntry }>();
const historyOpen = ref(false);
const menuOpen = ref(false);
const menuRoot = ref<HTMLElement | null>(null);
const dotState = computed(() => workerDotState(props.worker));
const initials = computed(() => monogram(props.worker.label, props.worker.agentName));
const titleTooltip = computed(() => {
  const w = props.worker;
  return [w.workerId, w.cwd, w.modelId].filter(Boolean).join('\n');
});
/** R7：只读 cwd 芯片（展示用；禁止 mid-chat 切换）。 */
const cwdChip = computed(() => {
  const cwd = (props.worker.cwd || '').trim();
  if (!cwd) return '';
  const parts = cwd.replace(/\\/g, '/').split('/').filter(Boolean);
  if (parts.length <= 2) return cwd;
  return `…/${parts.slice(-2).join('/')}`;
});
const modelOptions = computed<WcsOption[]>(() =>
  (props.worker.availableModels || []).map((m) => ({
    value: m.modelId,
    label: m.name || m.modelId,
    title: m.modelId,
  })),
);
const mergedDuty = computed(() => props.worker.duty === 'designer+reviewer');
const notifyValue = computed(
  () => props.worker.notifyMode || (props.worker.notifyEnabled ? 'primary' : 'none'),
);
const notifyOptions = computed<WcsOption[]>(() => [
  { value: 'primary', label: 'Primary（注入侧栏）', title: '完成注入 Primary 侧栏' },
  {
    value: 'next',
    label: 'Next（链式传递）',
    disabled: mergedDuty.value,
    title: mergedDuty.value ? '合并职责固定 Primary，不支持 Next' : 'Next 链式传递',
  },
  { value: 'none', label: '关闭', title: '关闭完成通知' },
]);
const sessions = computed(() => props.worker.sessions || []);
const tabCtx = ref<{ localId: string; x: number; y: number } | null>(null);
function tabTitle(s: { title?: string; localId: string }): string {
  return (s.title || s.localId || 'session').slice(0, 16);
}
function onCloseTab(localId: string, ev?: Event): void {
  ev?.stopPropagation();
  tabCtx.value = null;
  void closeSessionTab(localId);
}
function onTabContext(s: { localId: string }, ev: MouseEvent): void {
  ev.preventDefault();
  ev.stopPropagation();
  tabCtx.value = { localId: s.localId, x: ev.clientX, y: ev.clientY };
}
const renamingLocalId = ref<string | null>(null);
const renameDraft = ref('');
const renameEl = ref<HTMLInputElement | null>(null);
function onTabClick(s: { localId: string }): void {
  if (renamingLocalId.value === s.localId) return;
  focusSession(s.localId);
}
function beginInlineRename(s: { localId: string; title?: string }, ev?: Event): void {
  ev?.stopPropagation();
  tabCtx.value = null;
  renamingLocalId.value = s.localId;
  renameDraft.value = s.title || s.localId || '';
  void nextTick(() => {
    renameEl.value?.focus();
    renameEl.value?.select();
  });
}
function commitInlineRename(): void {
  const id = renamingLocalId.value;
  if (!id) return;
  const title = renameDraft.value.trim();
  renamingLocalId.value = null;
  renameDraft.value = '';
  if (title) void renameSessionTab(id, title);
}
function cancelInlineRename(): void {
  renamingLocalId.value = null;
  renameDraft.value = '';
}
function onRenameKey(e: KeyboardEvent): void {
  if (e.key === 'Enter') {
    e.preventDefault();
    commitInlineRename();
  } else if (e.key === 'Escape') {
    e.preventDefault();
    cancelInlineRename();
  }
}
function renameViaPrompt(localId: string): void {
  tabCtx.value = null;
  const s = sessions.value.find((x) => x.localId === localId);
  promptModal('重命名会话', (v) => void renameSessionTab(localId, v), {
    label: '标题',
    value: s?.title || localId,
    placeholder: '输入新标题',
  });
}
function onDocMousedown(e: MouseEvent): void {
  if (menuRoot.value && !menuRoot.value.contains(e.target as Node)) menuOpen.value = false;
  tabCtx.value = null;
}
onMounted(() => document.addEventListener('mousedown', onDocMousedown));
onBeforeUnmount(() => document.removeEventListener('mousedown', onDocMousedown));
function closeMenu(): void {
  menuOpen.value = false;
}
function onExport(): void {
  const w = props.worker;
  const filename = buildExportFilename(w.agentName);
  const md = buildSessionMarkdown(w.agentName, mergedMessagesOf(w), w.activeLocalId || 'current');
  void exportSession(filename, md);
  closeMenu();
}
function onNewSession(): void {
  closeMenu();
  const w = props.worker;
  confirmModal(
    '新建对话',
    `将在同一进程为「${w.label}」新建对话：当前会话消息被清空、通知开关重置。确定继续？`,
    () => void newSessionHere(),
    { confirmText: '新建对话' },
  );
}
function onAddSession(): void {
  closeMenu();
  void addSessionTab();
}
function onHistory(): void {
  closeMenu();
  historyOpen.value = true;
}
function onSwitchAgent(name: string): void {
  void switchAgent(name);
}
function onNotifyChange(mode: string): void {
  void setNotifyMode(mode as WorkerNotifyMode);
}
function onDelete(): void {
  closeMenu();
  const w = props.worker;
  if (w.busy) {
    confirmModal(
      '删除 Worker',
      `「${w.label}」正在运行。强制删除将立即终止其进程树（含子进程），未完成回合被取消。\n此操作不可逆。确定强制删除？`,
      () => stopWorker(w.workerId, true),
      { danger: true, confirmText: '强制删除（不可逆）' },
    );
  } else {
    confirmModal(
      '删除 Worker',
      `将删除「${w.label}」并终止其 Agent 进程，此操作不可逆。确定删除？`,
      () => stopWorker(w.workerId, false),
      { danger: true, confirmText: '删除（不可逆）' },
    );
  }
}
</script>

<template>
  <header class="chat-header" data-ds-part="header">
    <div class="ch-row1">
      <span class="ch-status">
        <span v-if="dotState === 'error'" class="wcs-pill-err" :title="worker.lastError || 'Agent 进程错误'">ERR</span>
      </span>
      <span class="ch-avatar" :class="{ hub: worker.role === 'hub' }">
        <span class="ch-avatar-txt">{{ initials }}</span>
        <span v-if="dotState === 'running' || dotState === 'permission' || dotState === 'starting'" class="wcs-dot ch-avatar-dot" :class="dotState" :title="dotState === 'permission' ? '待授权' : dotState === 'starting' ? '启动中' : '运行中'"></span>
      </span>
      <span class="ch-title" :title="titleTooltip">{{ worker.label || worker.agentName }}</span>
      <span v-if="worker.role === 'hub'" class="wcs-badge hub" title="托管 Primary 会话">HUB</span>
      <span v-else class="wcs-badge" :class="dutyClass(worker.duty)" :title="worker.duty"><span class="duty-dot" :class="dutyDotClass(worker.duty)"></span>{{ dutyShort(worker.duty) }}</span>
      <span v-if="cwdChip" class="ch-cwd wcs-mono" :title="worker.cwd || ''">{{ cwdChip }}</span>
      <span class="spacer"></span>
      <WcsSelect v-if="modelOptions.length > 0" :model-value="worker.modelId || ''" :options="modelOptions" small placeholder="模型" title="切换当前 Worker 模型" class="ch-model" @change="(v: string) => setModel(v)" />
      <div ref="menuRoot" class="ch-menu-root">
        <button type="button" class="wcs-icon-btn" :class="{ active: menuOpen }" title="更多操作" @click="menuOpen = !menuOpen">⋯</button>
        <div v-if="menuOpen" class="ch-menu" role="menu">
          <div class="menu-label">切换 Agent</div>
          <button v-for="a in store.agentNames" :key="a.name" type="button" class="menu-item" :class="{ checked: a.name === worker.agentName }" :disabled="worker.busy" role="menuitem" @click="onSwitchAgent(a.name)">{{ a.displayName ? `${a.displayName} (${a.name})` : a.name }}</button>
          <div class="menu-label">完成通知</div>
          <button v-for="o in notifyOptions" :key="o.value" type="button" class="menu-item" :class="{ checked: o.value === notifyValue }" :disabled="o.disabled" :title="o.title" role="menuitem" @click="onNotifyChange(o.value)">{{ o.label }}</button>
          <div class="menu-sep"></div>
          <button type="button" class="menu-item" role="menuitem" @click="onHistory">会话历史</button>
          <button type="button" class="menu-item" role="menuitem" @click="onExport">导出 Markdown</button>
          <button type="button" class="menu-item" role="menuitem" @click="onNewSession">新建对话</button>
          <button type="button" class="menu-item" role="menuitem" @click="onAddSession">新进程 Tab</button>
          <div class="menu-sep"></div>
          <button type="button" class="menu-item danger" role="menuitem" @click="onDelete">删除 Worker</button>
        </div>
      </div>
    </div>
    <div v-if="sessions.length" class="ch-row2">
      <button v-for="s in sessions" :key="s.localId" type="button" class="session-tab" :class="{ active: s.localId === worker.activeLocalId, renaming: renamingLocalId === s.localId }" :title="`${s.title || s.localId}`" @click="onTabClick(s)" @contextmenu="onTabContext(s, $event)">
        <input v-if="renamingLocalId === s.localId" v-model="renameDraft" ref="renameEl" type="text" class="tab-rename-input" @click.stop @keydown="onRenameKey" @blur="commitInlineRename" />
        <span v-else class="tab-label" @dblclick.stop="beginInlineRename(s, $event)">{{ tabTitle(s) }}</span>
        <span v-if="s.busy && renamingLocalId !== s.localId" class="wcs-dot running tab-busy"></span>
        <span v-if="s.pendingPermission" class="tab-perm" title="待授权"></span>
        <button type="button" class="tab-close" title="关闭" aria-label="关闭会话" @click="onCloseTab(s.localId, $event)">×</button>
      </button>
    </div>
    <div v-if="tabCtx" class="tab-ctx" :style="{ left: tabCtx.x + 'px', top: tabCtx.y + 'px' }" role="menu" @mousedown.stop>
      <button type="button" class="tab-ctx-item" role="menuitem" @click="renameViaPrompt(tabCtx.localId)">重命名</button>
      <button type="button" class="tab-ctx-item" role="menuitem" @click="onCloseTab(tabCtx.localId)">关闭</button>
    </div>
    <HistoryPopover v-if="historyOpen" @close="historyOpen = false" />
  </header>
</template>

<style scoped>
.chat-header { position: relative; flex: none; min-height: 48px; display: flex; flex-direction: column; justify-content: center; border-bottom: 1px solid var(--wcs-alias-line); background: var(--wcs-specific-header-bg); padding: 6px 16px; z-index: 40; }
.ch-row1 { display: flex; align-items: center; gap: 8px; min-width: 0; }
.ch-status { flex: none; display: inline-flex; }
.ch-avatar { position: relative; flex: none; width: 24px; height: 24px; display: grid; place-items: center; border-radius: 50%; background: var(--wcs-alias-chip); border: 1px solid transparent; }
.ch-avatar.hub { border-color: color-mix(in srgb, var(--wcs-alias-amber) 45%, transparent); }
.ch-avatar-txt { font-size: var(--wcs-text-10); font-weight: 500; color: var(--wcs-alias-fg-muted); line-height: 1; }
.ch-avatar.hub .ch-avatar-txt { color: var(--wcs-alias-amber); }
.ch-avatar-dot { position: absolute; right: -2px; bottom: -2px; width: 7px; height: 7px; border: 2px solid var(--wcs-alias-bg); border-radius: 50%; box-sizing: content-box; }
.ch-title { font-size: var(--wcs-text-14); font-weight: 500; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; max-width: 40%; }
.ch-cwd { flex: none; max-width: 28%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: var(--wcs-text-11); color: var(--wcs-alias-fg-faint); padding: 2px 8px; border: 1px solid var(--wcs-alias-line); border-radius: var(--wcs-specific-radius-btn); background: var(--wcs-alias-chip); }
.wcs-badge.hub { color: var(--wcs-alias-amber); border: 1px solid color-mix(in srgb, var(--wcs-alias-amber) 45%, transparent); background: transparent; }
.spacer { flex: 1; }
@media (max-width: 1080px) { .ch-model { display: none; } }
.ch-menu-root { position: relative; flex: none; }
.ch-menu { position: absolute; top: calc(100% + 6px); right: 0; width: 248px; max-height: 420px; overflow-y: auto; background: var(--wcs-specific-popover-bg); border: 1px solid var(--wcs-alias-line-strong); border-radius: var(--wcs-specific-radius-card); box-shadow: var(--wcs-alias-shadow-menu); padding: 6px; z-index: 130; }
.menu-label { padding: 8px 10px 3px; font-size: var(--wcs-text-11); color: var(--wcs-alias-fg-dim); }
.menu-item { display: flex; align-items: center; gap: 6px; width: 100%; text-align: left; padding: 6px 10px; border-radius: var(--wcs-specific-radius-control); font-size: var(--wcs-text-12); color: var(--wcs-alias-fg); }
.menu-item:hover:not(:disabled) { background: var(--wcs-specific-row-hover); }
.menu-item:disabled { opacity: 0.4; cursor: not-allowed; }
.menu-item.checked { font-weight: 500; }
.menu-item.danger { color: var(--wcs-alias-err); }
.menu-sep { height: 1px; margin: 5px 6px; background: var(--wcs-alias-line); }
.ch-row2 { display: flex; align-items: center; gap: 2px; overflow-x: auto; padding: 4px 0 0; }
.session-tab { flex: none; display: inline-flex; align-items: center; gap: 5px; font-size: var(--wcs-text-12); color: var(--wcs-alias-fg-muted); padding: 3px 10px; border-radius: var(--wcs-specific-radius-btn); position: relative; max-width: 180px; }
.session-tab:hover { background: var(--wcs-specific-row-hover); color: var(--wcs-alias-fg); }
.session-tab.active { background: var(--wcs-alias-chip); color: var(--wcs-alias-fg); font-weight: 500; }
.tab-busy { width: 6px; height: 6px; }
.tab-perm { position: absolute; top: 3px; right: 3px; width: 5px; height: 5px; border-radius: 50%; background: var(--wcs-alias-amber); }
.tab-label { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
.tab-rename-input { width: 96px; max-width: 140px; height: 20px; font-size: var(--wcs-text-12); font-family: inherit; color: var(--wcs-alias-fg); background: var(--wcs-alias-bg); border: 1px solid var(--wcs-alias-accent); border-radius: 3px; padding: 0 4px; outline: none; }
.session-tab.renaming { background: var(--wcs-alias-chip); }
.tab-close { display: none; flex: none; width: 14px; height: 14px; line-height: 12px; text-align: center; border-radius: 3px; font-size: 12px; color: var(--wcs-alias-fg-dim); margin-left: 2px; border: none; background: transparent; padding: 0; cursor: pointer; font: inherit; }
.session-tab:hover .tab-close, .session-tab.active .tab-close { display: inline-block; }
.tab-close:hover { background: var(--wcs-alias-hover); color: var(--wcs-alias-fg); }
.tab-ctx { position: fixed; z-index: 200; min-width: 120px; padding: 4px; background: var(--wcs-specific-popover-bg); border: 1px solid var(--wcs-alias-line-strong); border-radius: var(--wcs-specific-radius-card); box-shadow: var(--wcs-alias-shadow-menu); }
.tab-ctx-item { display: block; width: 100%; text-align: left; padding: 6px 10px; border-radius: var(--wcs-specific-radius-control); font-size: var(--wcs-text-12); color: var(--wcs-alias-fg); background: transparent; border: none; cursor: pointer; }
.tab-ctx-item:hover { background: var(--wcs-specific-row-hover); }
</style>
