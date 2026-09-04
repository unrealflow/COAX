<script setup lang="ts">
// changes bar（A3）：worker 直写文件列表（writtenFiles）→ 可展开 diff 变更卡。
// 每文件：行数徽章（+added/-removed）+ 内联 diff（ctx/add/del 着色）+ 打开/复制/还原。
// 不再截断（.slice(-12) 移除）——写入量由容器滚动承载。
import { computed, ref } from 'vue';
import type { FileDiffResult, WorkerUiEntry } from '../api/types';
import { confirmModal, dismissWrites, openDiff, openFile, revertAllWrites, revertFile } from '../stores/store';
import { pathBasename } from '../util/format';

const props = defineProps<{ worker: WorkerUiEntry }>();

const files = computed(() => (props.worker.writtenFiles || []).slice().reverse());

/** 已展开/已加载 diff 的路径 → 结果。 */
const diffs = ref<Record<string, FileDiffResult | null>>({});
/** 正在请求 diff 的路径集合（防重复请求）。 */
const loading = ref<Record<string, boolean>>({});

const diffCount = (p: string): { added: number; removed: number } => {
  const d = diffs.value[p];
  return { added: d?.added ?? 0, removed: d?.removed ?? 0 };
};

async function toggleDiff(f: { path: string }): Promise<void> {
  const p = f.path;
  if (diffs.value[p] !== undefined) {
    // 已加载 → 折叠
    const next = { ...diffs.value };
    delete next[p];
    diffs.value = next;
    return;
  }
  if (loading.value[p]) return;
  loading.value = { ...loading.value, [p]: true };
  const res = await openDiff(props.worker.workerId, p, props.worker.workspaceId);
  diffs.value = { ...diffs.value, [p]: res };
  loading.value = { ...loading.value, [p]: false };
}

async function onRevert(f: { path: string }): Promise<void> {
  const ok = await revertFile(props.worker.workerId, f.path);
  if (ok) {
    const next = { ...diffs.value };
    delete next[f.path];
    diffs.value = next;
  }
}

async function onCopy(f: { path: string }): Promise<void> {
  try {
    await navigator.clipboard.writeText(f.path);
  } catch {
    /* clipboard 不可用时静默 */
  }
}

/** R3-P0-3：全部保留 — 清 banner，磁盘改动保留。 */
async function onKeepAll(): Promise<void> {
  const ok = await dismissWrites(props.worker.workerId);
  if (ok) diffs.value = {};
}

/** R3-P0-3：全部还原 — 确认后 revert_all。 */
function onUndoAll(): void {
  const n = (props.worker.writtenFiles || []).length;
  confirmModal(
    '全部还原',
    `将还原本轮写入的 ${n} 个文件到改动前基线（新增文件会删除）。确定继续？`,
    () => {
      void (async () => {
        const ok = await revertAllWrites(props.worker.workerId);
        if (ok) diffs.value = {};
      })();
    },
    { danger: true, confirmText: '全部还原' },
  );
}
</script>

<template>
  <div v-if="files.length" class="changes-bar">
    <div class="changes-head">
      <span class="changes-title">写入 {{ (worker.writtenFiles || []).length }} 个文件</span>
      <div class="changes-bulk">
        <button type="button" class="change-act" title="保留全部改动并关闭列表" @click="onKeepAll">全部保留</button>
        <button type="button" class="change-act danger" title="还原全部文件到改动前基线" @click="onUndoAll">全部还原</button>
      </div>
    </div>
    <div v-for="f in files" :key="f.path" class="change-card" :class="{ open: diffs[f.path] !== undefined }">
      <div class="change-head">
        <button type="button" class="change-name" :title="f.path" @click="toggleDiff(f)">
          <svg
            class="change-chev"
            :class="{ up: diffs[f.path] !== undefined }"
            width="10"
            height="10"
            viewBox="0 0 16 16"
            fill="none"
            aria-hidden="true"
          >
            <path d="M4 6l4 4 4-4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
          <span class="change-basename">{{ pathBasename(f.path) }}</span>
          <span v-if="loading[f.path]" class="change-meta">…</span>
          <span v-else-if="diffs[f.path]" class="change-delta">
            <span class="delta-add">+{{ diffCount(f.path).added }}</span>
            <span class="delta-del">-{{ diffCount(f.path).removed }}</span>
          </span>
        </button>
        <div class="change-actions">
          <button type="button" class="change-act" title="在编辑器打开" @click="openFile(f.path, worker.workspaceId)">打开</button>
          <button type="button" class="change-act" title="复制路径" @click="onCopy(f)">复制</button>
          <button type="button" class="change-act danger" title="还原到改动前基线" @click="onRevert(f)">还原</button>
        </div>
      </div>
      <div v-if="diffs[f.path]" class="change-diff">
        <div v-if="diffs[f.path]?.hasBaseline === false" class="change-diff-empty">（无基线：agent 未写过此文件）</div>
        <div v-else-if="!diffs[f.path]?.hunks?.length" class="change-diff-empty">（无差异）</div>
        <template v-else>
          <div v-for="(hunk, i) in diffs[f.path]?.hunks || []" :key="i" class="diff-hunk">
            <div
              v-for="(ln, j) in hunk.lines"
              :key="j"
              class="diff-line wcs-mono"
              :class="`dl-${ln.type}`"
            >
              <span class="diff-sign">{{ ln.type === 'add' ? '+' : ln.type === 'del' ? '-' : ' ' }}</span>
              <span class="diff-text">{{ ln.text }}</span>
            </div>
          </div>
        </template>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* 随阅读列宽 */
.changes-bar {
  flex: none;
  width: min(100% - 48px, 800px);
  margin: 0 auto;
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 10px 0 0;
  min-height: 26px;
}
.changes-head {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}
.changes-title {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  white-space: nowrap;
  flex: none;
}
.changes-bulk {
  display: flex;
  align-items: center;
  gap: 2px;
  margin-left: auto;
  flex: none;
}
.change-card {
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-card);
  background: var(--wcs-specific-tool-bg);
  overflow: hidden;
}
.change-card.open {
  border-color: var(--wcs-alias-line-strong);
}
.change-head {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 2px 8px;
  min-width: 0;
}
.change-name {
  display: flex;
  align-items: center;
  gap: 6px;
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-accent);
  background: transparent;
  border: none;
  cursor: pointer;
  padding: 4px 0;
  text-align: left;
}
.change-name:hover .change-basename {
  text-decoration: underline;
}
.change-chev {
  flex: none;
  color: var(--wcs-alias-fg-faint);
  transition: transform var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.change-chev.up {
  transform: rotate(180deg);
}
.change-basename {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.change-meta {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
}
.change-delta {
  display: inline-flex;
  gap: 6px;
  font-size: var(--wcs-text-11);
  font-weight: 600;
  flex: none;
}
.delta-add {
  color: var(--wcs-alias-ok);
}
.delta-del {
  color: var(--wcs-alias-err);
}
.change-actions {
  display: flex;
  align-items: center;
  gap: 2px;
  flex: none;
}
.change-act {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  background: transparent;
  border: none;
  border-radius: var(--wcs-specific-radius-btn);
  padding: 2px 8px;
  cursor: pointer;
}
.change-act:hover {
  background: var(--wcs-alias-hover);
  color: var(--wcs-alias-fg);
}
.change-act.danger:hover {
  color: var(--wcs-alias-err);
}
.change-diff {
  border-top: 1px dashed var(--wcs-alias-line);
  max-height: 320px;
  overflow: auto;
  padding: 4px 0;
  scrollbar-width: thin;
}
.change-diff-empty {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  padding: 6px 12px;
}
.diff-hunk + .diff-hunk {
  border-top: 1px solid var(--wcs-alias-line);
  margin-top: 4px;
}
.diff-line {
  display: flex;
  gap: 8px;
  font-size: var(--wcs-text-11);
  line-height: 1.5;
  padding: 0 12px;
  white-space: pre;
}
.diff-line.dl-add {
  background: color-mix(in srgb, var(--wcs-alias-ok) 12%, transparent);
  color: var(--wcs-alias-ok);
}
.diff-line.dl-del {
  background: color-mix(in srgb, var(--wcs-alias-err) 12%, transparent);
  color: var(--wcs-alias-err);
}
.diff-line.dl-ctx {
  color: var(--wcs-alias-fg-dim);
}
.diff-sign {
  flex: none;
  width: 12px;
  text-align: center;
  user-select: none;
}
.diff-text {
  overflow: hidden;
  text-overflow: ellipsis;
  min-width: 0;
}
</style>
