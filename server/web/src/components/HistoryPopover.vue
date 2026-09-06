<script setup lang="ts">
// Session history popover：客户端搜索过滤 + 「加载更多」游标 + 加载会话。
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import type { SessionListEntry } from '../api/types';
import { listSessions, loadHistorySession, toastError } from '../stores/store';

const emit = defineEmits<{ (e: 'close'): void }>();

const entries = ref<SessionListEntry[]>([]);
const activeId = ref('');
const hasMore = ref(false);
const nextCursor = ref<string | undefined>(undefined);
const loading = ref(false);
const loadFailed = ref(false);
/** undefined = 未知；false = agent 不支持；true = 支持（可为空）。 */
const supported = ref<boolean | undefined>(undefined);
const query = ref('');
const root = ref<HTMLElement | null>(null);

const filtered = computed(() => {
  const q = query.value.trim().toLowerCase();
  if (!q) return entries.value;
  return entries.value.filter((e) => {
    const title = String(e.title || '').toLowerCase();
    const sid = String(e.sessionId || '').toLowerCase();
    return title.includes(q) || sid.includes(q);
  });
});

function titleOf(e: SessionListEntry): string {
  return e.title || e.sessionId || '（无标题）';
}

function timeOf(e: SessionListEntry): string {
  const at = e.updatedAt ?? e.modifiedAt ?? e.createdAt;
  if (!at) return '';
  const d = new Date(at < 1e12 ? at * 1000 : at);
  const p = (v: number) => String(v).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`;
}

async function load(cursor?: string): Promise<void> {
  loading.value = true;
  if (!cursor) loadFailed.value = false;
  try {
    const res = await listSessions(cursor);
    if (cursor) entries.value = [...entries.value, ...(res.entries || [])];
    else entries.value = res.entries || [];
    activeId.value = res.activeId || activeId.value;
    hasMore.value = !!res.hasMore;
    nextCursor.value = res.nextCursor;
    // R4-P0-4：Supported=false → 不支持；缺省/true → 真空或有数据
    if (typeof res.supported === 'boolean') supported.value = res.supported;
    else if (!cursor) supported.value = true;
    loadFailed.value = false;
  } catch (e) {
    toastError(e, '会话列表加载失败');
    if (!cursor) {
      loadFailed.value = true;
      entries.value = [];
    }
  } finally {
    loading.value = false;
  }
}

function loadMore(): void {
  if (nextCursor.value) void load(nextCursor.value);
}

function choose(e: SessionListEntry): void {
  void loadHistorySession(e.sessionId);
  emit('close');
}

function onDocMousedown(ev: MouseEvent): void {
  if (root.value && !root.value.contains(ev.target as Node)) emit('close');
}

/** ↑↓ 键盘导航（ChatACP historyKeyNav 对齐）：输入框 ↓ 进列表，行 ↑ 回输入框。 */
function onKeyNav(ev: KeyboardEvent): void {
  if (ev.key !== 'ArrowDown' && ev.key !== 'ArrowUp') return;
  const rows = Array.from(root.value?.querySelectorAll<HTMLButtonElement>('.history-item') ?? []);
  if (!rows.length) return;
  const idx = rows.indexOf(document.activeElement as HTMLButtonElement);
  if (ev.key === 'ArrowDown') {
    ev.preventDefault();
    rows[Math.min(rows.length - 1, Math.max(idx, -1) + 1)]?.focus();
  } else if (idx === 0) {
    ev.preventDefault();
    root.value?.querySelector<HTMLInputElement>('.history-search')?.focus();
  } else if (idx > 0) {
    ev.preventDefault();
    rows[idx - 1]?.focus();
  }
}

onMounted(() => {
  document.addEventListener('mousedown', onDocMousedown);
  void load();
});
onBeforeUnmount(() => document.removeEventListener('mousedown', onDocMousedown));
</script>

<template>
  <div ref="root" class="history-pop" @keydown="onKeyNav">
    <div class="history-head">
      <strong>会话历史</strong>
      <input v-model="query" type="search" placeholder="搜索标题…" class="history-search" />
      <button type="button" class="wcs-icon-btn" title="关闭" @click="emit('close')">
        <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M4.5 4.5l7 7M11.5 4.5l-7 7" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
        </svg>
      </button>
    </div>
    <div class="history-list">
      <div v-if="!filtered.length && !loading" class="wcs-empty history-empty">
        <template v-if="query">无匹配会话</template>
        <template v-else-if="loadFailed">
          <div>加载失败</div>
        </template>
        <template v-else-if="supported === false">
          <div>当前 Agent 不支持会话历史</div>
        </template>
        <template v-else>
          <div>暂无历史会话</div>
          <div class="history-empty-hint">发送第一条消息后会出现在这里</div>
        </template>
      </div>
      <button
        v-for="e in filtered"
        :key="e.sessionId"
        type="button"
        class="history-item"
        :class="{ active: e.sessionId === activeId }"
        @click="choose(e)"
      >
        <span class="hi-title">{{ titleOf(e) }}</span>
        <span class="hi-time wcs-mono">{{ timeOf(e) }}</span>
      </button>
    </div>
    <button v-if="hasMore" type="button" class="wcs-btn sm history-more" :disabled="loading" @click="loadMore">
      {{ loading ? '加载中…' : '加载更多' }}
    </button>
  </div>
</template>

<style scoped>
.history-pop {
  position: absolute;
  top: calc(100% + 6px);
  right: 10px;
  width: 340px;
  max-width: calc(100vw - 80px);
  display: flex;
  flex-direction: column;
  background: var(--wcs-specific-popover-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-menu);
  z-index: 130;
  overflow: hidden;
}
.history-head {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 12px 6px;
  border-bottom: 1px solid var(--wcs-alias-line);
  font-size: var(--wcs-text-13);
}
.history-head strong {
  flex: none;
  font-weight: 500;
}
.history-search {
  flex: 1;
  min-width: 0;
  height: 28px;
  font-size: var(--wcs-text-12);
}
.history-list {
  max-height: 300px;
  overflow: auto;
  padding: 6px;
}
.history-item {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 6px 10px;
  border-radius: var(--wcs-specific-radius-control);
  text-align: left;
}
.history-item:hover {
  background: var(--wcs-specific-row-hover);
}
.history-item.active {
  background: var(--wcs-alias-chip);
}
.hi-title {
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-13);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.hi-time {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
  flex: none;
}
.history-more {
  margin: 6px 10px;
  justify-content: center;
}
.history-empty {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 18px 12px;
  text-align: center;
  color: var(--wcs-alias-fg-dim);
  font-size: var(--wcs-text-12);
}
.history-empty-hint {
  color: var(--wcs-alias-fg-faint);
  font-size: var(--wcs-text-11);
  line-height: 1.4;
}
</style>
