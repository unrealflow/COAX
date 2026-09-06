<script setup lang="ts">
import { computed, reactive, watch } from 'vue';
import { closeModal, registerWorkspace, store, unregisterWorkspace } from '../stores/store';
import { vFocusTrap } from '../util/focusTrap';

// ── 工作区自管理（primary hub）────────────────────────────────────────

const wsOpen = computed(() => store.modal?.kind === 'ws-add');
const wsState = reactive({ path: '', name: '', persistent: true, error: '', busy: false });

watch(wsOpen, (open) => {
  if (!open) return;
  wsState.path = '';
  wsState.name = '';
  wsState.persistent = true;
  wsState.error = '';
  wsState.busy = false;
});

async function submitWs(): Promise<void> {
  const p = wsState.path.trim();
  if (!p) {
    wsState.error = '请输入工作区绝对路径';
    return;
  }
  wsState.busy = true;
  wsState.error = '';
  try {
    await registerWorkspace(p, wsState.name || undefined, wsState.persistent);
    closeModal();
  } catch (e) {
    wsState.error = (e as Error).message || '注册失败';
  } finally {
    wsState.busy = false;
  }
}

async function removeWs(workspaceId: string): Promise<void> {
  try {
    await unregisterWorkspace(workspaceId);
  } catch (e) {
    wsState.error = (e as Error).message || '移除失败';
  }
}
</script>

<template>
  <!-- 工作区管理（460） -->
  <div v-if="wsOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card wide">
      <h3>添加 / 管理工作区</h3>
      <label class="wcs-field">
        <span>工作区路径（绝对路径）</span>
        <input
          v-model="wsState.path"
          type="text"
          placeholder="D:\\projects\\my-app"
          autofocus
          @keydown.enter.prevent="submitWs"
        />
      </label>
      <label class="wcs-field">
        <span>显示名（可选）</span>
        <input v-model="wsState.name" type="text" placeholder="例如 主项目" />
      </label>
      <label class="wcs-chk wcs-field">
        <input v-model="wsState.persistent" type="checkbox" />
        <span>常驻（写入 workspaces.json，重启 server 仍在）</span>
      </label>
      <p v-if="wsState.error" class="wcs-field-danger">{{ wsState.error }}</p>
      <div v-if="store.workspaces.length" class="ws-list">
        <div v-for="w in store.workspaces" :key="w.workspaceId" class="ws-item">
          <span class="ws-item-main" :title="w.workspacePath">
            {{ w.name || w.workspacePath }}
            <span class="dim">{{ w.workspaceId }}</span>
          </span>
          <button
            type="button"
            class="wcs-btn danger sm"
            title="移除工作区（不影响磁盘目录）"
            @click="removeWs(w.workspaceId)"
          >
            移除
          </button>
        </div>
      </div>
      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn" @click="closeModal">关闭</button>
        <button type="button" class="wcs-btn primary" :disabled="wsState.busy" @click="submitWs">
          {{ wsState.busy ? '注册中…' : '添加' }}
        </button>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* ── 工作区管理 ── */
.ws-list {
  max-height: 180px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 4px;
  margin: 8px 0 2px;
  border-top: 1px solid var(--wcs-alias-line);
  padding-top: 10px;
}
.ws-item {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 8px;
  border-radius: var(--wcs-specific-radius-control);
}
.ws-item:hover {
  background: var(--wcs-specific-row-hover);
}
.ws-item-main {
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-13);
  display: flex;
  flex-direction: column;
  overflow: hidden;
}
.ws-item-main .dim {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
</style>
