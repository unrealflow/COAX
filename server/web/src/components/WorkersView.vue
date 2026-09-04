<script setup lang="ts">
// worker 聊天页：header + changes bar + 权限卡片 + 消息流 + composer。
// 调试信息（workerId / model / cwd / busy 串）不进 UI（在 header tooltip）。
// T10：spectator 观察态优先渲染只读视图（不与 worker 聊天页同时出现）。
import { computed } from 'vue';
import ChatHeader from './ChatHeader.vue';
import MessageStream from './MessageStream.vue';
import ChangesBar from './ChangesBar.vue';
import PermissionBanner from './PermissionBanner.vue';
import Composer from './Composer.vue';
import CoaxMark from './CoaxMark.vue';
import SpectatorView from './SpectatorView.vue';
import { findSpectator, openNewHubView, selectedWorker, store } from '../stores/store';

const worker = computed(() => selectedWorker());
const spectating = computed(() => !!findSpectator(store.ui.spectatorId));
</script>

<template>
  <SpectatorView v-if="spectating" />
  <section v-else-if="!worker" class="page-empty">
    <div class="page-empty-inner">
      <CoaxMark :size="48" tile />
      <h2>开始一段会话</h2>
      <p>选择左侧 Worker，或新建一个 Hub</p>
      <button type="button" class="wcs-btn primary" @click="openNewHubView">新建 Hub</button>
    </div>
  </section>
  <section v-else class="chat-page">
    <ChatHeader :worker="worker" />
    <ChangesBar :worker="worker" />
    <PermissionBanner />
    <MessageStream />
    <Composer :worker="worker" />
  </section>
</template>

<style scoped>
.page-empty {
  flex: 1;
  display: grid;
  place-items: center;
}
.page-empty-inner {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 6px;
  text-align: center;
}
.page-empty-inner h2 {
  margin: 10px 0 0;
  font-size: var(--wcs-text-18);
  font-weight: 500;
}
.page-empty-inner p {
  margin: 0 0 14px;
  font-size: var(--wcs-text-13);
  color: var(--wcs-alias-fg-muted);
}
.chat-page {
  position: relative;
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
</style>
