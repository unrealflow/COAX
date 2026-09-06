<script setup lang="ts">
// 主题切换 / 主题包 / 日志入口（footer 图标组）。
// Round-7：日志从 footer 小弹层升级为独立「运行轨迹」大页 —— 本组件只留
// 图标按钮（打开大页走 toggleLogs → mainView='logs'），弹层代码移除。
import { getTheme, toggleTheme } from '../stores/theme';
import { openModal, toggleLogs } from '../stores/store';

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
      type="button"
      class="wcs-icon-btn sm"
      title="运行轨迹（日志大页）"
      @click="toggleLogs(true)"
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
  </div>
</template>

<style scoped>
.theme-root {
  position: relative;
  display: inline-flex;
  gap: 2px;
}
</style>
