<script setup lang="ts">
// 弹窗集合（dsh Settings 成熟度：确认 400 / 表单 460 / 主题 560；标题 16/500）：
// create（duty 三段 pill tab）、新建 workflow、confirm / prompt、dirty-file 确认、
// elicitation（form schema / url）、主题（平涂预览 + 壁纸缩略）、工作区管理。
import { computed, reactive, ref, watch } from 'vue';
import WcsSelect from './WcsSelect.vue';
import CreateWorkerModal from './CreateWorkerModal.vue';
import ElicitationDialog from './ElicitationDialog.vue';
import ThemeModal from './ThemeModal.vue';
import SettingsModal from './SettingsModal.vue';
import WsModal from './WsModal.vue';
import type { WcsOption } from './WcsSelect.vue';
import type { WorkflowStorage } from '../api/types';
import {
  closeModal,
  createWorkflow,
  findWorker,
  respondConfirm,
  store,
} from '../stores/store';
import { vFocusTrap } from '../util/focusTrap';

// ── 新建 workflow ─────────────────────────────────────────────────────

const wfNewState = reactive({ name: '', storage: 'workspace' as WorkflowStorage, error: '' });
const wfNewOpen = computed(() => store.modal?.kind === 'wf-new');
watch(wfNewOpen, (open) => {
  if (open) {
    wfNewState.name = '';
    wfNewState.storage = 'workspace';
    wfNewState.error = '';
  }
});
const wfNewStorageOptions = computed<WcsOption[]>(() => [
  { value: 'workspace', label: '工作区（.wci/workflows）' },
  { value: 'global', label: '全局（~/.chatacp/workflows）' },
]);

async function submitWfNew(): Promise<void> {
  const name = wfNewState.name.trim();
  if (!name) return;
  try {
    await createWorkflow(name, wfNewState.storage);
    closeModal();
  } catch (e) {
    wfNewState.error = (e as Error).message || '创建失败';
  }
}

// ── confirm / prompt ──────────────────────────────────────────────────

const confirmModalState = computed(() =>
  store.modal && store.modal.kind === 'confirm' ? store.modal : null,
);
const promptModalState = computed(() =>
  store.modal && store.modal.kind === 'prompt' ? store.modal : null,
);

const promptValue = ref('');
watch(promptModalState, (m) => {
  if (m) promptValue.value = m.value;
});

function submitPrompt(): void {
  const m = promptModalState.value;
  if (!m) return;
  const v = promptValue.value;
  closeModal();
  m.onOk(v);
}

// ── dirty-file confirm（pending 队列，处理完一个自动显示下一个）────────

const dirtyConfirm = computed(() => store.pending.confirms[0] || null);

function dirtyLabel(): string {
  const c = dirtyConfirm.value;
  return c ? findWorker(c.workerId)?.label || c.workerId : '';
}
</script>

<template>
  <!-- 通用 confirm（400） -->
  <div v-if="confirmModalState" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card">
      <h3>{{ confirmModalState.title }}</h3>
      <p class="wcs-modal-desc" :class="{ danger: confirmModalState.danger }">{{ confirmModalState.message }}</p>
      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn" @click="closeModal">取消</button>
        <button
          type="button"
          class="wcs-btn"
          :class="confirmModalState.danger ? 'danger' : 'primary'"
          @click="confirmModalState.onOk(); closeModal()"
        >
          {{ confirmModalState.confirmText || '确定' }}
        </button>
      </div>
    </div>
  </div>

  <!-- 通用 prompt（460） -->
  <div v-else-if="promptModalState" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card wide">
      <h3>{{ promptModalState.title }}</h3>
      <label class="wcs-field">
        <span v-if="promptModalState.label">{{ promptModalState.label }}</span>
        <input
          v-model="promptValue"
          type="text"
          :placeholder="promptModalState.placeholder || ''"
          autofocus
          @keydown.enter.prevent="submitPrompt"
        />
      </label>
      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn" @click="closeModal">取消</button>
        <button type="button" class="wcs-btn primary" @click="submitPrompt">确定</button>
      </div>
    </div>
  </div>

  <!-- 新建 workflow（460） -->
  <div v-else-if="wfNewOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card wide">
      <h3>新建工作流</h3>
      <label class="wcs-field">
        <span>名称</span>
        <input
          v-model="wfNewState.name"
          type="text"
          placeholder="例如 my-workflow"
          autofocus
          @keydown.enter.prevent="submitWfNew"
        />
      </label>
      <label class="wcs-field">
        <span>保存位置</span>
        <WcsSelect v-model="wfNewState.storage" :options="wfNewStorageOptions" block />
      </label>
      <p v-if="wfNewState.error" class="wcs-field-danger">{{ wfNewState.error }}</p>
      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn" @click="closeModal">取消</button>
        <button type="button" class="wcs-btn primary" @click="submitWfNew">创建</button>
      </div>
    </div>
  </div>

  <!-- dirty-file confirm -->
  <div v-if="dirtyConfirm" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask">
    <div class="wcs-modal-card">
      <h3>脏文件写入确认</h3>
      <p class="wcs-modal-desc">
        Worker「{{ dirtyLabel() }}」想要写入一个在主会话中存在未保存更改的文件。批准可能覆盖你未保存的编辑。
      </p>
      <p class="dirty-path wcs-mono">{{ dirtyConfirm.path }}</p>
      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn danger" @click="respondConfirm(dirtyConfirm.requestId, false)">拒绝</button>
        <button type="button" class="wcs-btn primary" @click="respondConfirm(dirtyConfirm.requestId, true)">批准写入</button>
      </div>
    </div>
  </div>

  <CreateWorkerModal />
  <ThemeModal />
  <WsModal />
  <SettingsModal />
  <ElicitationDialog />
</template>

<style scoped>
.wcs-modal-desc.danger {
  color: var(--wcs-alias-err);
}
.dirty-path {
  margin: 8px 0;
  padding: 8px 10px;
  background: var(--wcs-alias-code-bg);
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  font-size: var(--wcs-text-12);
  word-break: break-all;
  color: var(--wcs-alias-err);
}
</style>
