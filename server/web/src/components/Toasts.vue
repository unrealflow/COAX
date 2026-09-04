<script setup lang="ts">
// C3：toast 增强 —— 关闭按钮 + error 操作槽 + 长文本展开（>2 行折叠）。
// 灰底胶囊 + 16px 语义图标带色（正文 13 灰）；error 操作槽按钮点击后关闭。
import { ref } from 'vue';
import { dismissToast, pauseToast, resumeToast, store } from '../stores/store';

const expanded = ref<Set<number>>(new Set());

function toggleExpand(id: number): void {
  const next = new Set(expanded.value);
  if (next.has(id)) next.delete(id);
  else next.add(id);
  expanded.value = next;
}

function onAction(t: { id: number; action?: { label: string; run: () => void } }): void {
  t.action?.run();
  dismissToast(t.id);
}

const ICONS = {
  error: '<svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true"><circle cx="8" cy="8" r="5.5" stroke="currentColor" stroke-width="1.4"/><path d="M8 5.2v3.3M8 10.8v.1" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/></svg>',
  ok: '<svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true"><circle cx="8" cy="8" r="5.5" stroke="currentColor" stroke-width="1.4"/><path d="M5.6 8.2l1.7 1.7 3.1-3.4" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg>',
  info: '<svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true"><circle cx="8" cy="8" r="5.5" stroke="currentColor" stroke-width="1.4"/><path d="M8 7.4v3.2M8 5v.1" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/></svg>',
} as const;
</script>

<template>
  <div class="wcs-toasts">
    <div
      v-for="t in store.toasts"
      :key="t.id"
      class="wcs-toast"
      :class="[t.kind, { expandable: t.text.length > 90, expanded: expanded.has(t.id) }]"
      :role="t.kind === 'error' ? 'alert' : 'status'"
      @mouseenter="pauseToast(t.id)"
      @mouseleave="resumeToast(t.id)"
    >
      <!-- eslint-disable-next-line vue/no-v-html — 静态图标字典 -->
      <span class="toast-icon" v-html="ICONS[t.kind] || ICONS.info"></span>
      <span
        class="toast-text"
        :title="expanded.has(t.id) ? '' : t.text"
        :class="{ clickable: t.text.length > 90 }"
        @click="t.text.length > 90 && toggleExpand(t.id)"
      >{{ t.text }}</span>
      <button v-if="t.action" type="button" class="toast-action" @click="onAction(t)">
        {{ t.action.label }}
      </button>
      <button
        type="button"
        class="toast-close wcs-icon-btn sm"
        title="关闭"
        @click="dismissToast(t.id)"
      >
        <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M4.5 4.5l7 7M11.5 4.5l-7 7" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
        </svg>
      </button>
    </div>
  </div>
</template>

<style scoped>
.toast-icon {
  display: inline-flex;
  flex: none;
}
.toast-text {
  min-width: 0;
  overflow: hidden;
}
.wcs-toast.expandable .toast-text {
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  cursor: pointer;
}
.wcs-toast.expandable.expanded .toast-text {
  -webkit-line-clamp: unset;
  white-space: normal;
}
.toast-action {
  flex: none;
  padding: 2px 8px;
  border: 1px solid color-mix(in srgb, var(--wcs-alias-accent) 45%, transparent);
  border-radius: var(--wcs-specific-radius-btn);
  background: color-mix(in srgb, var(--wcs-alias-accent) 12%, transparent);
  color: var(--wcs-alias-accent);
  font-size: var(--wcs-text-12);
  cursor: pointer;
  white-space: nowrap;
}
.toast-action:hover {
  background: color-mix(in srgb, var(--wcs-alias-accent) 20%, transparent);
}
.toast-close {
  flex: none;
  opacity: 0.65;
}
.toast-close:hover {
  opacity: 1;
}
</style>
