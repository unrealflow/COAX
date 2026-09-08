<script setup lang="ts">
// App 壳：token 引导页（COAX lockup + 一句话 + CTA）/ 三栏 grid（sidebar + 可拖拽分割
// + 主区）+ 弹窗 + toast。壳 min-width 800、侧栏与主区同 Surface 平铺、玻璃仅主题包。
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import Sidebar from './components/Sidebar.vue';
import WorkersView from './components/WorkersView.vue';
import WorkflowView from './components/WorkflowView.vue';
import NewHubView from './components/NewHubView.vue';
import LogsView from './components/LogsView.vue';
import Modals from './components/Modals.vue';
import Toasts from './components/Toasts.vue';
import CoaxMark from './components/CoaxMark.vue';
import CommandPalette from './components/CommandPalette.vue';
import { boot, cancelActive, disposeConnection, openNewHubView, selectedWorkflow, setSidebarWidth, store, toggleCommandPalette, toggleLogs, toggleSidebar, toast } from './stores/store';
import { reconnectServer } from './stores/storeHelpers';
import { clearToken } from './api/token';
import { matchShortcut } from './util/shortcuts';

/** R5-P0-1：零工作区 boot 自动打开 New Hub（once；用户离开不重开） */
let autoOpenedNewHubOnEmpty = false;

const dragging = ref(false);
let dragStartX = 0;
let dragStartW = 0;

function onDragMove(e: MouseEvent): void {
  const w = dragStartW + (e.clientX - dragStartX);
  setSidebarWidth(w);
}

function onDragUp(): void {
  dragging.value = false;
  document.body.classList.remove('wcs-dragging');
  window.removeEventListener('mousemove', onDragMove);
  window.removeEventListener('mouseup', onDragUp);
}

function onDragStart(e: MouseEvent): void {
  if (store.ui.sidebarCollapsed) return;
  dragging.value = true;
  dragStartX = e.clientX;
  dragStartW = store.ui.sidebarWidth;
  document.body.classList.add('wcs-dragging');
  window.addEventListener('mousemove', onDragMove);
  window.addEventListener('mouseup', onDragUp);
  e.preventDefault();
}

/** R8-4: splitter keyboard */
function onSplitterKey(e: KeyboardEvent): void {
  if (store.ui.sidebarCollapsed) return;
  const k = e.key;
  if (k === 'ArrowLeft') {
    e.preventDefault();
    setSidebarWidth(store.ui.sidebarWidth - 16);
  } else if (k === 'ArrowRight') {
    e.preventDefault();
    setSidebarWidth(store.ui.sidebarWidth + 16);
  } else if (k === 'Enter' || k === ' ') {
    e.preventDefault();
    toggleSidebar();
  }
}

const showWorkflow = computed(() => {
  const wf = selectedWorkflow();
  return !!store.selectedWorkflowId && !!wf;
});

const sidebarStyle = computed(() =>
  store.ui.sidebarCollapsed ? { width: '56px' } : { width: `${store.ui.sidebarWidth}px` },
);

function onKeydown(e: KeyboardEvent): void {
  if (!store.hasToken) return;
  if (matchShortcut(e, 'cmdk')) {
    e.preventDefault();
    toggleCommandPalette();
    return;
  }
  if (matchShortcut(e, 'new-hub')) {
    e.preventDefault();
    openNewHubView();
    return;
  }
  if (matchShortcut(e, 'toggle-sidebar')) {
    e.preventDefault();
    toggleSidebar();
    return;
  }
  if (matchShortcut(e, 'stop-turn')) {
    e.preventDefault();
    void cancelActive();
    return;
  }
  if (e.key === 'Escape') {
    if (store.ui.cmdkOpen) {
      toggleCommandPalette(false);
      return;
    }
    if (store.modal) {
      // FE-24：由 Modals 守卫关闭（ws-picker 打开时先关 picker）
      window.dispatchEvent(new Event('coax:modal-close'));
      return;
    }
    if (store.ui.mainView === 'logs') {
      toggleLogs(false);
      return;
    }
    if (store.ui.spectatorId) store.ui.spectatorId = null;
  }
}

const selectedLabel = computed(() => {
  const w = store.workers.find((x) => x.workerId === store.selectedWorkerId);
  return w?.label || w?.agentName || '';
});
watch(
  () => [store.ui.mainView, selectedLabel.value] as const,
  ([view]) => {
    if (view === 'new-hub') document.title = 'COAX · 新建 Hub';
    else if (view === 'logs') document.title = 'COAX · 运行轨迹';
    else document.title = selectedLabel.value ? `COAX · ${selectedLabel.value}` : 'COAX';
  },
  { immediate: true },
);

// R5-P0-1：首次成功 boot 且无工作区、仍在默认 chat → 落地 New Hub
watch(
  () => store.booted,
  (booted) => {
    if (!booted) return;
    if (autoOpenedNewHubOnEmpty) return;
    if (store.workspaces.length !== 0) return;
    if (store.ui.mainView !== 'chat') return;
    autoOpenedNewHubOnEmpty = true;
    openNewHubView();
  },
);

async function copyLaunchCommand(): Promise<void> {
  const cmd = 'ChatACP: Open Workers Panel (Server)';
  try {
    await navigator.clipboard.writeText(cmd);
    toast('已复制命令，在 VS Code 命令面板中运行', 'ok');
  } catch {
    toast(`启动命令：${cmd}`, 'info');
  }
}

function reloadApp(): void {
  reconnectServer();
}

function clearTokenAndRetry(): void {
  disposeConnection();
  clearToken();
  store.hasToken = false;
  store.bootFailed = false;
  store.connection = 'connecting';
}

onMounted(() => document.addEventListener('keydown', onKeydown));
onBeforeUnmount(() => {
  onDragUp();
  document.removeEventListener('keydown', onKeydown);
});
</script>

<template>
  <div v-if="!store.hasToken || store.bootFailed" class="gate">
    <div class="gate-card">
      <div class="gate-lockup">
        <CoaxMark :size="40" tile />
        <span class="gate-word">COAX<i class="dot"></i></span>
      </div>
      <template v-if="!store.hasToken">
        <p class="gate-line">缺少访问令牌 —— 请从 VS Code 打开本面板以自动完成鉴权。</p>
        <button type="button" class="wcs-btn primary cta" @click="copyLaunchCommand">复制启动命令</button>
        <p class="gate-dim">令牌经 <code>#token=</code> 一次性传递，保存在 <code>~/.chatacp/worker-server/runtime.json</code>，仅限本机访问。<br />也可直接运行仓库脚本 <code>scripts\\start-server.cmd</code> 启动并自动打开面板。</p>
      </template>
      <template v-else>
        <p class="gate-line">Server 未响应 —— 请确认 worker server 已启动。</p>
        <div class="gate-actions">
          <button type="button" class="wcs-btn primary cta" @click="reloadApp">重新连接</button>
          <button type="button" class="wcs-btn" @click="clearTokenAndRetry">清除令牌重新鉴权</button>
        </div>
        <p class="gate-dim">已等待 15 秒仍未收到 server 快照；若反复出现，检查 <code>ChatACP: Open Workers Panel (Server)</code> 是否在运行。</p>
      </template>
    </div>
  </div>

  <div v-else class="app-shell" :class="{ collapsed: store.ui.sidebarCollapsed }" data-ds-part="root">
    <aside class="sidebar-pane" :style="sidebarStyle" data-ds-part="sidebar">
      <div v-if="!store.booted" class="boot-skel" aria-hidden="true">
        <span class="skel-bar" style="width: 62%"></span>
        <span class="skel-bar" style="width: 84%"></span>
        <span class="skel-bar" style="width: 52%"></span>
        <span class="skel-bar" style="width: 72%"></span>
      </div>
      <Sidebar v-else />
    </aside>
    <div class="splitter" :class="{ active: dragging, hidden: store.ui.sidebarCollapsed }" role="separator" aria-orientation="vertical" aria-label="调整侧栏宽度" tabindex="0" title="拖拽调整宽度 · 双击折叠/展开" @mousedown="onDragStart" @dblclick="toggleSidebar" @keydown="onSplitterKey"></div>
    <main class="main-pane" data-ds-part="main">
      <div v-if="store.lastError" class="err-banner">
        <span class="txt">{{ store.lastError }}</span>
        <button type="button" class="wcs-icon-btn sm" title="关闭" @click="store.lastError = ''">
          <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M4.5 4.5l7 7M11.5 4.5l-7 7" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" /></svg>
        </button>
      </div>
      <div v-else-if="store.booted && store.connection !== 'connected'" class="conn-banner-main" role="status">
        <span class="wcs-dot running"></span>
        <span class="txt">{{ store.connection === 'reconnecting' ? '与服务器的连接已断开，正在重连…' : '正在建立连接…' }}</span>
        <button type="button" class="wcs-btn sm conn-reconnect" @click="reconnectServer">重新连接</button>
      </div>
      <div v-if="!store.booted" class="boot-main" aria-hidden="true"><div class="boot-composer"></div></div>
      <template v-else>
        <NewHubView v-if="store.ui.mainView === 'new-hub'" />
        <LogsView v-else-if="store.ui.mainView === 'logs'" />
        <WorkflowView v-else-if="showWorkflow" />
        <WorkersView v-else />
      </template>
    </main>
  </div>

  <Modals />
  <Toasts />
  <CommandPalette v-if="store.ui.cmdkOpen" />
</template>

<style scoped>
.app-shell { display: flex; height: 100%; min-width: 800px; min-height: 0; }
.sidebar-pane { flex: none; min-width: 0; background: var(--wcs-specific-sidebar-bg); border-right: 1px solid var(--wcs-specific-sidebar-line); transition: width var(--wcs-alias-motion-base) var(--wcs-alias-ease-out); overflow: hidden; }
.splitter { flex: none; width: 4px; margin: 0 -2px; z-index: 30; cursor: col-resize; background: transparent; transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out); }
.splitter:hover { background: color-mix(in srgb, var(--wcs-alias-accent) 45%, transparent); }
.splitter.hidden { pointer-events: none; }
.splitter.active { background: var(--wcs-alias-accent); }
.main-pane { flex: 1; min-width: 0; display: flex; flex-direction: column; position: relative; }
.err-banner { display: flex; align-items: center; gap: 8px; min-height: 32px; padding: 4px 12px; background: color-mix(in srgb, var(--wcs-alias-err) 12%, transparent); border-bottom: 1px solid var(--wcs-alias-err); color: var(--wcs-alias-err); font-size: var(--wcs-text-13); z-index: 10; }
.err-banner .txt { flex: 1; word-break: break-all; }
.conn-banner-main { display: flex; align-items: center; gap: 8px; min-height: 32px; padding: 4px 12px; background: color-mix(in srgb, var(--wcs-alias-run) 10%, transparent); border-bottom: 1px solid color-mix(in srgb, var(--wcs-alias-run) 40%, transparent); color: var(--wcs-alias-run); font-size: var(--wcs-text-13); z-index: 10; }
.conn-banner-main .txt { flex: 1; }
.conn-reconnect { flex: none; height: 24px; padding: 0 10px; font-size: var(--wcs-text-12); }
.boot-skel { display: flex; flex-direction: column; gap: 10px; padding: 56px 14px 0; }
.skel-bar { height: 12px; border-radius: var(--wcs-alias-radius-control); background: var(--wcs-alias-hover); animation: skel-pulse 1.6s ease-in-out infinite; }
@keyframes skel-pulse { 0%, 100% { opacity: 1; } 50% { opacity: 0.45; } }
.boot-main { flex: 1; display: flex; align-items: flex-end; justify-content: center; padding-bottom: 40px; }
.boot-composer { width: min(100% - 48px, 800px); height: 96px; border: 1px solid var(--wcs-alias-line-strong); border-radius: var(--wcs-alias-radius-composer); background: var(--wcs-alias-panel); animation: skel-pulse 1.6s ease-in-out infinite; }
body.wcs-dragging, body.wcs-dragging * { cursor: col-resize !important; user-select: none !important; }
.gate { height: 100%; display: grid; place-items: center; background: var(--wcs-alias-bg); }
.gate-card { max-width: 400px; padding: 36px 32px; border: 1px solid var(--wcs-alias-line-strong); border-radius: var(--wcs-specific-radius-card); background: var(--wcs-alias-panel); text-align: center; }
.gate-lockup { display: flex; align-items: center; justify-content: center; gap: 10px; margin-bottom: 14px; }
.gate-word { font-size: var(--wcs-text-24); font-weight: 600; letter-spacing: -0.02em; color: var(--wcs-alias-fg); font-style: normal; }
.gate-word .dot { display: inline-block; width: 6px; height: 6px; margin-left: 2px; border-radius: 50%; background: #d29922; }
.gate-line { margin: 0 0 18px; font-size: var(--wcs-text-14); line-height: 1.6; color: var(--wcs-alias-fg-muted); }
.gate-actions { display: flex; gap: 10px; justify-content: center; flex-wrap: wrap; }
.gate-dim { margin: 16px 0 0; font-size: var(--wcs-text-12); line-height: 1.7; color: var(--wcs-alias-fg-dim); }
.gate-card code { background: var(--wcs-alias-code-bg); border-radius: var(--wcs-specific-radius-control); padding: 1px 5px; font-size: var(--wcs-text-11); }
</style>
