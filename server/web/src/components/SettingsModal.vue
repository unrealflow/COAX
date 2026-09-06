<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { rpc } from '../api/rpc';
import type { ServerConfigInfo } from '../api/types';
import {
  boot,
  closeModal,
  disposeConnection,
  store,
  toast,
  toastError,
} from '../stores/store';
import { getCurrentPackId } from '../stores/theme';
import { vFocusTrap } from '../util/focusTrap';

// ── B15：设置弹窗（常规 / Server 只读 / 关于）────────────────────────

const settingsOpen = computed(() => store.modal?.kind === 'settings');
const serverConfig = ref<ServerConfigInfo | null>(null);
const configLoading = ref(false);
const configError = ref('');

watch(settingsOpen, (open) => {
  if (!open) return;
  serverConfig.value = null;
  configError.value = '';
  configLoading.value = true;
  rpc<ServerConfigInfo>('server.config')
    .then((c) => {
      serverConfig.value = c;
    })
    .catch((e) => {
      configError.value = (e as Error).message || '读取 server 配置失败';
    })
    .finally(() => {
      configLoading.value = false;
    });
});

const connText = computed(() =>
  store.connection === 'connected' ? '已连接'
    : store.connection === 'reconnecting' ? '重连中…'
    : '连接中…',
);
const connKind = computed(() =>
  store.connection === 'connected' ? 'ok' : store.connection === 'reconnecting' ? 'warn' : 'info',
);
// `location` 不在 Vue 模板全局白名单，须在 script 内取一次再进模板。
const hostName = window.location.host;

function openThemeFromSettings(): void {
  closeModal();
  store.modal = { kind: 'theme' };
}

async function copyConfigDir(dir: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(dir + '\\config.json');
  } catch {
    /* 剪贴板不可用时静默 */
  }
}

async function copyRuntimeJson(path: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(path);
  } catch {
    /* 剪贴板不可用时静默 */
  }
}

// B15 复核：常规区「重新连接」——重建 SSE 事件流（dispose + boot，与 gate 重载同构）。
const reconnecting = ref(false);
async function onReconnect(): Promise<void> {
  if (reconnecting.value) return;
  reconnecting.value = true;
  try {
    store.bootFailed = false;
    store.booted = false;
    disposeConnection();
    boot();
    toast('已重新连接', 'ok');
  } catch (e) {
    toastError(e, '重新连接失败');
  } finally {
    reconnecting.value = false;
  }
}
</script>

<template>
  <!-- B15：设置（560：常规 / Server 只读 / 关于） -->
  <div v-if="settingsOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card xwide">
      <h3>设置</h3>

      <div class="set-sec">
        <div class="set-sec-title">常规</div>
        <div class="set-row">
          <span class="set-k">连接</span>
          <span class="set-v">
            <span class="wcs-dot" :class="connKind"></span>
            {{ connText }}<template v-if="store.serverVersion"> · v{{ store.serverVersion }}</template>
            <button
              type="button"
              class="wcs-btn sm"
              :disabled="reconnecting"
              @click="onReconnect"
            >{{ reconnecting ? '重连中…' : '重新连接' }}</button>
          </span>
        </div>
        <div class="set-row">
          <span class="set-k">服务地址</span>
          <span class="set-v wcs-mono">{{ hostName }}</span>
        </div>
        <div class="set-row">
          <span class="set-k">主题包</span>
          <span class="set-v">
            {{ getCurrentPackId() || '基础主题（深色/浅色）' }}
            <button type="button" class="wcs-btn sm" @click="openThemeFromSettings">管理…</button>
          </span>
        </div>
      </div>

      <div class="set-sec">
        <div class="set-sec-title">Server</div>
        <p class="wcs-field-hint">
          以下为只读配置（config.json）。修改后重启 worker server 生效。
        </p>
        <div v-if="configLoading" class="wcs-empty">读取中…</div>
        <div v-else-if="configError" class="wcs-field-danger">{{ configError }}</div>
        <template v-else-if="serverConfig">
          <div class="set-row">
            <span class="set-k">配置目录</span>
            <span class="set-v wcs-mono" :title="serverConfig.configDir">{{ serverConfig.configDir }}</span>
          </div>
          <div class="set-row">
            <span class="set-k">监听</span>
            <span class="set-v wcs-mono">{{ serverConfig.host }}:{{ serverConfig.port }}</span>
          </div>
          <div class="set-row">
            <span class="set-k">Worker 上限</span>
            <span class="set-v">{{ serverConfig.maxWorkers }}（进程 {{ serverConfig.maxAgentProcesses }}）</span>
          </div>
          <div class="set-row">
            <span class="set-k">主题包目录</span>
            <span class="set-v wcs-mono" :title="serverConfig.themePacksDir">{{ serverConfig.themePacksDir || '（默认）' }}</span>
          </div>
          <div class="set-row">
            <span class="set-k">脏文件策略</span>
            <span class="set-v">{{ serverConfig.dirtyFilePolicy }}</span>
          </div>
          <div class="set-row">
            <span class="set-k">config.json</span>
            <span class="set-v">
              <code>{{ serverConfig.configDir }}\\config.json</code>
              <button
                type="button"
                class="wcs-btn sm"
                title="复制配置路径"
                @click="copyConfigDir(serverConfig.configDir)"
              >复制路径</button>
            </span>
          </div>
          <div class="set-row">
            <span class="set-k">runtime.json</span>
            <span class="set-v">
              <code>{{ serverConfig.runtimeJson }}</code>
              <button
                type="button"
                class="wcs-btn sm"
                title="复制 runtime.json 路径"
                @click="copyRuntimeJson(serverConfig.runtimeJson)"
              >复制路径</button>
            </span>
          </div>
        </template>
      </div>

      <div class="set-sec">
        <div class="set-sec-title">关于</div>
        <div class="set-row">
          <span class="set-k">版本</span>
          <span class="set-v">COAX Worker Server{{ store.serverVersion ? ` v${store.serverVersion}` : '' }}</span>
        </div>
        <div class="set-row">
          <span class="set-k">说明</span>
          <span class="set-v">ChatACP Worker Server 面板 — 本地 agent 编排控制台。</span>
        </div>
      </div>

      <div class="wcs-modal-actions">
        <button type="button" class="wcs-btn primary" @click="closeModal">关闭</button>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* ── B15：设置弹窗 ── */
.set-sec {
  margin-bottom: 14px;
}
.set-sec-title {
  font-size: var(--wcs-text-12);
  font-weight: 600;
  color: var(--wcs-alias-fg-muted);
  margin-bottom: 6px;
  padding-bottom: 4px;
  border-bottom: 1px solid var(--wcs-alias-line);
}
.set-row {
  display: flex;
  align-items: baseline;
  gap: 10px;
  padding: 3px 0;
  font-size: var(--wcs-text-13);
}
.set-k {
  flex: none;
  width: 96px;
  color: var(--wcs-alias-fg-dim);
}
.set-v {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  display: inline-flex;
  align-items: center;
  gap: 8px;
}
.set-v.wcs-mono {
  font-family: var(--wcs-font-mono);
  font-size: var(--wcs-text-12);
}
.set-v code {
  font-family: var(--wcs-font-mono);
  font-size: var(--wcs-text-12);
  background: var(--wcs-alias-code-bg);
  padding: 1px 6px;
  border-radius: var(--wcs-specific-radius-control);
}
</style>
