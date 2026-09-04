<script setup lang="ts">
// 权限请求卡片（Cindy 语义：composer 上的选择，不是染色横幅）：
// 主区顶部 12px 卡片，左 锁标 + 工具名 13/500，右 批准 pill + 拒绝 描边；多条堆叠 gap 8。
// B11：等待时长（每秒刷新）+ 提交中/失败重试态。
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { PendingPermissionInfo } from '../api/types';
import { findWorker, respondPermission, selectWorker, store } from '../stores/store';
import { fmtDuration } from '../util/format';

const pending = computed(() => store.pending.permissions);

function workerLabel(p: PendingPermissionInfo): string {
  return findWorker(p.workerId)?.label || p.workerId;
}

function jump(p: PendingPermissionInfo): void {
  selectWorker(p.workerId);
}

// ── B11：等待时长 / 提交中 / 失败重试 ──
const now = ref(Date.now());
/** 请求到达本地的时间戳（首次见到的 requestId 记录，用于等待时长）。 */
const arrivedAt = new Map<string, number>();
/** 正在提交的 requestId（按钮禁用 + 文案）。 */
const submitting = ref<Set<string>>(new Set());
/** 响应失败的 requestId → 错误信息（显示重试）。 */
const failed = ref<Record<string, string>>({});
/** 最近一次尝试的操作（optionId 或 null=拒绝），失败后「重试」复用。 */
const lastAttempt = ref<Record<string, string | null>>({});

watch(
  pending,
  (list) => {
    for (const p of list) {
      if (!arrivedAt.has(p.requestId)) arrivedAt.set(p.requestId, Date.now());
    }
    // 已解决（移出列表）的请求清理本地状态
    const live = new Set(list.map((p) => p.requestId));
    for (const id of [...arrivedAt.keys()]) if (!live.has(id)) arrivedAt.delete(id);
    for (const id of [...submitting.value]) if (!live.has(id)) submitting.value.delete(id);
    for (const id of Object.keys(failed.value)) if (!live.has(id)) delete failed.value[id];
    for (const id of Object.keys(lastAttempt.value)) if (!live.has(id)) delete lastAttempt.value[id];
  },
  { immediate: true },
);

let timer = 0;
onMounted(() => {
  timer = window.setInterval(() => {
    now.value = Date.now();
  }, 1000);
});
onBeforeUnmount(() => window.clearInterval(timer));

function waitText(p: PendingPermissionInfo): string {
  const at = arrivedAt.get(p.requestId);
  if (!at) return '';
  return `已等待 ${fmtDuration(now.value - at)}`;
}

async function respond(p: PendingPermissionInfo, optionId: string | null): Promise<void> {
  if (submitting.value.has(p.requestId)) return;
  submitting.value.add(p.requestId);
  failed.value = { ...failed.value, [p.requestId]: '' };
  lastAttempt.value = { ...lastAttempt.value, [p.requestId]: optionId };
  const ok = await respondPermission(p.requestId, optionId);
  if (!ok) failed.value = { ...failed.value, [p.requestId]: '响应失败，请重试' };
  submitting.value.delete(p.requestId);
  submitting.value = new Set(submitting.value);
}

/** R3-P1-1：agent 可能下发英文 Allow/Deny/Approve — 显示层本地化。 */
function optionLabel(label: string | undefined, id: string): string {
  const raw = (label || id || '').trim();
  const s = raw.toLowerCase().replace(/[_-]+/g, ' ');
  if (s === 'approve' || s === 'allow' || s === 'allow once' || s === 'allow-once') return '批准';
  if (s === 'deny' || s === 'reject' || s === 'cancel') return '拒绝';
  if (s.includes('allow') && s.includes('always')) return '始终允许';
  if (s.includes('allow') && s.includes('session')) return '本次会话允许';
  if (s.startsWith('allow')) return '批准';
  if (s.startsWith('deny') || s.startsWith('reject')) return '拒绝';
  return raw || id;
}
</script>

<template>
  <div v-if="pending.length" class="perm-list">
    <div v-for="p in pending" :key="p.requestId" class="perm-card" :class="{ failed: !!failed[p.requestId] }">
      <span class="perm-lock" aria-hidden="true">
        <svg width="16" height="16" viewBox="0 0 16 16" fill="none">
          <rect x="3.5" y="7" width="9" height="6.5" rx="1.5" stroke="currentColor" stroke-width="1.4" />
          <path d="M5.5 7V5.5a2.5 2.5 0 0 1 5 0V7" stroke="currentColor" stroke-width="1.4" />
        </svg>
      </span>
      <div class="perm-main">
        <div class="perm-title">
          <span class="perm-tool">{{ p.toolName }}</span>
          <button type="button" class="perm-worker" title="聚焦该 Worker" @click="jump(p)">
            {{ workerLabel(p) }}
          </button>
          <!-- B11：等待时长（每秒刷新） -->
          <span class="perm-wait" :class="{ err: !!failed[p.requestId] }">
            {{ failed[p.requestId] || waitText(p) }}
          </span>
        </div>
        <div v-if="p.description" class="perm-desc">{{ p.description }}</div>
      </div>
      <div class="perm-actions">
        <template v-if="!failed[p.requestId]">
          <button
            v-for="opt in p.options"
            :key="opt.id"
            type="button"
            class="wcs-btn primary sm"
            :disabled="submitting.has(p.requestId)"
            @click="respond(p, opt.id)"
          >
            {{ optionLabel(opt.label, opt.id) }}
          </button>
          <button
            type="button"
            class="wcs-btn danger sm"
            :disabled="submitting.has(p.requestId)"
            @click="respond(p, null)"
          >
            拒绝
          </button>
        </template>
        <!-- B11：失败重试（重试最近一次操作；请求仍挂起） -->
        <template v-else>
          <button
            type="button"
            class="wcs-btn primary sm"
            :disabled="submitting.has(p.requestId)"
            @click="respond(p, lastAttempt[p.requestId] ?? null)"
          >
            重试
          </button>
        </template>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* 12px 卡片堆叠，宽随阅读列 */
.perm-list {
  flex: none;
  width: min(100% - 48px, 800px);
  margin: 0 auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 12px 0 0;
}
.perm-card {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 10px 14px;
  border: 1px solid color-mix(in srgb, var(--wcs-alias-amber) 45%, transparent);
  border-radius: var(--wcs-specific-radius-card);
  background: var(--wcs-alias-panel);
}
.perm-card.failed {
  border-color: color-mix(in srgb, var(--wcs-alias-err) 50%, transparent);
}
.perm-lock {
  color: var(--wcs-alias-amber);
  flex: none;
  display: inline-flex;
}
.perm-main {
  flex: 1;
  min-width: 0;
}
.perm-title {
  display: flex;
  align-items: baseline;
  gap: 8px;
  font-size: var(--wcs-text-13);
  min-width: 0;
}
.perm-tool {
  font-weight: 500;
  color: var(--wcs-alias-fg);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.perm-worker {
  color: var(--wcs-alias-fg-dim);
  font-size: var(--wcs-text-12);
  white-space: nowrap;
}
.perm-worker:hover {
  color: var(--wcs-alias-fg);
  text-decoration: underline;
}
/* B11：等待时长（右上角，灰字；失败红字） */
.perm-wait {
  margin-left: auto;
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-faint);
  white-space: nowrap;
}
.perm-wait.err {
  color: var(--wcs-alias-err);
}
.perm-desc {
  font-size: var(--wcs-text-12);
  line-height: 1.5;
  color: var(--wcs-alias-fg-muted);
  white-space: pre-wrap;
  word-break: break-all;
  max-height: 54px;
  overflow: auto;
  margin-top: 2px;
}
.perm-actions {
  display: flex;
  gap: 6px;
  flex-wrap: wrap;
  justify-content: flex-end;
  flex: none;
  max-width: 50%;
}
</style>
