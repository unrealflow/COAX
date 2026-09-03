<script setup lang="ts">
// 新建 Hub 页（对标 Cindy 新建页金标）：lockup + 问候 → 22px 大输入卡
// （dashed 工作区 pill / Agent pill / 模型 pill / 16px 正文 / 34px 发送圆）→ 快速开始四卡 →
// 裸文字返回。无说明书段落；快速卡点击只填入 textarea（用户可改）。
// 流程（P0-1）：默认无工作区 → 禁止发送；选择工作区 → 立即拉起 hub agent →
// 从 created worker 的 availableModels 提供模型选择 → 再发送首条消息。
import { computed, nextTick, reactive, ref, watch } from 'vue';
import WcsSelect from './WcsSelect.vue';
import CoaxMark from './CoaxMark.vue';
import type { WcsOption } from './WcsSelect.vue';
import type { WorkerDutyId } from '../api/types';
import {
  closeNewHubView,
  createWorker,
  openModal,
  reload,
  selectWorker,
  sendText,
  setModel,
  store,
  switchAgent,
  toastError,
} from '../stores/store';

const state = reactive({ agentName: '', workspaceId: '', modelId: '', prompt: '', error: '', busy: false });
const ta = ref<HTMLTextAreaElement | null>(null);
/** 已拉起的 hub worker id（选择工作区后立即拉起；幂等复用）。 */
const hubWorkerId = ref('');

const agentOptions = computed<WcsOption[]>(() =>
  store.agentNames.map((a) => ({
    value: a.name,
    label: a.displayName ? `${a.displayName} (${a.name})` : a.name,
  })),
);

const wsOptions = computed<WcsOption[]>(() =>
  store.workspaces.map((w) => ({
    value: w.workspaceId,
    label: w.name || w.workspacePath,
    title: w.workspacePath,
  })),
);

const hubWorker = computed(() => store.workers.find((w) => w.workerId === hubWorkerId.value) ?? null);

/** 模型选项：来自已拉起 hub 的 availableModels（spawn 完成后 SSE 同步）。 */
const modelOptions = computed<WcsOption[]>(() =>
  (hubWorker.value?.availableModels ?? []).map((m) => ({
    value: m.modelId,
    label: m.name || m.modelId,
    title: m.modelId,
  })),
);

/** 未选工作区 = 整卡禁用（P0-1：此时禁止发送消息）。 */
const composerDisabled = computed(() => !state.workspaceId);

const QUICK_STARTS = [
  {
    key: 'explore',
    title: '探索代码',
    desc: '梳理模块结构与依赖',
    prompt: '探索这个工作区的代码结构，梳理核心模块、入口和依赖关系。',
    icon: 'M8 2.2a5.8 5.8 0 0 1 5.8 5.8c0 1.35-.46 2.6-1.24 3.6L14 13.2l-1.4 1.4-1.6-1.44A5.8 5.8 0 1 1 8 2.2zm0 2a3.8 3.8 0 1 0 0 7.6 3.8 3.8 0 0 0 0-7.6z',
  },
  {
    key: 'build',
    title: '实现功能',
    desc: '从需求到代码落地',
    prompt: '实现一个新功能：',
    icon: 'M5.25 2.75h5.5l3.5 3.5v7a2 2 0 0 1-2 2h-7a2 2 0 0 1-2-2v-8.5a2 2 0 0 1 2-2zM7.5 2.75v2h3v-2M6 12h4M6 9.25h4',
  },
  {
    key: 'review',
    title: '审查方案',
    desc: '风险与改进建议',
    prompt: '审查当前代码 / 方案，指出风险与改进建议。',
    icon: 'M8 1.8l5 2.1v4c0 3-2.1 5.2-5 6.3-2.9-1.1-5-3.3-5-6.3v-4l5-2.1zm-1.2 8.5l4-4-1.15-1.15L6.8 8l-1.4-1.4L4.25 7.75l2.55 2.55z',
  },
  {
    key: 'fix',
    title: '修问题',
    desc: '排查并修复缺陷',
    prompt: '排查并修复这个问题：',
    icon: 'M9.55 1.9a1.2 1.2 0 0 1 1.7 0l2.85 2.85a1.2 1.2 0 0 1 0 1.7l-7.1 7.1-4.55.85.85-4.55 7.1-7.1a1.2 1.2 0 0 1 .15-.85zm-.85 2.55L5.5 7.65l2.85 2.85 3.2-3.2-2.85-2.85z',
  },
] as const;

watch(
  () => store.ui.mainView,
  (v) => {
    if (v !== 'new-hub') return;
    state.error = '';
    state.busy = false;
    state.prompt = '';
    state.modelId = '';
    hubWorkerId.value = '';
    state.agentName = store.agentNames[0]?.name ?? '';
    // P0-1：工作区默认为「无工作区」（不预选任何目录）
    state.workspaceId = '';
    void nextTick(() => ta.value?.focus());
  },
  { immediate: true },
);

function fit(): void {
  const el = ta.value;
  if (!el) return;
  el.style.height = 'auto';
  el.style.height = `${Math.min(260, el.scrollHeight + 2)}px`;
}
watch(
  () => state.prompt,
  () => void nextTick(fit),
);

function applyQuickStart(prompt: string): void {
  state.prompt = prompt;
  void nextTick(() => {
    fit();
    ta.value?.focus();
    const el = ta.value;
    if (el && !prompt.endsWith('：')) el.setSelectionRange(el.value.length, el.value.length);
  });
}

/** P0-1：选择工作区 → 立即拉起 hub agent（幂等；busy 中记录最后一次选择，完成后补拉）。 */
let spawnPending = '';

async function spawnHub(): Promise<void> {
  if (!state.workspaceId) return;
  if (state.busy) {
    // 快速切换工作区：当前拉起进行中，排队记录最后一次选择，完成后补拉。
    spawnPending = state.workspaceId;
    return;
  }
  const targetWs = state.workspaceId;
  state.busy = true;
  state.error = '';
  try {
    const created = await createWorker({
      workspaceId: targetWs,
      agentName: state.agentName,
      duty: 'designer' as WorkerDutyId, // 占位；hub 不参与 duty 池
      role: 'hub',
      ...(state.modelId ? { modelId: state.modelId } : {}),
    });
    // 拉起期间用户已切到别的工作区 → 本次结果不落地。
    if (state.workspaceId !== targetWs) return;
    const wid = created?.workerId
      || store.workers.find((w) => w.role === 'hub' && w.workspaceId === targetWs)?.workerId
      || '';
    hubWorkerId.value = wid;
    if (wid && !store.workers.some((w) => w.workerId === wid)) await reload();
    // 模型默认值：拉起成功后取 agent 当前模型（availableModels 由 SSE 帧同步）。
    const hw = store.workers.find((w) => w.workerId === wid);
    if (hw?.modelId && !state.modelId) state.modelId = hw.modelId;
  } catch (e) {
    if (state.workspaceId !== targetWs) return;
    state.error = (e as Error).message || '拉起失败';
    toastError(e, '拉起 Hub 失败');
  } finally {
    state.busy = false;
    const pending = spawnPending;
    spawnPending = '';
    if (pending && pending !== targetWs && state.workspaceId === pending) {
      void spawnHub(); // 补拉排队的工作区
    }
  }
}

function onAddWorkspace(): void {
  openModal({ kind: 'ws-add' });
}

function onWsChange(v: string): void {
  state.workspaceId = v;
  state.error = '';
  hubWorkerId.value = '';
  state.modelId = '';
  if (v) void spawnHub();
}

function onModelChange(v: string): void {
  state.modelId = v;
  if (hubWorkerId.value) void setModel(v, hubWorkerId.value);
}

function onAgentChange(v: string): void {
  state.agentName = v;
  // 已拉起后换 agent → 走 switch_agent（hub 复用，不重建）
  if (hubWorkerId.value && v) void switchAgent(v, hubWorkerId.value);
}

async function submit(): Promise<void> {
  if (state.busy) return;
  const prompt = state.prompt.trim();
  if (!state.workspaceId) {
    state.error = '请先选择工作目录';
    return;
  }
  if (!state.agentName) {
    state.error = '请选择 Agent';
    return;
  }
  // 未拉起则先拉起（例如工作区选择后立刻点发送）
  if (!hubWorkerId.value) await spawnHub();
  const wid = hubWorkerId.value;
  if (!wid) {
    state.error = state.error || '拉起失败';
    return;
  }
  state.busy = true;
  state.error = '';
  try {
    // 拉起后直接进入 hub 会话（fresh id → select 生效 + 视图回 chat）
    store.ui.mainView = 'chat';
    if (!store.workers.some((w) => w.workerId === wid)) await reload();
    selectWorker(wid);
    // 首条消息：send 即创建会话并发出第一条消息
    if (prompt) {
      state.prompt = '';
      await sendText(prompt);
    }
  } catch (e) {
    state.error = (e as Error).message || '发送失败';
    toastError(e, '发送失败');
  } finally {
    state.busy = false;
  }
}

function onKeydown(e: KeyboardEvent): void {
  // IME 组合中的 Enter 不发送
  if (e.isComposing || e.keyCode === 229) return;
  if (e.key === 'Enter' && !e.shiftKey) {
    e.preventDefault();
    if (!composerDisabled.value) void submit();
  }
}
</script>

<template>
  <section class="new-hub" data-ds-part="home-hero">
    <div class="nh-wrap">
      <div class="nh-lockup">
        <CoaxMark :size="36" tile class="nh-avatar" />
      </div>
      <h1 class="nh-title">Hi COAX.</h1>

      <div class="nh-composer" :class="{ ready: !!state.workspaceId, disabled: composerDisabled }" data-ds-part="composer">
        <div class="nh-pills">
          <!-- dsh cardWorkspaceTrigger：未选 = dashed 22px 环，hover 才亮 accent -->
          <WcsSelect
            :model-value="state.workspaceId"
            :options="wsOptions"
            placeholder="无工作目录"
            class="nh-pill ws"
            title="选择工作目录（必选后才能拉起）"
            @change="onWsChange"
          >
            <template #label-left>
              <svg class="nh-pill-icon" width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                <path d="M1.75 4.2c0-.8.65-1.45 1.45-1.45h3l1.5 1.7h5.1c.8 0 1.45.65 1.45 1.45v6.4c0 .8-.65 1.45-1.45 1.45H3.2c-.8 0-1.45-.65-1.45-1.45V4.2z" stroke="currentColor" stroke-width="1.3" />
              </svg>
            </template>
            <template #footer>
              <button type="button" class="wcs-select-add" @click="onAddWorkspace">＋ 添加工作区</button>
            </template>
          </WcsSelect>
          <span class="spacer"></span>
          <WcsSelect
            :model-value="state.agentName"
            :options="agentOptions"
            class="nh-pill agent"
            title="选择 Agent"
            @change="onAgentChange"
          />
          <!-- P0-1：模型选择（拉起后 availableModels 到齐才显示） -->
          <WcsSelect
            v-if="modelOptions.length"
            :model-value="state.modelId || modelOptions[0].value"
            :options="modelOptions"
            small
            placeholder="模型"
            title="切换模型（拉起后可用）"
            class="nh-pill model"
            @change="onModelChange"
          />
        </div>

        <textarea
          ref="ta"
          v-model="state.prompt"
          rows="3"
          class="nh-input"
          :placeholder="composerDisabled ? '请先选择工作目录' : 'Hi COAX! 今天做点什么？'"
          :disabled="state.busy || composerDisabled"
          @keydown="onKeydown"
        ></textarea>

        <div class="nh-foot">
          <span v-if="state.error" class="nh-err">{{ state.error }}</span>
          <span v-else-if="state.busy" class="nh-busy">{{ hubWorkerId ? '拉起中…' : '正在拉起 Agent…' }}</span>
          <span v-else-if="composerDisabled" class="nh-hint">选择工作目录后可开始对话</span>
          <!-- 附件占位（disabled）：避免以后再挤工具行 -->
          <button type="button" class="nh-attach" disabled title="附件（即将支持）">
            <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <path d="M8 3.25v9.5M3.25 8h9.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
            </svg>
          </button>
          <span class="spacer"></span>
          <button
            type="button"
            class="nh-send"
            :disabled="state.busy || composerDisabled"
            :title="composerDisabled ? '请先选择工作目录' : '发送（Enter）'"
            @click="submit"
          >
            <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <path d="M8 12.75V3.25M4.5 6.75 8 3.25l3.5 3.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
          </button>
        </div>
      </div>

      <div class="nh-quick-label">快速开始</div>
      <div class="nh-quick">
        <button
          v-for="q in QUICK_STARTS"
          :key="q.key"
          type="button"
          class="nh-card"
          :title="`填入：${q.prompt}`"
          @click="applyQuickStart(q.prompt)"
        >
          <span class="nh-card-icon">
            <svg width="17" height="17" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <path :d="q.icon" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
          </span>
          <span class="nh-card-title">{{ q.title }}</span>
          <span class="nh-card-desc">{{ q.desc }}</span>
        </button>
      </div>

      <button type="button" class="nh-back" @click="closeNewHubView">返回会话</button>
    </div>
  </section>
</template>

<style scoped>
.new-hub {
  flex: 1;
  display: grid;
  place-items: center;
  padding: 24px;
  overflow-y: auto;
}
.nh-wrap {
  width: 640px;
  max-width: 100%;
  display: flex;
  flex-direction: column;
  align-items: center;
  text-align: center;
}
.nh-lockup {
  margin-bottom: 14px;
}
.nh-avatar {
  display: inline-flex;
}
.nh-title {
  margin: 0 0 20px;
  font-size: var(--wcs-text-20);
  font-weight: 500;
  letter-spacing: -0.01em;
}

/* 22px 对话大容器（仅 composer 壳 / New Hub 输入卡） */
.nh-composer {
  width: 100%;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-alias-radius-composer);
  background: var(--wcs-specific-composer-bg);
  /* 无 pack：无阴影（Cindy 零阴影契约） */
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
  text-align: left;
}
.nh-composer:focus-within {
  border-color: var(--wcs-alias-focus-ring);
}
/* P0-1：未选工作区 → 整卡禁用态（降透明度 + 取消聚焦高亮） */
.nh-composer.disabled {
  opacity: 0.62;
}
.nh-composer.disabled:focus-within {
  border-color: var(--wcs-alias-line-strong);
}
.nh-composer.disabled .nh-input {
  color: var(--wcs-alias-fg-dim);
}
.nh-pills {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 10px 12px 0;
}
.nh-pill :deep(.wcs-select-trigger) {
  border: none;
  background: var(--wcs-alias-chip);
  height: 28px;
}
/* 未选工作区：dashed 环（dsh cardWorkspaceTrigger），hover 才亮 accent */
.nh-pill.ws :deep(.wcs-select-trigger) {
  background: transparent;
  border: 1px dashed var(--wcs-alias-fg-faint);
}
.nh-pill.ws.ready :deep(.wcs-select-trigger) {
  background: var(--wcs-alias-chip);
  border: 1px solid transparent;
}
.nh-pill.ws:not(.ready) :deep(.wcs-select-trigger:hover) {
  border-color: var(--wcs-alias-accent);
}
.nh-pill.agent {
  max-width: 220px;
}
.nh-pill.model {
  max-width: 160px;
}
.nh-pill.model :deep(.wcs-select-trigger) {
  border: 1px dashed transparent;
}
.nh-pill-icon {
  color: var(--wcs-alias-fg-dim);
  flex: none;
}
.wcs-select-add {
  display: block;
  width: 100%;
  text-align: left;
  padding: 5px 10px;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-accent);
  border-radius: var(--wcs-specific-radius-control);
}
.wcs-select-add:hover {
  background: var(--wcs-specific-row-hover);
}
.spacer {
  flex: 1;
}
.nh-input {
  display: block;
  width: 100%;
  border: none;
  background: transparent;
  padding: 14px 16px 8px;
  min-height: 92px;
  max-height: 260px;
  resize: none;
  outline: none;
  box-shadow: none;
  font-size: var(--wcs-text-16);
  line-height: 1.55;
  color: var(--wcs-alias-fg);
}
.nh-input:focus {
  border: none;
  box-shadow: none;
}
.nh-foot {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 4px 12px 12px;
}
.nh-hint,
.nh-busy,
.nh-err {
  font-size: var(--wcs-text-12);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.nh-busy {
  color: var(--wcs-alias-run);
}
.nh-err {
  color: var(--wcs-alias-err);
}
.nh-attach {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 32px;
  height: 32px;
  border-radius: var(--wcs-specific-radius-btn);
  color: var(--wcs-alias-fg-dim);
}
.nh-attach:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}
/* 发送圆：34px 固定品牌蓝 */
.nh-send {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 34px;
  height: 34px;
  border-radius: 50%;
  flex: none;
  background: var(--wcs-specific-send-bg);
  color: var(--wcs-specific-send-fg);
  cursor: pointer;
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    opacity var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.nh-send:hover:not(:disabled) {
  background: var(--wcs-alias-accent-hover);
}
.nh-send:disabled {
  opacity: 0.35;
  cursor: not-allowed;
}

/* 快速开始四卡（hover 仅描边加深，无阴影无位移） */
.nh-quick-label {
  margin: 22px 0 8px;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
  align-self: flex-start;
}
.nh-quick {
  width: 100%;
  display: grid;
  grid-template-columns: repeat(4, 1fr);
  gap: 12px;
}
.nh-card {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 10px;
  min-height: 88px;
  padding: 14px;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  background: var(--wcs-alias-panel);
  text-align: left;
  cursor: pointer;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.nh-card:hover {
  border-color: var(--wcs-alias-fg-faint);
}
/* D15：hover 图标点亮 accent */
.nh-card:hover .nh-card-icon {
  background: color-mix(in srgb, var(--wcs-alias-accent) 14%, transparent);
  color: var(--wcs-alias-accent);
}
.nh-card:focus-visible {
  outline: 2px solid var(--wcs-specific-focus-ring);
  outline-offset: 2px;
}
.nh-card-icon {
  display: grid;
  place-items: center;
  width: 32px;
  height: 32px;
  border-radius: 50%;
  background: var(--wcs-alias-chip);
  color: var(--wcs-alias-fg-muted);
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.nh-card-title {
  font-size: var(--wcs-text-13);
  font-weight: 500;
  color: var(--wcs-alias-fg);
}
.nh-card-desc {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
  line-height: 1.4;
}

/* 裸文字返回（无底、无块） */
.nh-back {
  margin-top: 18px;
  font-size: var(--wcs-text-13);
  font-weight: 500;
  color: var(--wcs-alias-fg-dim);
}
.nh-back:hover {
  color: var(--wcs-alias-fg);
}
</style>
