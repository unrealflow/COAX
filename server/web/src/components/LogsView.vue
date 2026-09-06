<script setup lang="ts">
// 运行轨迹（Round-7：日志从 footer 小弹层升级为独立大页；对标 dsh web 轨迹页）：
// 顶栏 标题+计数 / 级别 chips / 搜索 / 自动滚动 / 导出 / 清空 / 返回；
// 正文 密集 mono 行 = HH:mm:ss.mmm + 级别 pill + 正文（err 行浅红底），
// 行级 hover 复制；吸底跟随 + 回底 FAB + 新行计数 pill。
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { clearLogs, store, toggleLogs } from '../stores/store';

const levelFilter = ref<'all' | 'info' | 'warn' | 'error'>('all');
const searchQuery = ref('');
const autoStick = ref(true);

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

const errCount = computed(() => store.logs.filter((l) => l.level === 'error').length);
const warnCount = computed(() => store.logs.filter((l) => l.level === 'warn').length);

function levelClass(level: string): string {
  return level === 'error' ? 'lv-error' : level === 'warn' ? 'lv-warn' : 'lv-info';
}
function levelTag(level: string): string {
  return level === 'error' ? 'ERR' : level === 'warn' ? 'WARN' : 'INFO';
}

/** 轨迹行时间戳：HH:mm:ss.mmm（dsh trace 语义，毫秒级排障）。 */
function fmtTimeMs(at: number): string {
  const d = new Date(at);
  const p = (v: number, w = 2) => String(v).padStart(w, '0');
  return `${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}.${p(d.getMilliseconds(), 3)}`;
}

// ── 吸底跟随 / 回底 ──────────────────────────────────────────────
const scroller = ref<HTMLElement | null>(null);
const stick = ref(true);
const newCount = ref(0);

function onScroll(): void {
  const el = scroller.value;
  if (!el) return;
  stick.value = el.scrollHeight - el.scrollTop - el.clientHeight < 32;
  if (stick.value) newCount.value = 0;
}

watch(
  () => store.logs.length,
  (len, prev) => {
    if (!stick.value && (prev ?? 0) < len) newCount.value += len - (prev ?? 0);
    if (autoStick.value && stick.value) {
      void nextTick(() => {
        const el = scroller.value;
        if (el) el.scrollTop = el.scrollHeight;
      });
    }
  },
);

// 打开页面 / 过滤变化 → 贴底
watch(
  () => [levelFilter.value, searchQuery.value] as const,
  () => {
    void nextTick(() => {
      const el = scroller.value;
      if (el && autoStick.value) el.scrollTop = el.scrollHeight;
    });
  },
);

function toBottom(): void {
  stick.value = true;
  newCount.value = 0;
  void nextTick(() => {
    const el = scroller.value;
    if (el) el.scrollTop = el.scrollHeight;
  });
}

// ── 行复制 / 导出 / 清空 ─────────────────────────────────────────
const copiedId = ref<number | null>(null);
let copiedTimer: number | null = null;
async function copyLine(id: number, message: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(message);
    copiedId.value = id;
    if (copiedTimer !== null) window.clearTimeout(copiedTimer);
    copiedTimer = window.setTimeout(() => (copiedId.value = null), 1200);
  } catch {
    /* clipboard 不可用时静默 */
  }
}
onBeforeUnmount(() => {
  if (copiedTimer !== null) window.clearTimeout(copiedTimer);
});

function exportLogs(): void {
  const lines = filteredLogs.value.map((l) => {
    const t = new Date(l.at).toISOString();
    return `[${t}] [${l.level}] ${l.message}`;
  });
  if (!lines.length) lines.push('(no logs)');
  const blob = new Blob([lines.join('\n')], { type: 'text/plain;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `coax-trace-${new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-')}.log`;
  a.click();
  URL.revokeObjectURL(url);
}

function onClear(): void {
  clearLogs();
  newCount.value = 0;
}

function onSearchKey(e: KeyboardEvent): void {
  if (e.key === 'Escape') {
    e.preventDefault();
    if (searchQuery.value) searchQuery.value = '';
    else toggleLogs(false);
  }
}

onMounted(() => {
  void nextTick(toBottom);
});
</script>

<template>
  <section class="trace-page" data-ds-part="trace">
    <div class="trace-head">
      <span class="trace-title">运行轨迹</span>
      <span class="trace-count">{{ store.logs.length }} 条<template v-if="errCount"> · <i class="cnt-err">{{ errCount }} 错误</i></template><template v-if="warnCount"> · <i class="cnt-warn">{{ warnCount }} 警告</i></template></span>
      <span class="spacer"></span>
      <button type="button" class="wcs-btn sm" title="导出当前过滤结果为 .log" @click="exportLogs">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 2.5v8M5 7.5l3 3 3-3M3 12.5h10" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg>
        导出
      </button>
      <button type="button" class="wcs-btn sm" title="清空本地日志缓冲" @click="onClear">清空</button>
      <button type="button" class="wcs-btn sm" title="返回会话（Esc）" @click="toggleLogs(false)">关闭</button>
    </div>
    <div class="trace-tools">
      <div class="trace-levels">
        <button
          v-for="lv in LEVELS"
          :key="lv.id"
          type="button"
          class="lv-chip"
          :class="{ active: levelFilter === lv.id }"
          @click="levelFilter = lv.id"
        >{{ lv.label }}</button>
      </div>
      <input
        v-model="searchQuery"
        type="search"
        class="trace-search"
        placeholder="搜索轨迹…（Esc 清空 / 关闭）"
        @keydown="onSearchKey"
      />
      <button
        type="button"
        class="lv-chip"
        :class="{ active: autoStick }"
        :title="autoStick ? '自动滚动：开（新日志贴底）' : '自动滚动：关'"
        @click="autoStick = !autoStick"
      >自动滚动</button>
    </div>
    <div ref="scroller" class="trace-body" role="log" aria-label="运行轨迹日志" @scroll.passive="onScroll">
      <div v-if="!store.logs.length" class="wcs-empty trace-empty">
        <div>暂无日志</div>
        <div class="dim">server 事件（连接 / worker 生命周期 / workflow）会实时出现在这里</div>
      </div>
      <div v-else-if="!filteredLogs.length" class="wcs-empty trace-empty">
        <div>无匹配日志</div>
        <div class="dim">调整级别筛选或搜索词</div>
      </div>
      <div
        v-for="l in filteredLogs"
        :key="l.id"
        class="trace-line"
        :class="levelClass(l.level)"
      >
        <span class="trace-time wcs-mono">{{ fmtTimeMs(l.at) }}</span>
        <span class="trace-level" :class="levelClass(l.level)">{{ levelTag(l.level) }}</span>
        <span class="trace-msg">{{ l.message }}</span>
        <button
          type="button"
          class="trace-copy"
          :class="{ done: copiedId === l.id }"
          title="复制该行"
          @click="copyLine(l.id, l.message)"
        >
          <svg v-if="copiedId === l.id" width="11" height="11" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M3.5 8.5l3 3 6-6.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>
          <svg v-else width="11" height="11" viewBox="0 0 16 16" fill="none" aria-hidden="true"><rect x="5.5" y="5.5" width="8" height="8" rx="1.5" stroke="currentColor" stroke-width="1.4"/><path d="M10.5 5.5v-2a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2" stroke="currentColor" stroke-width="1.4"/></svg>
        </button>
      </div>
      <div class="trace-pad"></div>
    </div>
    <button
      v-if="newCount > 0 || !stick"
      type="button"
      class="trace-fab"
      :title="newCount > 0 ? `${newCount} 条新日志，回到底部` : '滚动到底部'"
      @click="toBottom"
    >
      <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M4 6.25L8 10.25l4-4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/></svg>
      <span v-if="newCount > 0" class="fab-count">{{ newCount }}</span>
    </button>
  </section>
</template>

<style scoped>
.trace-page {
  position: relative;
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
.trace-head {
  flex: none;
  min-height: 48px;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 16px;
  border-bottom: 1px solid var(--wcs-alias-line);
}
.trace-title {
  font-size: var(--wcs-text-14);
  font-weight: 500;
}
.trace-count {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
  font-variant-numeric: tabular-nums;
}
.trace-count .cnt-err {
  font-style: normal;
  color: var(--wcs-alias-err);
}
.trace-count .cnt-warn {
  font-style: normal;
  color: var(--wcs-alias-warn);
}
.spacer {
  flex: 1;
}
.trace-tools {
  flex: none;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 16px;
  border-bottom: 1px solid var(--wcs-alias-line);
}
.trace-levels {
  display: flex;
  gap: 4px;
  flex: none;
}
.lv-chip {
  height: 24px;
  padding: 0 10px;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-btn);
  background: transparent;
  color: var(--wcs-alias-fg-muted);
  font-size: var(--wcs-text-12);
  cursor: pointer;
  white-space: nowrap;
  display: inline-flex;
  align-items: center;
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
.trace-search {
  flex: 1;
  min-width: 0;
  height: 28px;
  padding: 0 10px;
  font-size: var(--wcs-text-12);
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-panel);
  color: var(--wcs-alias-fg);
  outline: none;
}
.trace-search:focus {
  border-color: var(--wcs-alias-accent);
}
.trace-body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 6px 0 0;
  background: var(--wcs-alias-bg);
}
.trace-empty {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 48px 16px;
  text-align: center;
}
.trace-empty .dim {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-faint);
}
/* 密集轨迹行：时间戳 mono + 级别 pill + 正文；err 行浅红底 */
.trace-line {
  display: flex;
  align-items: baseline;
  gap: 8px;
  padding: 2px 16px;
  font-size: var(--wcs-text-12);
  border-left: 2px solid transparent;
}
.trace-line:hover {
  background: var(--wcs-alias-hover);
}
.trace-line.lv-error {
  background: color-mix(in srgb, var(--wcs-alias-err) 7%, transparent);
  border-left-color: var(--wcs-alias-err);
}
.trace-line.lv-warn {
  border-left-color: color-mix(in srgb, var(--wcs-alias-warn) 60%, transparent);
}
.trace-time {
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
  font-variant-numeric: tabular-nums;
}
.trace-level {
  flex: none;
  width: 38px;
  text-align: center;
  font-size: var(--wcs-text-10);
  font-weight: 600;
  letter-spacing: 0.04em;
  line-height: 15px;
  border-radius: var(--wcs-specific-radius-btn);
}
.trace-level.lv-info {
  color: var(--wcs-alias-fg-muted);
  background: color-mix(in srgb, var(--wcs-alias-fg) 8%, transparent);
}
.trace-level.lv-warn {
  color: var(--wcs-alias-warn);
  background: color-mix(in srgb, var(--wcs-alias-warn) 14%, transparent);
}
.trace-level.lv-error {
  color: var(--wcs-alias-err);
  background: color-mix(in srgb, var(--wcs-alias-err) 14%, transparent);
}
.trace-msg {
  flex: 1;
  min-width: 0;
  word-break: break-all;
  color: var(--wcs-alias-fg);
  white-space: pre-wrap;
}
.trace-copy {
  flex: none;
  width: 18px;
  height: 18px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  align-self: center;
  border: none;
  border-radius: var(--wcs-specific-radius-btn);
  background: transparent;
  color: var(--wcs-alias-fg-faint);
  cursor: pointer;
  opacity: 0;
}
.trace-line:hover .trace-copy,
.trace-copy:focus-visible,
.trace-copy.done {
  opacity: 1;
}
.trace-copy:hover {
  background: var(--wcs-alias-active);
  color: var(--wcs-alias-fg);
}
.trace-copy.done {
  color: var(--wcs-alias-ok);
}
.trace-pad {
  height: 12px;
  flex: none;
}
.trace-fab {
  position: absolute;
  right: 24px;
  bottom: 16px;
  height: 30px;
  padding: 0 12px;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  border-radius: var(--wcs-specific-radius-btn);
  border: 1px solid var(--wcs-alias-line-strong);
  background: var(--wcs-alias-panel);
  color: var(--wcs-alias-fg);
  font-size: var(--wcs-text-12);
  cursor: pointer;
  box-shadow: var(--wcs-alias-shadow-menu);
  z-index: 10;
}
.trace-fab:hover {
  border-color: var(--wcs-alias-accent);
  color: var(--wcs-alias-accent);
}
.fab-count {
  font-variant-numeric: tabular-nums;
  font-weight: 500;
}
</style>
