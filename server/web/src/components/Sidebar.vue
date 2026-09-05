<script setup lang="ts">
import './Sidebar.styles.css';
import { computed, ref } from 'vue';
import WcsSelect from './WcsSelect.vue';
import WorkerRow from './WorkerRow.vue';
import WorkflowRow from './WorkflowRow.vue';
import LogsPanel from './LogsPanel.vue';
import CoaxMark from './CoaxMark.vue';
import {
  focusNoticeWorker,
  openFromLibrary,
  openModal,
  openNewHubView,
  pinnedWorkerIds,
  reload,
  projectGroups,
  selectSpectator,
  selectWorker,
  selectWorkflow,
  sortWorkersForSidebar,
  store,
  toastError,
  toggleNotifications,
  toggleSidebar,
  visibleWorkers,
  workerMatchesQuery,
  type ProjectGroup,
} from '../stores/store';
import { fmtRelative, fmtTime, monogram } from '../util/format';
import type { WcsOption } from './WcsSelect.vue';

const scriptOptions = computed<WcsOption[]>(() => {
  const opts: WcsOption[] = [{ value: '__new__', label: '＋ 新建…' }];
  const ws = store.workflowScripts.filter((s) => s.storage === 'workspace');
  const gl = store.workflowScripts.filter((s) => s.storage === 'global');
  for (const s of ws) opts.push({ value: s.scriptFile, label: `${s.stem}.rhai`, group: '工作区' });
  for (const s of gl) opts.push({ value: s.scriptFile, label: `${s.stem}.rhai`, group: '全局' });
  return opts;
});

const workers = computed(() => visibleWorkers());
const query = ref('');
const workflows = computed(() => store.workflows);
const reconnecting = computed(() => store.connection !== 'connected');

const pinned = computed(() => {
  const ids = new Set(pinnedWorkerIds());
  if (!ids.size) return [];
  return store.workers
    .filter((w) => ids.has(w.workerId))
    .sort((a, b) => (b.lastActiveAt || 0) - (a.lastActiveAt || 0));
});
const groups = computed(() => {
  const q = query.value.trim().toLowerCase();
  const gs = projectGroups();
  return gs.map((g) => {
    const hubs = sortWorkersForSidebar(g.hubs);
    const workers2 = sortWorkersForSidebar(g.workers);
    if (!q) return { ...g, hubs, workers: workers2 };
    const wsPath = (g.workspace.name || g.workspace.workspacePath).toLowerCase();
    return {
      ...g,
      hubs: hubs.filter((w) => workerMatchesQuery(w, q) || wsPath.includes(q)),
      workers: workers2.filter((w) => workerMatchesQuery(w, q) || wsPath.includes(q)),
    };
  }).filter((g) => !q || g.hubs.length || g.workers.length);
});

const KEY = 'wcs_collapsed_projects';
const collapsed = ref<Set<string>>(new Set(load()));
function load(): string[] {
  try { return JSON.parse(localStorage.getItem(KEY) || '[]'); } catch { return []; }
}
function toggleProject(id: string): void {
  const next = new Set(collapsed.value);
  if (next.has(id)) next.delete(id); else next.add(id);
  collapsed.value = next;
  try { localStorage.setItem(KEY, JSON.stringify([...next])); } catch { /* ignore */ }
}

function wsName(g: ProjectGroup): string {
  return g.workspace.name || g.workspace.workspacePath;
}

function openScript(v: string): void {
  if (!v) return;
  if (v === '__new__') {
    openModal({ kind: 'wf-new' });
    return;
  }
  openFromLibrary(v).catch((e) => toastError(e, '打开脚本失败'));
}
</script>

<template>
  <div class="sidebar" :class="{ collapsed: store.ui.sidebarCollapsed }">
    <div class="brand">
      <CoaxMark :size="20" class="brand-mark" />
      <span v-if="!store.ui.sidebarCollapsed" class="brand-name">COAX</span>
      <span class="spacer"></span>
      <button v-if="!store.ui.sidebarCollapsed" type="button" class="wcs-dot server-dot" :class="store.connection" :title="store.connection === 'connected' ? '已连接 · 点击刷新' : store.connection === 'reconnecting' ? '正在重连' : '连接中'" @click="reload"></button>
      <button v-if="!store.ui.sidebarCollapsed" type="button" class="wcs-icon-btn sm" title="折叠侧栏" @click="toggleSidebar">
        <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M10 3.5L5.5 8 10 12.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" /></svg>
      </button>
    </div>

    <div v-if="store.ui.sidebarCollapsed" class="rail-body">
      <button type="button" class="rail-new" title="新建 Hub" @click="openNewHubView">
        <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" /></svg>
      </button>
      <div class="rail-sep"></div>
      <button v-for="w in workers" :key="w.workerId" type="button" class="rail-worker" :class="{ active: w.workerId === store.selectedWorkerId }" :title="`${w.label} · ${w.duty}`" @click="selectWorker(w.workerId)">
        <span class="rail-avatar" :class="{ hub: w.role === 'hub' }">{{ monogram(w.label, w.agentName) }}</span>
        <span class="wcs-dot rail-dot" :class="w.pendingPermission ? 'permission' : w.busy || w.status === 'running' ? 'running' : w.status === 'error' ? 'err' : ''"></span>
      </button>
      <div class="rail-fill"></div>
      <button type="button" class="wcs-icon-btn" title="展开侧栏" @click="toggleSidebar">
        <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M6 3.5L10.5 8 6 12.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" /></svg>
      </button>
      <LogsPanel />
    </div>

    <template v-else>
      <div class="top-actions">
        <button type="button" class="top-btn primary" @click="openNewHubView">
          <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" /></svg>
          <span>新建 Hub</span>
        </button>
        <button type="button" class="wcs-icon-btn" title="新建 / 复用 Worker（duty 池）" @click="openModal({ kind: 'create' })">
          <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true"><circle cx="8" cy="8" r="5.5" stroke="currentColor" stroke-width="1.4" /><path d="M8 5.75v4.5M5.75 8h4.5" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" /></svg>
        </button>
      </div>

      <div class="section-head">
        <span class="section-title">项目</span>
        <span class="section-meta">{{ groups.length }}</span>
        <span class="spacer"></span>
        <button type="button" class="wcs-icon-btn sm" title="添加 / 管理工作区" @click="openModal({ kind: 'ws-add' })">
          <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" /></svg>
        </button>
      </div>
      <div class="search-row">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true"><circle cx="7" cy="7" r="4.5" stroke="currentColor" stroke-width="1.4" /><path d="M10.5 10.5L14 14" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" /></svg>
        <input v-model="query" class="sidebar-search" type="text" placeholder="搜索 worker / 路径…" spellcheck="false" />
        <button v-if="query" type="button" class="wcs-icon-btn sm search-clear" title="清除" @click="query = ''">
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" /></svg>
        </button>
      </div>
      <div class="project-list">
        <div v-if="!groups.length && !query" class="ws-empty-card">
          <span class="ws-empty-text">还没有工作区 · 添加后即可开始对话</span>
          <button type="button" class="wcs-btn sm primary" @click="openModal({ kind: 'ws-add' })">添加第一个工作区</button>
          <span class="ws-empty-hint">新建 Hub 需先有工作区</span>
        </div>
        <div v-else-if="!groups.length && query" class="wcs-empty dim-empty"><span class="dim">无匹配 worker</span></div>
        <div v-if="pinned.length && !query" class="pin-block">
          <div class="pin-head">
            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M9.5 2l4.5 4.5-3.2 1.2L8 12.5 3.5 8l4.8-2.8L9.5 2z" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" /><path d="M3.5 8l-1.3 4.8L7 11.5" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" /></svg>
            <span class="pin-title">置顶</span>
            <span class="section-meta">{{ pinned.length }}</span>
          </div>
          <WorkerRow v-for="w in pinned" :key="w.workerId" :worker="w" />
        </div>
        <div v-for="g in groups" :key="g.workspace.workspaceId" class="project-node">
          <button type="button" class="project-head" :title="g.workspace.workspacePath" @click="toggleProject(g.workspace.workspaceId)">
            <svg class="chev" :class="{ open: !collapsed.has(g.workspace.workspaceId) }" width="11" height="11" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M6 3.5L10.5 8 6 12.5" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" /></svg>
            <svg class="folder" width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M1.75 4.2c0-.8.65-1.45 1.45-1.45h3l1.5 1.7h5.1c.8 0 1.45.65 1.45 1.45v6.4c0 .8-.65 1.45-1.45 1.45H3.2c-.8 0-1.45-.65-1.45-1.45V4.2z" stroke="currentColor" stroke-width="1.3" /></svg>
            <span class="project-name">{{ wsName(g) }}</span>
            <span class="project-meta">{{ g.hubs.length + g.workers.length }}</span>
          </button>
          <div v-if="!collapsed.has(g.workspace.workspaceId) || query" class="project-body">
            <div v-if="!g.hubs.length && !g.workers.length" class="wcs-empty dim-empty"><span class="dim">空项目 · 新建 Hub 开始</span></div>
            <WorkerRow v-for="h in g.hubs" :key="h.workerId" :worker="h" />
            <WorkerRow v-for="w in g.workers" :key="w.workerId" :worker="w" />
          </div>
        </div>
      </div>

      <div v-if="store.spectators.length" class="section-head">
        <span class="section-title">子代理</span>
        <span class="section-meta">{{ store.spectators.length }}</span>
      </div>
      <div class="spec-list">
        <button v-for="s in store.spectators" :key="s.id" type="button" class="spec-row" :class="{ active: store.ui.spectatorId === s.id }" :title="`${s.label} · ${s.id}${s.messagesTruncated ? ' · 转录已截断' : ''}`" @click="selectSpectator(s.id)">
          <span class="spec-avatar">{{ (s.label || '?').slice(0, 1) }}</span>
          <span class="spec-label">{{ s.label || s.id }}</span>
          <span class="wcs-dot spec-dot" :class="String(s.status).toLowerCase() === 'running' || String(s.status).toLowerCase() === 'in_progress' ? 'running' : ''"></span>
          <span class="spec-time">{{ fmtRelative(s.startedAt) }}</span>
        </button>
      </div>

      <template v-if="store.workspaces.length">
        <div class="section-head">
          <span class="section-title">自动化</span>
          <span class="section-meta">{{ workflows.length }}</span>
          <span class="spacer"></span>
          <button type="button" class="wcs-icon-btn sm" title="新建工作流" @click="openModal({ kind: 'wf-new' })">
            <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" /></svg>
          </button>
        </div>
        <div class="wf-list">
          <div v-if="!workflows.length" class="wcs-empty dim-empty">无活动工作流</div>
          <WorkflowRow v-for="wf in workflows" :key="wf.workflowId" :wf="wf" />
        </div>
        <div class="wf-open-row">
          <WcsSelect :model-value="''" :options="scriptOptions" placeholder="打开脚本…" placeholder-mode block small title="打开库内已有脚本" @change="openScript" />
        </div>
      </template>

      <div class="sidebar-foot">
        <div v-if="reconnecting" class="conn-banner">
          <span class="wcs-dot running"></span>
          <span class="conn-text">{{ store.connection === 'reconnecting' ? '正在重连' : '连接中' }}</span>
        </div>
        <div class="foot-row">
          <div class="notif-root">
            <button type="button" class="wcs-icon-btn sm notif-bell" :class="{ open: store.notifOpen }" :title="store.notifUnread ? `${store.notifUnread} 条未读通知` : '通知中心'" @click="toggleNotifications">
              <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 2.2c-2.3 0-4 1.8-4 4.2v2.1L3 11.2h10l-1-2.7V6.4c0-2.4-1.7-4.2-4-4.2z" stroke="currentColor" stroke-width="1.4" stroke-linejoin="round" /><path d="M6.6 12.4a1.5 1.5 0 0 0 2.8 0" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" /></svg>
              <span v-if="store.notifUnread" class="notif-badge">{{ store.notifUnread > 99 ? '99+' : store.notifUnread }}</span>
            </button>
            <div v-if="store.notifOpen" class="notif-panel">
              <div class="notif-head">
                <span class="notif-title">通知</span>
                <span class="notif-count">{{ store.notifications.length }} 条</span>
              </div>
              <div class="notif-body">
                <div v-if="!store.notifications.length" class="wcs-empty">暂无通知</div>
                <button v-for="n in store.notifications" :key="n.seq" type="button" class="notif-item" :class="n.ok ? '' : 'err'" :title="n.text || n.lastError || ''" @click="focusNoticeWorker(n.workerId)">
                  <span class="notif-label">{{ n.label || n.workerId }}</span>
                  <span class="notif-status" :class="n.ok ? 'ok' : 'err'">{{ n.ok ? '完成' : '失败' }}</span>
                  <span class="notif-time wcs-mono">{{ fmtTime(n.finishedAt) }}</span>
                </button>
              </div>
            </div>
          </div>
          <span class="spacer"></span>
          <LogsPanel />
        </div>
      </div>
    </template>
  </div>
</template>
