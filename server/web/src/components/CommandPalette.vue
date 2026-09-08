<script setup lang="ts">
// 命令面板（Ctrl/Cmd+K / Ctrl+Shift+O / composer `/`）：Cindy / ChatACP 同款商业表面。
// B9：fuzzy 匹配（字符序列 + 前缀加分）、命令扩充（新建对话/导出/日志/通知/切 session）、
// 快捷键列（util/shortcuts 注册表同源）。
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import {
  confirmModal,
  exportSession,
  focusSession,
  mergedMessagesOf,
  newSessionHere,
  openModal,
  openNewHubView,
  selectWorker,
  selectWorkflow,
  store,
  toast,
  toggleCommandPalette,
  toggleLogs,
  toggleNotifications,
  toggleSidebar,
  visibleWorkers,
} from '../stores/store';
import { reconnectServer } from '../stores/storeHelpers';
import { toggleTheme } from '../stores/theme';
import { buildExportFilename, buildSessionMarkdown } from '../util/exportMd';
import { vFocusTrap } from '../util/focusTrap';
import { shortcutText } from '../util/shortcuts';

const query = ref('');
const activeIdx = ref(0);
const inputEl = ref<HTMLInputElement | null>(null);

interface Cmd {
  id: string;
  label: string;
  hint?: string;
  /** 快捷键提示（kbd 列）。 */
  keys?: string;
  group: string;
  run: () => void;
}

/** B9：fuzzy 评分——字符序列包含匹配 + 前缀加分；不匹配返回 -1。 */
function fuzzyScore(q: string, text: string): number {
  const query = q.trim().toLowerCase();
  const t = text.toLowerCase();
  if (!query) return 0;
  if (t.includes(query)) return 100 + (query.length);
  let qi = 0;
  let score = 0;
  let streak = 0;
  for (let i = 0; i < t.length && qi < query.length; i++) {
    if (t[i] === query[qi]) {
      qi++;
      streak = streak > 0 ? streak + 1 : 1;
      score += streak * 2;
      if (i === 0) score += 5;
    } else {
      streak = 0;
    }
  }
  return qi === query.length ? score : -1;
}

function onExportCurrent(): void {
  const w = store.workers.find((x) => x.workerId === store.selectedWorkerId);
  if (!w) {
    toast('先选择一个 Worker', 'error');
    return;
  }
  const filename = buildExportFilename(w.agentName);
  const md = buildSessionMarkdown(w.agentName, mergedMessagesOf(w), w.activeLocalId || 'current');
  void exportSession(filename, md);
}

function onNewSessionCurrent(): void {
  const w = store.workers.find((x) => x.workerId === store.selectedWorkerId);
  if (!w) {
    toast('先选择一个 Worker', 'error');
    return;
  }
  confirmModal(
    '新建对话',
    `将在同一进程为「${w.label}」新建对话：当前会话消息被清空、通知开关重置。确定继续？`,
    () => void newSessionHere(),
    { confirmText: '新建对话' },
  );
}

const commands = computed<Cmd[]>(() => {
  const cmds: Cmd[] = [
    { id: 'new-hub', label: '新建 Hub', group: '操作', keys: shortcutText('new-hub'), run: () => openNewHubView() },
    { id: 'new-worker', label: '新建 / 复用 Worker', group: '操作', run: () => openModal({ kind: 'create' }) },
    { id: 'new-session', label: '新建对话', group: '操作', run: onNewSessionCurrent },
    { id: 'export-md', label: '导出当前会话为 Markdown', group: '操作', run: onExportCurrent },
    { id: 'theme', label: '主题与主题包', group: '操作', run: () => openModal({ kind: 'theme' }) },
    { id: 'settings', label: '设置', group: '操作', run: () => openModal({ kind: 'settings' }) },
    { id: 'theme-toggle', label: '切换深色 / 浅色主题', group: '操作', run: () => toggleTheme() },
    { id: 'ws-add', label: '添加 / 管理工作区', group: '操作', run: () => openModal({ kind: 'ws-add' }) },
    {
      id: 'logs',
      label: store.ui.mainView === 'logs' ? '关闭运行轨迹' : '打开运行轨迹（日志）',
      group: '操作',
      run: () => toggleLogs(),
    },
    { id: 'notifications', label: '查看通知', group: '操作', run: () => toggleNotifications() },
    {
      id: 'sidebar',
      label: store.ui.sidebarCollapsed ? '展开侧栏' : '折叠侧栏',
      group: '操作',
      keys: shortcutText('toggle-sidebar'),
      run: () => toggleSidebar(),
    },
    {
      id: 'reconnect',
      label: '重新连接服务器',
      group: '操作',
      run: () => reconnectServer(),
    },
  ];
  for (const w of visibleWorkers()) {
    cmds.push({
      id: `worker:${w.workerId}`,
      label: `切换到 ${w.label || w.agentName}`,
      hint: w.role === 'hub' ? 'HUB' : w.duty,
      group: 'Worker',
      run: () => selectWorker(w.workerId),
    });
    for (const s of w.sessions ?? []) {
      cmds.push({
        id: `session:${w.workerId}:${s.localId}`,
        label: `切换 ${w.label || w.agentName} · ${s.title || s.localId}`,
        hint: s.busy ? '运行中' : undefined,
        group: '会话',
        run: () => {
          selectWorker(w.workerId);
          void focusSession(s.localId);
        },
      });
    }
  }
  for (const wf of store.workflows) {
    cmds.push({
      id: `wf:${wf.workflowId}`,
      label: `打开工作流 ${wf.name}`,
      group: '自动化',
      run: () => selectWorkflow(wf.workflowId),
    });
  }
  return cmds;
});

const filtered = computed(() => {
  const q = query.value.trim().toLowerCase();
  if (!q) return commands.value;
  return commands.value
    .map((c) => {
      const s = Math.max(
        fuzzyScore(q, c.label),
        c.hint ? fuzzyScore(q, c.hint) : -1,
        fuzzyScore(q, c.group) - 1,
      );
      return { c, s };
    })
    .filter((x) => x.s >= 0)
    .sort((a, b) => b.s - a.s)
    .map((x) => x.c);
});

function run(cmd: Cmd): void {
  cmd.run();
  toggleCommandPalette(false);
}

function onKeydown(e: KeyboardEvent): void {
  if (e.key === 'Escape') {
    e.preventDefault();
    toggleCommandPalette(false);
  } else if (e.key === 'ArrowDown') {
    e.preventDefault();
    activeIdx.value = (activeIdx.value + 1) % Math.max(1, filtered.value.length);
  } else if (e.key === 'ArrowUp') {
    e.preventDefault();
    activeIdx.value = (activeIdx.value - 1 + filtered.value.length) % Math.max(1, filtered.value.length);
  } else if (e.key === 'Enter') {
    e.preventDefault();
    const c = filtered.value[activeIdx.value];
    if (c) run(c);
  }
}

function onDocMousedown(e: MouseEvent): void {
  const root = document.getElementById('wcs-cmdk');
  if (root && !root.contains(e.target as Node)) toggleCommandPalette(false);
}

onMounted(() => {
  document.addEventListener('mousedown', onDocMousedown);
  void inputEl.value?.focus();
});
onBeforeUnmount(() => document.removeEventListener('mousedown', onDocMousedown));

function onInput(): void {
  activeIdx.value = 0;
}

watch(activeIdx, async () => {
  await nextTick();
  document.querySelector('#wcs-cmdk .cmdk-item.act')?.scrollIntoView({ block: 'nearest' });
});
</script>

<template>
  <div class="cmdk-mask" @mousedown.self="toggleCommandPalette(false)">
    <div id="wcs-cmdk" v-focus-trap class="cmdk" role="dialog" aria-modal="true" aria-label="命令面板">
      <input
        ref="inputEl"
        v-model="query"
        type="text"
        class="cmdk-input"
        placeholder="输入命令或搜索…"
        @keydown="onKeydown"
        @input="onInput"
      />
      <div class="cmdk-list">
        <div v-if="!filtered.length" class="wcs-empty">无匹配命令</div>
        <template v-for="(c, i) in filtered" :key="c.id">
          <div v-if="i === 0 || filtered[i - 1].group !== c.group" class="cmdk-group">{{ c.group }}</div>
          <button
            type="button"
            class="cmdk-item"
            :class="{ act: i === activeIdx }"
            @mouseenter="activeIdx = i"
            @click="run(c)"
          >
            <span class="cmdk-label">{{ c.label }}</span>
            <span v-if="c.hint" class="cmdk-hint">{{ c.hint }}</span>
            <kbd v-if="c.keys" class="cmdk-keys">{{ c.keys }}</kbd>
          </button>
        </template>
      </div>
      <div class="cmdk-foot">
        <span><kbd>↑</kbd><kbd>↓</kbd> 选择</span>
        <span><kbd>Enter</kbd> 执行</span>
        <span><kbd>Esc</kbd> 关闭</span>
      </div>
    </div>
  </div>
</template>

<style scoped>
.cmdk-mask {
  position: fixed;
  inset: 0;
  background: var(--wcs-alias-overlay);
  display: flex;
  justify-content: center;
  align-items: flex-start;
  padding-top: 14vh;
  z-index: 250;
}
.cmdk {
  width: min(560px, calc(100vw - 48px));
  background: var(--wcs-specific-popover-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-modal);
  overflow: hidden;
  display: flex;
  flex-direction: column;
  max-height: 60vh;
}
.cmdk-input {
  width: 100%;
  border: none;
  border-bottom: 1px solid var(--wcs-alias-line);
  border-radius: 0;
  background: transparent;
  padding: 14px 16px;
  font-size: var(--wcs-text-14);
  height: auto;
}
.cmdk-input:focus {
  border-color: var(--wcs-alias-line);
  box-shadow: none;
}
.cmdk-list {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 6px;
}
.cmdk-group {
  padding: 8px 10px 3px;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  user-select: none;
}
.cmdk-item {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  text-align: left;
  padding: 7px 10px;
  border-radius: var(--wcs-specific-radius-control);
  font-size: var(--wcs-text-13);
  color: var(--wcs-alias-fg);
}
.cmdk-item.act {
  background: var(--wcs-specific-row-hover);
}
.cmdk-label {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.cmdk-hint {
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.cmdk-keys {
  flex: none;
  font-family: inherit;
  font-size: var(--wcs-text-10);
  padding: 1px 5px;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-btn);
  color: var(--wcs-alias-fg-faint);
  background: transparent;
}
.cmdk-foot {
  display: flex;
  gap: 14px;
  padding: 8px 16px;
  border-top: 1px solid var(--wcs-alias-line);
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.cmdk-foot kbd {
  font-family: inherit;
  font-size: var(--wcs-text-10);
  padding: 1px 5px;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-btn);
  margin-right: 3px;
}
</style>
