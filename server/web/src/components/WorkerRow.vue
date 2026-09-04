<script setup lang="ts">
// Worker 列表行（ChatACP 两行结构：名 / agent·duty·状态徽章；Cindy 低彩）：
// 行高约 44 两行；选中 chip 填充；busy = 呼吸点；PID/内存不进 UI（tooltip）；
// 行上最多一颗状态徽章（待授权优先）；notify 缩写进 tooltip。
// B5：pin 图标 + 右键菜单（置顶切换/重命名/复制 WorkerId/新建对话/删除）。
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import type { WorkerUiEntry } from '../api/types';
import { dutyClass, dutyDotClass, dutyShort, fmtBytes, fmtRelative, monogram, notifyBadgeText, notifyBadgeTitle, workerDotState } from '../util/format';
import {
  confirmModal,
  isWorkerPinned,
  newSessionHere,
  promptModal,
  renameWorker,
  selectWorker,
  stopWorker,
  store,
  toast,
  toggleWorkerPin,
} from '../stores/store';

const props = defineProps<{ worker: WorkerUiEntry }>();

const dotState = computed(() => workerDotState(props.worker));
const attention = computed(() => !!store.attention[props.worker.workerId]);
const pinned = computed(() => isWorkerPinned(props.worker.workerId));
/** D8：monogram 头像（hub 琥珀字；busy/permission/starting 状态点叠层）。 */
const initials = computed(() => monogram(props.worker.label, props.worker.agentName));
const avatarState = computed(() => dotState.value);

const notifyText = computed(() =>
  props.worker.notifyEnabled || props.worker.notifyPending || props.worker.notifyMode
    ? notifyBadgeText(props.worker)
    : '',
);
// B13：最近活跃相对时间（lastActiveAt）
const recentActive = computed(() => fmtRelative(props.worker.lastActiveAt));
const rowTitle = computed(() => {
  const w = props.worker;
  const bits = [`${w.label || w.agentName}`, w.agentName, w.duty];
  if (w.busy) bits.push('运行中');
  if (notifyText.value) bits.push(notifyBadgeTitle(props.worker));
  if (w.modelId) bits.push(w.modelId);
  // R4-P0-2：有 metrics 时附加 PID · CPU% · mem · 运行 Xs（无 metrics 保持安静）
  const m = store.metrics[w.workerId];
  if (m) {
    if (m.pid != null) bits.push(`PID ${m.pid}`);
    if (typeof m.cpuPercent === 'number') bits.push(`${m.cpuPercent.toFixed(m.cpuPercent < 10 ? 1 : 0)}%`);
    const mem = fmtBytes(m.memBytes);
    if (mem) bits.push(mem);
    if (typeof m.uptime === 'number' && m.uptime >= 0) bits.push(`运行 ${Math.max(0, Math.floor(m.uptime))}s`);
  }
  return bits.filter(Boolean).join(' · ');
});

// ── B5：右键菜单 ──
const menuOpen = ref(false);
const menuX = ref(0);
const menuY = ref(0);
const menuRoot = ref<HTMLElement | null>(null);

function openMenu(e: MouseEvent): void {
  e.preventDefault();
  e.stopPropagation();
  const w = props.worker;
  if (!w) return;
  // 菜单定位在鼠标处，视口边缘翻转
  const mw = 176;
  const mh = 5 * 30 + 12;
  menuX.value = Math.min(e.clientX, window.innerWidth - mw - 8);
  menuY.value = Math.min(e.clientY, window.innerHeight - mh - 8);
  menuOpen.value = true;
}

function closeMenu(): void {
  menuOpen.value = false;
}

function onDocMouseDown(e: MouseEvent): void {
  if (menuRoot.value && !menuRoot.value.contains(e.target as Node)) closeMenu();
}

function onDocKey(e: KeyboardEvent): void {
  if (e.key === 'Escape') closeMenu();
}

onMounted(() => {
  document.addEventListener('mousedown', onDocMouseDown);
  document.addEventListener('keydown', onDocKey);
});
onBeforeUnmount(() => {
  document.removeEventListener('mousedown', onDocMouseDown);
  document.removeEventListener('keydown', onDocKey);
});

function togglePin(): void {
  toggleWorkerPin(props.worker.workerId);
  closeMenu();
}

function rename(): void {
  closeMenu();
  promptModal('重命名 Worker', (v) => void renameWorker(props.worker.workerId, v), {
    label: '名称',
    value: props.worker.label || props.worker.agentName,
    placeholder: '输入新名称',
  });
}

function copyId(): void {
  closeMenu();
  void navigator.clipboard
    .writeText(props.worker.workerId)
    .then(() => toast('WorkerId 已复制'))
    .catch(() => toast('复制失败', 'error'));
}

function newSession(): void {
  closeMenu();
  selectWorker(props.worker.workerId);
  confirmModal(
    '新建对话',
    `将在同一进程为「${props.worker.label}」新建对话：当前会话消息被清空、通知开关重置。确定继续？`,
    () => void newSessionHere(),
    { confirmText: '新建对话' },
  );
}

function remove(): void {
  closeMenu();
  const w = props.worker;
  if (w.busy) {
    confirmModal(
      '删除 Worker',
      `「${w.label}」正在运行。强制删除将立即终止其进程树（含子进程），未完成回合被取消。\n此操作不可逆。确定强制删除？`,
      () => stopWorker(w.workerId, true),
      { danger: true, confirmText: '强制删除（不可逆）' },
    );
  } else {
    confirmModal(
      '删除 Worker',
      `将删除「${w.label}」并终止其 Agent 进程，此操作不可逆。确定删除？`,
      () => stopWorker(w.workerId, false),
      { danger: true, confirmText: '删除（不可逆）' },
    );
  }
}
</script>

<template>
  <button
    type="button"
    class="worker-row"
    :class="{ active: worker.workerId === store.selectedWorkerId, pinned }"
    :data-status="dotState"
    :title="rowTitle"
    @click="selectWorker(worker.workerId)"
    @contextmenu="openMenu"
  >
    <!-- D8：monogram 头像 + 状态点叠层（idle 无点保持安静） -->
    <span class="row-avatar" :class="{ hub: worker.role === 'hub', err: avatarState === 'error' }">
      <span class="avatar-txt">{{ initials }}</span>
      <span
        v-if="avatarState === 'running' || avatarState === 'permission' || avatarState === 'starting' || avatarState === 'error'"
        class="wcs-dot avatar-dot"
        :class="avatarState"
        :title="avatarState === 'permission' ? '待授权' : avatarState === 'error' ? '进程错误' : avatarState === 'starting' ? '启动中' : '运行中'"
      ></span>
    </span>
    <span class="row-main">
      <span class="row-line1">
        <span class="row-label">{{ worker.label || worker.agentName }}</span>
        <svg v-if="pinned" class="row-pin" width="11" height="11" viewBox="0 0 16 16" fill="none" aria-hidden="true" title="已置顶">
          <path d="M9.5 2l4.5 4.5-3.2 1.2L8 12.5 3.5 8l4.8-2.8L9.5 2z" stroke="currentColor" stroke-width="1.4" stroke-linejoin="round" />
          <path d="M3.5 8l-1.3 4.8L7 11.5" stroke="currentColor" stroke-width="1.4" stroke-linejoin="round" />
        </svg>
        <span v-if="attention" class="wcs-dot attention" title="已完成（未查看）"></span>
      </span>
      <span class="row-line2">
        <span class="row-agent">{{ worker.agentName }}</span>
        <span v-if="worker.role === 'hub'" class="wcs-badge role-hub" title="Primary 会话">HUB</span>
        <span v-else class="wcs-badge" :class="dutyClass(worker.duty)" :title="worker.duty">
          <!-- T14：duty 身份色点（克制锚点：designer 蓝 / developer 绿 / reviewer 紫 / d+r 琥珀） -->
          <span class="duty-dot" :class="dutyDotClass(worker.duty)"></span>{{ dutyShort(worker.duty) }}
        </span>
        <!-- B13：notify 徽章（P/N）渲染（原仅 tooltip） -->
        <span v-if="notifyText" class="wcs-badge notify" :title="notifyBadgeTitle(worker)">{{ notifyText }}</span>
        <!-- 行上最多一颗状态徽章：待授权优先于运行（busy 由左侧呼吸点表达） -->
        <span v-if="worker.pendingPermission" class="wcs-badge pending-perm" title="等待权限审批">待授权</span>
        <!-- B13：最近活跃相对时间 -->
        <span v-if="recentActive" class="row-active">{{ recentActive }}</span>
      </span>
    </span>
  </button>

  <!-- B5：右键菜单（Teleport 到 body 防滚动裁剪） -->
  <Teleport to="body">
    <div
      v-if="menuOpen"
      ref="menuRoot"
      class="worker-ctx"
      role="menu"
      :style="{ left: menuX + 'px', top: menuY + 'px' }"
    >
      <button type="button" role="menuitem" class="ctx-item" @click="togglePin">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M9.5 2l4.5 4.5-3.2 1.2L8 12.5 3.5 8l4.8-2.8L9.5 2z" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" />
          <path d="M3.5 8l-1.3 4.8L7 11.5" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" />
        </svg>
        <span>{{ pinned ? '取消置顶' : '置顶' }}</span>
      </button>
      <button type="button" role="menuitem" class="ctx-item" @click="rename">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M11.5 2.5l2 2L6 12l-3 .5.5-3L11.5 2.5z" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" />
        </svg>
        <span>重命名</span>
      </button>
      <button type="button" role="menuitem" class="ctx-item" @click="copyId">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <rect x="5.5" y="5.5" width="8" height="8" rx="1.5" stroke="currentColor" stroke-width="1.3" />
          <path d="M10.5 5.5v-2a1.5 1.5 0 0 0-1.5-1.5H4a1.5 1.5 0 0 0-1.5 1.5v5A1.5 1.5 0 0 0 4 10h1.5" stroke="currentColor" stroke-width="1.3" />
        </svg>
        <span>复制 WorkerId</span>
      </button>
      <button type="button" role="menuitem" class="ctx-item" @click="newSession">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M2.5 8h11M8 2.5v11" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
        </svg>
        <span>新建对话</span>
      </button>
      <div class="ctx-sep"></div>
      <button type="button" role="menuitem" class="ctx-item danger" @click="remove">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M3 4.5h10M6.5 4.5V3h3v1.5M4.5 4.5l.7 8.5h5.6l.7-8.5" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
        <span>删除</span>
      </button>
    </div>
  </Teleport>
</template>

<style scoped>
.worker-row {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  width: calc(100% - 8px);
  margin: 1px 4px;
  /* 两行结构：行高约 44 */
  min-height: 44px;
  padding: 8px 10px;
  text-align: left;
  border: none;
  background: transparent;
  /* inner 档：列表行高亮 8px */
  border-radius: var(--wcs-specific-radius-control);
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.worker-row:hover {
  background: var(--wcs-specific-row-hover);
}
/* Cindy 选中 = chip 实填充（不是再抬一层的 active） */
.worker-row.active {
  background: var(--wcs-specific-row-selected);
}
/* D8：monogram 头像（28px 圆片 + 右下状态点叠层；灰底近单色契约，hub 琥珀字） */
.row-avatar {
  position: relative;
  flex: none;
  width: 28px;
  height: 28px;
  margin-top: 2px;
  display: grid;
  place-items: center;
  border-radius: 50%;
  background: var(--wcs-alias-chip);
  border: 1px solid transparent;
}
.row-avatar.hub {
  color: var(--wcs-alias-amber);
  border-color: color-mix(in srgb, var(--wcs-alias-amber) 45%, transparent);
}
.row-avatar.err {
  border-color: color-mix(in srgb, var(--wcs-alias-err) 55%, transparent);
}
.avatar-txt {
  font-size: var(--wcs-text-11);
  font-weight: 500;
  color: var(--wcs-alias-fg-muted);
  line-height: 1;
  user-select: none;
}
.row-avatar.hub .avatar-txt {
  color: var(--wcs-alias-amber);
}
.avatar-dot {
  position: absolute;
  right: -2px;
  bottom: -2px;
  width: 8px;
  height: 8px;
  border: 2px solid var(--wcs-specific-sidebar-bg, var(--wcs-alias-bg));
  border-radius: 50%;
  box-sizing: content-box;
}
.row-main {
  min-width: 0;
  flex: 1;
  display: flex;
  flex-direction: column;
  gap: 3px;
}
.row-line1 {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}
.row-label {
  font-size: var(--wcs-text-13);
  font-weight: 500;
  color: var(--wcs-alias-fg);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.row-pin {
  flex: none;
  color: var(--wcs-alias-amber);
}
.row-line2 {
  display: flex;
  align-items: center;
  gap: 4px;
  min-width: 0;
  overflow: hidden;
}
.row-agent {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  flex: none;
  max-width: 45%;
}
.wcs-badge.pending-perm {
  color: var(--wcs-alias-amber);
  border: 1px solid color-mix(in srgb, var(--wcs-alias-amber) 45%, transparent);
  background: transparent;
}
.wcs-badge.notify {
  color: var(--wcs-alias-accent);
  border: 1px solid color-mix(in srgb, var(--wcs-alias-accent) 45%, transparent);
  background: transparent;
  flex: none;
}
.row-active {
  flex: none;
  font-size: var(--wcs-text-10);
  color: var(--wcs-alias-fg-faint);
  white-space: nowrap;
}
.wcs-badge.role-hub {
  color: var(--wcs-alias-amber);
  border: 1px solid color-mix(in srgb, var(--wcs-alias-amber) 45%, transparent);
  background: transparent;
  font-weight: 500;
}

/* ── B5：右键菜单（Teleport 到 body） ── */
.worker-ctx {
  position: fixed;
  z-index: 300;
  min-width: 176px;
  padding: 4px;
  display: flex;
  flex-direction: column;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  background: var(--wcs-specific-sidebar-bg);
  box-shadow: 0 8px 24px rgba(0, 0, 0, 0.28);
}
.ctx-item {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 6px 10px;
  border: none;
  background: transparent;
  color: var(--wcs-alias-fg);
  font-size: var(--wcs-text-12);
  font-family: inherit;
  text-align: left;
  cursor: pointer;
  border-radius: var(--wcs-specific-radius-btn);
}
.ctx-item:hover {
  background: var(--wcs-alias-hover);
}
.ctx-item.danger {
  color: var(--wcs-alias-err);
}
.ctx-item.danger:hover {
  background: color-mix(in srgb, var(--wcs-alias-err) 12%, transparent);
}
.ctx-sep {
  height: 1px;
  margin: 3px 4px;
  background: var(--wcs-alias-line);
}
</style>
