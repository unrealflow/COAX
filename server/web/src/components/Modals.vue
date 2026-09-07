<script setup lang="ts">
// 弹窗集合（dsh Settings 成熟度：确认 400 / 表单 460 / 主题 560；标题 16/500）：
// create（duty 三段 pill tab）、新建 workflow、confirm / prompt、dirty-file 确认、
// elicitation（form schema / url）、主题（平涂预览 + 壁纸缩略）、工作区管理。
import { computed, onUnmounted, reactive, ref, watch } from 'vue';
import WcsSelect from './WcsSelect.vue';
import type { WcsOption } from './WcsSelect.vue';
import { isRpcError, rpc } from '../api/rpc';
import type {
  DirListEntry,
  DirListResult,
  ElicitationSchemaProperty,
  ServerConfigInfo,
  WorkflowStorage,
  WorkerDutyId,
} from '../api/types';
import {
  boot,
  closeModal,
  createWorker,
  createWorkflow,
  disposeConnection,
  effectiveWorkspaceId,
  findWorker,
  registerWorkspace,
  respondConfirm,
  respondElicitation,
  store,
  toast,
  toastError,
  unregisterWorkspace,
} from '../stores/store';
import {
  applyDensity,
  applyTheme,
  applyThemePack,
  clearThemePack,
  getCurrentPackId,
  getDensity,
  getTheme,
  listThemePacks,
  type ThemeDensity,
  type ThemePackMeta,
} from '../stores/theme';
import { vFocusTrap } from '../util/focusTrap';

const createState = reactive({
  workspaceId: '',
  agentName: '',
  duty: '' as WorkerDutyId | '',
  label: '',
  forceNew: false,
  modelId: '',
  error: '',
});

async function submitElicitation(): Promise<void> {
  const e = elicitation.value;
  if (!e) return;
  for (const f of eliFields.value) {
    if (f.required) {
      const v = eliValues[f.key];
      if (v === '' || v === undefined || v === null) {
        eliError.value = `请填写必填项：${f.prop.title || f.key}`;
        return;
      }
    }
  }
  const ok = await respondElicitation(e.requestId, { values: { ...eliValues } });
  if (ok) {
    eliSubmitted.value = true;
    eliError.value = '';
  } else {
    eliError.value = '提交失败，请重试';
  }
}
</script>
