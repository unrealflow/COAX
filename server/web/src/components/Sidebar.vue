<script setup lang="ts">
// 左栏（Cindy rail + ChatACP workers 列表语义）：
// brand 行（48px：COAX mark + 名，右连接点/折叠）→ 单一 CTA「新建 Hub」+ Worker ghost →
// 项目段（工作区分组树）→ 自动化段（workflows + 打开脚本）→ 底栏（主题/主题包/日志）。
// 可折叠为 56px rail。工程细节（版本号 / 写权限说明）不进 UI。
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

// B5：pin 段（localStorage 持久化）+ 项目分组搜索/排序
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

// 项目折叠（chevron 切换，持久化）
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
    <!-- Brand 行：48px；右 = 连接点（点击重连）/ 折叠 -->
    <div class="brand">
      <CoaxMark :size="20" class="brand-mark" />
      <span v-if="!store.ui.sidebarCollapsed" class="brand-name">COAX</span>
      <span class="spacer"></span>
      <button
        v-if="!store.ui.sidebarCollapsed"
        type="button"
        class="wcs-dot server-dot"
        :class="store.connection"
        :title="store.connection === 'connected' ? '已连接 · 点击刷新' : store.connection === 'reconnecting' ? '正在重连' : '连接中'"
        @click="reload"
      ></button>
      <button
        v-if="!store.ui.sidebarCollapsed"
        type="button"
        class="wcs-icon-btn sm"
        title="折叠侧栏"
        @click="toggleSidebar"
      >
        <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M10 3.5L5.5 8 10 12.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
      </button>
    </div>

    <!-- 折叠 rail：实心 CTA + worker 快速切换点 -->
    <div v-if="store.ui.sidebarCollapsed" class="rail-body">
      <button
        type="button"
        class="rail-new"
        title="新建 Hub"
        @click="openNewHubView"
      >
        <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
        </svg>
      </button>
      <div class="rail-sep"></div>
      <!-- D8：rail = monogram 头像 + 状态点叠层（替代裸点，可辨识） -->
      <button
        v-for="w in workers"
        :key="w.workerId"
        type="button"
        class="rail-worker"
        :class="{ active: w.workerId === store.selectedWorkerId }"
        :title="`${w.label} · ${w.duty}`"
        @click="selectWorker(w.workerId)"
      >
        <span class="rail-avatar" :class="{ hub: w.role === 'hub' }">{{ monogram(w.label, w.agentName) }}</span>
        <span
          class="wcs-dot rail-dot"
          :class="w.pendingPermission ? 'permission' : w.busy || w.status === 'running' ? 'running' : w.status === 'error' ? 'err' : ''"
        ></span>
      </button>
      <div class="rail-fill"></div>
      <button
        type="button"
        class="wcs-icon-btn"
        title="展开侧栏"
        @click="toggleSidebar"
      >
        <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M6 3.5L10.5 8 6 12.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
      </button>
      <LogsPanel />
    </div>

    <template v-else>
      <!-- 主 CTA 一行：唯一实心 CTA + Worker ghost -->
      <div class="top-actions">
        <button type="button" class="top-btn primary" @click="openNewHubView">
          <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
          </svg>
          <span>新建 Hub</span>
        </button>
        <button
          type="button"
          class="wcs-icon-btn"
          title="新建 / 复用 Worker（duty 池）"
          @click="openModal({ kind: 'create' })"
        >
          <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <circle cx="8" cy="8" r="5.5" stroke="currentColor" stroke-width="1.4" />
            <path d="M8 5.75v4.5M5.75 8h4.5" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
          </svg>
        </button>
      </div>

      <!-- 项目（工作区分组：hub 置顶 + workers） -->
      <div class="section-head">
        <span class="section-title">项目</span>
        <span class="section-meta">{{ groups.length }}</span>
        <span class="spacer"></span>
        <button
          type="button"
          class="wcs-icon-btn sm"
          title="添加 / 管理工作区"
          @click="openModal({ kind: 'ws-add' })"
        >
          <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
          </svg>
        </button>
      </div>
      <!-- B5：侧栏搜索（label / agent / duty / 路径包含匹配） -->
      <div class="search-row">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <circle cx="7" cy="7" r="4.5" stroke="currentColor" stroke-width="1.4" />
          <path d="M10.5 10.5L14 14" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
        </svg>
        <input
          v-model="query"
          class="sidebar-search"
          type="text"
          placeholder="搜索 worker / 路径…"
          spellcheck="false"
        />
        <button
          v-if="query"
          type="button"
          class="wcs-icon-btn sm search-clear"
          title="清除"
          @click="query = ''"
        >
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
          </svg>
        </button>
      </div>
      <div class="project-list">
        <div v-if="!groups.length && !query" class="ws-empty-card">
          <span class="ws-empty-text">还没有工作区</span>
          <button type="button" class="wcs-btn sm" @click="openModal({ kind: 'ws-add' })">添加工作区</button>
        </div>
        <div v-else-if="!groups.length && query" class="wcs-empty dim-empty">
          <span class="dim">无匹配 worker</span>
        </div>
        <!-- B5：置顶段（pin，localStorage 持久化） -->
        <div v-if="pinned.length && !query" class="pin-block">
          <div class="pin-head">
            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <path d="M9.5 2l4.5 4.5-3.2 1.2L8 12.5 3.5 8l4.8-2.8L9.5 2z" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" />
              <path d="M3.5 8l-1.3 4.8L7 11.5" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" />
            </svg>
            <span class="pin-title">置顶</span>
            <span class="section-meta">{{ pinned.length }}</span>
          </div>
          <WorkerRow v-for="w in pinned" :key="w.workerId" :worker="w" />
        </div>
        <div v-for="g in groups" :key="g.workspace.workspaceId" class="project-node">
          <button
            type="button"
            class="project-head"
            :title="g.workspace.workspacePath"
            @click="toggleProject(g.workspace.workspaceId)"
          >
            <svg
              class="chev"
              :class="{ open: !collapsed.has(g.workspace.workspaceId) }"
              width="11"
              height="11"
              viewBox="0 0 16 16"
              fill="none"
              aria-hidden="true"
            >
              <path d="M6 3.5L10.5 8 6 12.5" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
            <svg class="folder" width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <path d="M1.75 4.2c0-.8.65-1.45 1.45-1.45h3l1.5 1.7h5.1c.8 0 1.45.65 1.45 1.45v6.4c0 .8-.65 1.45-1.45 1.45H3.2c-.8 0-1.45-.65-1.45-1.45V4.2z" stroke="currentColor" stroke-width="1.3" />
            </svg>
            <span class="project-name">{{ wsName(g) }}</span>
            <span class="project-meta">{{ g.hubs.length + g.workers.length }}</span>
          </button>
          <!-- 搜索时强制展开全部项目 -->
          <div v-if="!collapsed.has(g.workspace.workspaceId) || query" class="project-body">
            <div v-if="!g.hubs.length && !g.workers.length" class="wcs-empty dim-empty">
              <span class="dim">空项目 · 新建 Hub 开始</span>
            </div>
            <WorkerRow v-for="h in g.hubs" :key="h.workerId" :worker="h" />
            <WorkerRow v-for="w in g.workers" :key="w.workerId" :worker="w" />
          </div>
        </div>
      </div>

      <!-- T10：子代理（subagent spectators，只读观察；不占 Worker 数） -->
      <div v-if="store.spectators.length" class="section-head">
        <span class="section-title">子代理</span>
        <span class="section-meta">{{ store.spectators.length }}</span>
      </div>
      <div class="spec-list">
        <button
          v-for="s in store.spectators"
          :key="s.id"
          type="button"
          class="spec-row"
          :class="{ active: store.ui.spectatorId === s.id }"
          :title="`${s.label} · ${s.id}${s.messagesTruncated ? ' · 转录已截断' : ''}`"
          @click="selectSpectator(s.id)"
        >
          <span class="spec-avatar">{{ (s.label || '?').slice(0, 1) }}</span>
          <span class="spec-label">{{ s.label || s.id }}</span>
          <span
            class="wcs-dot spec-dot"
            :class="String(s.status).toLowerCase() === 'running' || String(s.status).toLowerCase() === 'in_progress' ? 'running' : ''"
          ></span>
          <span class="spec-time">{{ fmtRelative(s.startedAt) }}</span>
        </button>
      </div>

      <!-- 自动化（Workflows） -->
      <div class="section-head">
        <span class="section-title">自动化</span>
        <span class="section-meta">{{ workflows.length }}</span>
        <span class="spacer"></span>
        <button
          type="button"
          class="wcs-icon-btn sm"
          title="新建工作流"
          @click="openModal({ kind: 'wf-new' })"
        >
          <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
          </svg>
        </button>
      </div>
      <div class="wf-list">
        <div v-if="!workflows.length" class="wcs-empty dim-empty">无活动工作流</div>
        <WorkflowRow v-for="wf in workflows" :key="wf.workflowId" :wf="wf" />
      </div>
      <div class="wf-open-row">
        <WcsSelect
          :model-value="''"
          :options="scriptOptions"
          placeholder="打开脚本…"
          placeholder-mode
          block
          small
          title="打开库内已有脚本"
          @change="openScript"
        />
      </div>

      <!-- 底栏：断线条 + 主题/主题包/日志 -->
      <div class="sidebar-foot">
        <div v-if="reconnecting" class="conn-banner">
          <span class="wcs-dot running"></span>
          <span class="conn-text">{{ store.connection === 'reconnecting' ? '正在重连' : '连接中' }}</span>
        </div>
        <div class="foot-row">
          <!-- B6：通知中心铃铛（未读角标） -->
          <div class="notif-root">
            <button
              type="button"
              class="wcs-icon-btn sm notif-bell"
              :class="{ open: store.notifOpen }"
              :title="store.notifUnread ? `${store.notifUnread} 条未读通知` : '通知中心'"
              @click="toggleNotifications"
            >
              <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                <path d="M8 2.2c-2.3 0-4 1.8-4 4.2v2.1L3 11.2h10l-1-2.7V6.4c0-2.4-1.7-4.2-4-4.2z" stroke="currentColor" stroke-width="1.4" stroke-linejoin="round" />
                <path d="M6.6 12.4a1.5 1.5 0 0 0 2.8 0" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
              </svg>
              <span v-if="store.notifUnread" class="notif-badge">{{ store.notifUnread > 99 ? '99+' : store.notifUnread }}</span>
            </button>
            <div v-if="store.notifOpen" class="notif-panel">
              <div class="notif-head">
                <span class="notif-title">通知</span>
                <span class="notif-count">{{ store.notifications.length }} 条</span>
              </div>
              <div class="notif-body">
                <div v-if="!store.notifications.length" class="wcs-empty">暂无通知</div>
                <button
                  v-for="n in store.notifications"
                  :key="n.seq"
                  type="button"
                  class="notif-item"
                  :class="n.ok ? '' : 'err'"
                  :title="n.text || n.lastError || ''"
                  @click="focusNoticeWorker(n.workerId)"
                >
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

<style scoped>
.sidebar {
  height: 100%;
  display: flex;
  flex-direction: column;
  min-width: 0;
}
/* Brand 行 48px */
.brand {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 48px;
  padding: 0 12px 0 14px;
  flex: none;
}
.brand-mark {
  color: var(--wcs-alias-fg);
}
.brand-name {
  font-size: var(--wcs-text-14);
  font-weight: 500;
  letter-spacing: -0.01em;
}
.spacer {
  flex: 1;
}
.server-dot {
  padding: 0;
  border: none;
  background: var(--wcs-alias-ok);
  cursor: pointer;
}
.server-dot.reconnecting,
.server-dot.connecting {
  background: var(--wcs-alias-run);
}
.server-dot:hover {
  box-shadow: 0 0 0 3px var(--wcs-alias-hover);
}

/* ── 主 CTA：唯一实心（反色黑/白）── */
.top-actions {
  display: flex;
  align-items: center;
  gap: 4px;
  padding: 2px 10px 10px;
  flex: none;
}
.top-btn {
  flex: 1;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  height: 32px;
  padding: 0 16px;
  font-size: var(--wcs-text-13);
  font-weight: 500;
  border-radius: var(--wcs-specific-radius-btn);
  border: none;
  background: var(--wcs-specific-btn-primary-bg);
  color: var(--wcs-specific-btn-primary-fg);
  cursor: pointer;
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.top-btn:focus-visible {
  outline: 2px solid var(--wcs-specific-focus-ring);
  outline-offset: 2px;
}
.top-btn:hover {
  background: color-mix(in srgb, var(--wcs-specific-btn-primary-bg) 88%, var(--wcs-alias-fg) 12%);
}

/* 段头：13/500 正常大小写（禁 uppercase + tracking） */
.section-head {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 8px 14px 4px;
  flex: none;
}
.section-title {
  font-size: var(--wcs-text-13);
  font-weight: 500;
  color: var(--wcs-alias-fg);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.section-meta {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  flex: none;
}

/* ── B5：侧栏搜索 ── */
.search-row {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 0 10px 6px;
  padding: 0 8px;
  height: 30px;
  flex: none;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-btn);
  background: transparent;
  color: var(--wcs-alias-fg-dim);
}
.search-row:focus-within {
  border-color: var(--wcs-specific-focus-ring);
  color: var(--wcs-alias-fg);
}
.sidebar-search {
  flex: 1;
  min-width: 0;
  border: none;
  background: transparent;
  color: var(--wcs-alias-fg);
  font-size: var(--wcs-text-12);
  font-family: inherit;
  outline: none;
}
.sidebar-search::placeholder {
  color: var(--wcs-alias-fg-faint);
}
.search-clear {
  flex: none;
}

/* ── B5：置顶段 ── */
.pin-block {
  margin: 0 6px 4px;
  padding-bottom: 4px;
  border-bottom: 1px dashed var(--wcs-alias-line-strong);
}
.pin-head {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 4px 8px 2px;
  color: var(--wcs-alias-fg-dim);
}
.pin-title {
  font-size: var(--wcs-text-11);
  font-weight: 600;
  letter-spacing: 0.04em;
  color: var(--wcs-alias-fg-dim);
}

/* ── 项目分组树 ── */
.project-list {
  flex: 1 1 0;
  min-height: 60px;
  overflow-y: auto;
  padding-bottom: 6px;
}
.ws-empty-card {
  margin: 4px 10px;
  padding: 12px;
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 8px;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
}
.ws-empty-text {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
}
.project-node {
  margin: 0 6px 2px;
}
.project-head {
  display: flex;
  align-items: center;
  gap: 6px;
  width: 100%;
  padding: 5px 8px;
  border: none;
  background: transparent;
  color: var(--wcs-alias-fg);
  cursor: pointer;
  /* inner 档：树行高亮 8px */
  border-radius: var(--wcs-specific-radius-control);
  text-align: left;
  font: inherit;
}
.project-head:hover {
  background: var(--wcs-specific-row-hover);
}
.project-head:focus-visible {
  outline: 2px solid var(--wcs-specific-focus-ring);
  outline-offset: 2px;
}
.chev {
  flex: none;
  color: var(--wcs-alias-fg-dim);
  transition: transform var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.chev.open {
  transform: rotate(90deg);
}
.folder {
  flex: none;
  color: var(--wcs-alias-fg-dim);
}
.project-name {
  font-size: var(--wcs-text-13);
  font-weight: 500;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  min-width: 0;
  flex: 1;
}
.project-meta {
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.project-body {
  padding-bottom: 2px;
}

.wf-list {
  flex: none;
  max-height: 168px;
  overflow-y: auto;
  min-height: 20px;
}
/* ── T10：子代理段（spectator 只读观察行） ── */
.spec-list {
  flex: none;
  max-height: 132px;
  overflow-y: auto;
  padding: 0 6px 2px;
}
.spec-row {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  min-height: 32px;
  padding: 4px 8px;
  border-radius: var(--wcs-specific-radius-control);
  text-align: left;
  background: transparent;
  min-width: 0;
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.spec-row:hover {
  background: var(--wcs-specific-row-hover);
}
.spec-row.active {
  background: var(--wcs-specific-row-selected);
}
.spec-row:focus-visible {
  outline: 2px solid var(--wcs-specific-focus-ring);
  outline-offset: 2px;
}
.spec-avatar {
  flex: none;
  width: 20px;
  height: 20px;
  display: grid;
  place-items: center;
  border-radius: 50%;
  background: color-mix(in srgb, var(--wcs-alias-primary-inject) 14%, transparent);
  color: var(--wcs-alias-primary-inject);
  font-size: var(--wcs-text-10);
  font-weight: 500;
  user-select: none;
}
.spec-label {
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.spec-row.active .spec-label {
  color: var(--wcs-alias-fg);
}
.spec-dot {
  width: 6px;
  height: 6px;
}
.spec-time {
  flex: none;
  font-size: var(--wcs-text-10);
  color: var(--wcs-alias-fg-faint);
  white-space: nowrap;
}
.wf-open-row {
  padding: 4px 10px 8px;
  flex: none;
}
.dim-empty {
  padding: 6px 14px;
}

/* ── 底栏 ── */
.sidebar-foot {
  flex: none;
  border-top: 1px solid var(--wcs-specific-sidebar-line);
  padding: 6px 10px 8px;
  display: flex;
  flex-direction: column;
  gap: 4px;
}
/* 断线：32px 高、左呼吸点、无工程注释 */
.conn-banner {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 32px;
  padding: 0 4px;
  font-size: var(--wcs-text-13);
  color: var(--wcs-alias-fg-muted);
}
.conn-text {
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.foot-row {
  display: flex;
  align-items: center;
  gap: 4px;
}

/* ── B6：通知中心 ── */
.notif-root {
  position: relative;
  display: inline-flex;
}
.notif-bell {
  position: relative;
}
.notif-bell.open {
  background: var(--wcs-alias-hover);
}
.notif-badge {
  position: absolute;
  top: -2px;
  right: -4px;
  min-width: 14px;
  height: 14px;
  padding: 0 3px;
  box-sizing: border-box;
  border-radius: 7px;
  background: var(--wcs-alias-err);
  color: #fff;
  font-size: 10px;
  line-height: 14px;
  text-align: center;
  font-weight: 600;
}
.notif-panel {
  position: absolute;
  bottom: calc(100% + 8px);
  left: 0;
  width: 280px;
  max-height: 320px;
  display: flex;
  flex-direction: column;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  background: var(--wcs-specific-sidebar-bg);
  box-shadow: 0 8px 24px rgba(0, 0, 0, 0.28);
  overflow: hidden;
  z-index: 20;
}
.notif-head {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 10px;
  border-bottom: 1px solid var(--wcs-alias-line);
}
.notif-title {
  font-size: var(--wcs-text-12);
  font-weight: 600;
  color: var(--wcs-alias-fg);
}
.notif-count {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.notif-body {
  flex: 1;
  overflow-y: auto;
  padding: 4px;
  scrollbar-width: thin;
}
.notif-item {
  display: flex;
  align-items: center;
  gap: 6px;
  width: 100%;
  padding: 6px 8px;
  border: none;
  background: transparent;
  border-radius: var(--wcs-specific-radius-btn);
  cursor: pointer;
  text-align: left;
  min-width: 0;
}
.notif-item:hover {
  background: var(--wcs-alias-hover);
}
.notif-label {
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.notif-status {
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.notif-status.ok {
  color: var(--wcs-alias-ok);
}
.notif-status.err {
  color: var(--wcs-alias-err);
}
.notif-item.err .notif-label {
  color: var(--wcs-alias-err);
}
.notif-time {
  flex: none;
  font-size: var(--wcs-text-10);
  color: var(--wcs-alias-fg-faint);
}

/* ── 折叠 rail ── */
.rail-body {
  flex: 1;
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 8px;
  padding-top: 8px;
}
/* rail 主 CTA：实心（非 dashed） */
.rail-new {
  width: 36px;
  height: 36px;
  border-radius: 50%;
  display: grid;
  place-items: center;
  background: var(--wcs-specific-btn-primary-bg);
  color: var(--wcs-specific-btn-primary-fg);
}
.rail-new:hover {
  background: color-mix(in srgb, var(--wcs-specific-btn-primary-bg) 88%, var(--wcs-alias-fg) 12%);
}
.rail-sep {
  width: 22px;
  height: 1px;
  background: var(--wcs-specific-sidebar-line);
}
.rail-worker {
  position: relative;
  width: 36px;
  height: 36px;
  border-radius: 50%;
  display: grid;
  place-items: center;
}
.rail-worker:hover {
  background: var(--wcs-specific-row-hover);
}
.rail-worker.active {
  background: var(--wcs-alias-chip);
}
.rail-avatar {
  font-size: var(--wcs-text-11);
  font-weight: 500;
  color: var(--wcs-alias-fg-muted);
  line-height: 1;
  user-select: none;
}
.rail-avatar.hub {
  color: var(--wcs-alias-amber);
}
.rail-dot {
  position: absolute;
  right: -1px;
  bottom: -1px;
  width: 7px;
  height: 7px;
  border: 2px solid var(--wcs-specific-sidebar-bg, var(--wcs-alias-bg));
  border-radius: 50%;
  box-sizing: content-box;
}
.rail-fill {
  flex: 1;
}
</style>
