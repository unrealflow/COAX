<script setup lang="ts">
// 主题切换 / 主题包 / 日志面板（footer 弹出）。
// 日志面板：头 13/500「日志」，行 = 时间 mono 11 + level 6px 点（色只打在点上）+ 正文 12。
// C4：级别筛选（全部/info/warn/error）+ 搜索 + 导出 txt。
import { computed, ref } from 'vue';
import { getTheme, toggleTheme } from '../stores/theme';
import { openModal, store, toggleLogs } from '../stores/store';
import { fmtTime } from '../util/format';

const levelDotClass = computed(() => (level: string) =>
  level === 'error' ? 'lv-error' : level === 'warn' ? 'lv-warn' : 'lv-info',
);

const levelFilter = ref<'all' | 'info' | 'warn' | 'error'>('all');
const searchQuery = ref('');

const LEVELS = [
  { id: 'all' as const, label: '全部' },
  { id: 'info' as const, label: 'info' },
  { id: 'warn' as const, label: 'warn' },
  { id: 'error' as const, label: 'error' },
];

const filteredLogs = computed(() => {
  const q = searchQuery.value.trim().toLowerCase();
  return store.logs.filter((l) => {
    if (levelFilter.value !== 'all' && l.level !== levelFilter.value) return false;
    if (q && !l.message.toLowerCase().includes(q)) return false;
    return true;
  });
});

function exportLogs(): void {
  const lines = filteredLogs.value.map((l) => {
    const t = new Date(l.at).toISOString();
    return `[${t}] [${l.level}] ${l.message}`;
  });
  if (!lines.length) {
    lines.push('(no logs)');
  }
  const blob = new Blob([lines.join('\n')], { type: 'text/plain;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `coax-logs-${new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-')}.log`;
  a.click();
  URL.revokeObjectURL(url);
}

function onToggleTheme(): void {
  toggleTheme();
}

function themeTitle(): string {
  return getTheme() === 'dark' ? '切换到浅色主题' : '切换到深色主题';
}
</script>

<template>
  <div class="theme-root">
    <button
      v-if="store.ui.logsOpen"
      type="button"
      class="wcs-icon-btn sm"
      title="关闭日志"
      @click="toggleLogs(false)"
    >
      <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M4.5 4.5l7 7M11.5 4.5l-7 7" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
      </svg>
    </button>
    <button
      v-else
      type="button"
      class="wcs-icon-btn sm"
      title="日志"
      @click="toggleLogs()"
    >
      <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M3 4.5h10M3 8h10M3 11.5h6" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
      </svg>
    </button>
    <button
      type="button"
      class="wcs-icon-btn sm"
      title="设置（连接 / Server / 关于）"
      @click="openModal({ kind: 'settings' })"
    >
      <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M8 5.2a2.8 2.8 0 1 0 0 5.6 2.8 2.8 0 0 0 0-5.6z" stroke="currentColor" stroke-width="1.3" />
        <path d="M8 1.8v1.6M8 12.6v1.6M1.8 8h1.6M12.6 8h1.6M3.4 3.4l1.2 1.2M11.4 11.4l1.2 1.2M12.6 3.4l-1.2 1.2M4.6 11.4l-1.2 1.2" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
      </svg>
    </button>
    <button
      type="button"
      class="wcs-icon-btn sm"
      title="主题包（~/.chatacp/theme-packs）"
      @click="openModal({ kind: 'theme' })"
    >
      <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path
          d="M8 1.8a6.2 6.2 0 0 0 0 12.4c1 0 1.6-.7 1.6-1.5 0-.8-.5-1.2-.5-1.9 0-.7.6-1.3 1.4-1.3h1.4a2.3 2.3 0 0 0 2.3-2.3A6.2 6.2 0 0 0 8 1.8z"
          stroke="currentColor"
          stroke-width="1.3"
        />
        <circle cx="5.2" cy="6.4" r="0.9" fill="currentColor" />
        <circle cx="8" cy="4.8" r="0.9" fill="currentColor" />
        <circle cx="10.8" cy="6.4" r="0.9" fill="currentColor" />
      </svg>
    </button>
    <button type="button" class="wcs-icon-btn sm" :title="themeTitle()" @click="onToggleTheme">
      <svg v-if="getTheme() === 'dark'" width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <circle cx="8" cy="8" r="3.2" stroke="currentColor" stroke-width="1.4" />
        <path d="M8 1.5v2M8 12.5v2M1.5 8h2M12.5 8h2M3.4 3.4l1.4 1.4M11.2 11.2l1.4 1.4M12.6 3.4l-1.4 1.4M4.8 11.2l-1.4 1.4" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
      </svg>
      <svg v-else width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M13.2 9.7A5.6 5.6 0 0 1 6.3 2.8 5.6 5.6 0 1 0 13.2 9.7z" stroke="currentColor" stroke-width="1.4" stroke-linejoin="round" />
      </svg>
    </button>

    <div v-if="store.ui.logsOpen" class="logs-panel">
      <div class="logs-head">
        <span class="logs-title">日志</span>
        <span class="logs-count">{{ store.logs.length }} 条</span>
        <span class="spacer"></span>
        <button type="button" class="wcs-icon-btn sm" title="导出为 .log 文件" @click="exportLogs">
          <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M8 2.5v8M5 7.5l3 3 3-3M3 12.5h10" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </button>
      </div>
      <div class="logs-tools">
        <div class="logs-levels">
          <button
            v-for="lv in LEVELS"
            :key="lv.id"
            type="button"
            class="lv-chip"
            :class="{ active: levelFilter === lv.id }"
            @click="levelFilter = lv.id"
          >{{ lv.label }}</button>
        </div>
        <input v-model="searchQuery" type="search" class="logs-search" placeholder="搜索日志…" />
      </div>
      <div class="logs-body">
        <div v-if="!store.logs.length" class="wcs-empty">暂无日志</div>
        <div v-else-if="!filteredLogs.length" class="wcs-empty">无匹配日志</div>
        <div v-for="(l, i) in filteredLogs" :key="i" class="log-line">
          <span class="log-time wcs-mono">{{ fmtTime(l.at) }}</span>
          <span class="log-dot" :class="levelDotClass(l.level)"></span>
          <span class="log-msg">{{ l.message }}</span>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.theme-root {
  position: relative;
  display: inline-flex;
  gap: 2px;
}
.logs-panel {
  position: absolute;
  bottom: calc(100% + 8px);
  right: 0;
  width: 380px;
  max-width: 76vw;
  height: 260px;
  display: flex;
  flex-direction: column;
  background: var(--wcs-specific-popover-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-menu);
  z-index: 150;
  overflow: hidden;
}
.logs-head {
  display: flex;
  align-items: baseline;
  gap: 8px;
  padding: 8px 12px 6px;
  border-bottom: 1px solid var(--wcs-alias-line);
  flex: none;
}
.logs-title {
  font-size: var(--wcs-text-13);
  font-weight: 500;
}
.logs-count {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.logs-tools {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 12px;
  border-bottom: 1px solid var(--wcs-alias-line);
  flex: none;
}
.logs-levels {
  display: flex;
  gap: 4px;
  flex: none;
}
.lv-chip {
  padding: 2px 8px;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-btn);
  background: transparent;
  color: var(--wcs-alias-fg-muted);
  font-size: var(--wcs-text-11);
  cursor: pointer;
  white-space: nowrap;
}
.lv-chip:hover {
  color: var(--wcs-alias-fg);
  background: var(--wcs-alias-hover);
}
.lv-chip.active {
  color: var(--wcs-alias-fg);
  border-color: var(--wcs-alias-accent);
  background: color-mix(in srgb, var(--wcs-alias-accent) 14%, transparent);
}
.logs-search {
  flex: 1;
  min-width: 0;
  padding: 3px 8px;
  font-size: var(--wcs-text-12);
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-panel);
  color: var(--wcs-alias-fg);
  outline: none;
}
.logs-search:focus {
  border-color: var(--wcs-alias-accent);
}
.logs-body {
  flex: 1;
  overflow: auto;
  padding: 4px 0;
}
.log-line {
  display: flex;
  align-items: baseline;
  gap: 8px;
  padding: 2px 12px;
  font-size: var(--wcs-text-12);
}
.log-time {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
  flex: none;
}
/* level 色只打在 6px 点上（正文不整行染色） */
.log-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  flex: none;
  align-self: center;
  background: var(--wcs-alias-fg-faint);
}
.log-dot.lv-error {
  background: var(--wcs-alias-err);
}
.log-dot.lv-warn {
  background: var(--wcs-alias-warn);
}
.log-dot.lv-info {
  background: var(--wcs-alias-ok);
}
.log-msg {
  word-break: break-all;
  color: var(--wcs-alias-fg-muted);
}
</style>
