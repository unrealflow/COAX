<script setup lang="ts">
// workflow 编辑页：gutter + <pre> 高亮 + textarea 三层同字体（Rhai tokenizer 移植）；
// 200ms 防抖 update_script + 400ms lint。工具栏收敛：左 文件名 14/500 + storage 灰 pill，
// 右 Stop + Run CTA + ⋯（校验/另存为/重命名/移动/导入/显示文件/删除）。
// pause 横幅 = 12px 卡片 + Resume；进度 = 2px 细条；事件日志 12 mono。
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { WorkflowStorage } from '../api/types';
import { highlightRhai } from '../util/rhai';
import { fmtDuration, fmtRelative, statusBadgeClass, wfStatusText } from '../util/format';
import {
  confirmModal,
  deleteWorkflow,
  importWorkflow,
  moveWorkflow,
  onWfScriptInput,
  promptModal,
  renameWorkflow,
  resumeWorkflow,
  revealWorkflow,
  runWorkflow,
  saveWorkflowAs,
  selectedWorkflow,
  stopWorkflow,
  store,
  toast,
  toastError,
  validateWorkflow,
} from '../stores/store';

const runInput = ref('');
const notifyPrimary = ref(false);
const now = ref(Date.now());
let elapsedTimer: number | null = null;

const wf = computed(() => selectedWorkflow());
const run = computed(() => wf.value?.run || null);
const runStatus = computed(() => run.value?.status || '');
const isRunning = computed(() => runStatus.value === 'running');
const isPaused = computed(() => runStatus.value === 'paused');
const isBuiltin = computed(() => !!wf.value?.builtin || wf.value?.storage === 'builtin');

const editorDisabled = computed(() => store.wf.loading || !store.selectedWorkflowId);

// ── 编辑器三层 ────────────────────────────────────────────────────────

const ta = ref<HTMLTextAreaElement | null>(null);
const preEl = ref<HTMLElement | null>(null);
const gutterEl = ref<HTMLElement | null>(null);

const lineCount = computed(() => store.wf.script.split('\n').length);
const highlightHtml = computed(() => highlightRhai(store.wf.script) + '\n');

function syncScroll(): void {
  const el = ta.value;
  if (!el) return;
  if (preEl.value) {
    preEl.value.scrollTop = el.scrollTop;
    preEl.value.scrollLeft = el.scrollLeft;
  }
  if (gutterEl.value) gutterEl.value.scrollTop = el.scrollTop;
}

function onInput(): void {
  if (editorDisabled.value) return;
  onWfScriptInput(ta.value?.value ?? '');
  syncScroll();
}

/** Tab 插入 2 空格缩进（对齐 panel.js）。 */
function onKeydown(e: KeyboardEvent): void {
  const el = ta.value;
  if (!el) return;
  if (e.key === 'Tab' && !e.ctrlKey && !e.metaKey && !e.altKey) {
    e.preventDefault();
    const start = el.selectionStart ?? el.value.length;
    const end = el.selectionEnd ?? start;
    el.value = el.value.slice(0, start) + '  ' + el.value.slice(end);
    el.selectionStart = el.selectionEnd = start + 2;
    onWfScriptInput(el.value);
    syncScroll();
  } else if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') {
    e.preventDefault();
    runOrResume();
  } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
    // B14：Ctrl+F 简易查找（编辑器内）。
    e.preventDefault();
    openFind();
  } else if (e.key === 'Escape' && findOpen.value) {
    e.preventDefault();
    closeFind();
  }
}

// ── B14：诊断行号跳转 ─────────────────────────────────────────────

/** 从诊断错误文本解析行号（错误格式 "… at line N col M"）。 */
const errorLine = computed<number | null>(() => {
  const err = diagnostics.value?.error;
  if (!err) return null;
  const m = /\bat line (\d+)/.exec(err);
  return m ? parseInt(m[1], 10) : null;
});

/** 行号 → 该行在脚本中的字符区间。 */
function lineRange(line: number): [number, number] {
  const src = store.wf.script;
  const lines = src.split('\n');
  const target = Math.max(1, Math.min(line, lines.length));
  let start = 0;
  for (let i = 0; i < target - 1; i++) start += lines[i].length + 1;
  const end = start + lines[target - 1].length;
  return [start, end];
}

/** 当前行高（px）。C5 密度档覆盖行高（compact 18 / standard 20 / comfortable 22）。 */
function lineHeightPx(): number {
  const el = ta.value;
  if (!el) return 20;
  const cs = window.getComputedStyle(el);
  const v = parseFloat(cs.getPropertyValue('--wf-line-h'));
  return Number.isFinite(v) && v > 0 ? v : 20;
}

/** 光标跳到指定行并临时高亮（选中整行 + 1.2s 黄色 flash 层）。 */
const flashLine = ref<number | null>(null);
let flashTimer: number | null = null;
function jumpToLine(line: number | null): void {
  const el = ta.value;
  if (!el || !line) return;
  const [start, end] = lineRange(line);
  el.focus();
  el.setSelectionRange(start, end);
  el.scrollTop = Math.max(0, (line - 1) * lineHeightPx() - 60);
  syncScroll();
  flashLine.value = line;
  if (flashTimer !== null) window.clearTimeout(flashTimer);
  flashTimer = window.setTimeout(() => {
    flashLine.value = null;
    flashTimer = null;
  }, 1200);
}

// ── B14：Ctrl+F 简易查找 ───────────────────────────────────────────

const findOpen = ref(false);
const findQuery = ref('');
const findMatches = ref<Array<{ start: number; end: number }>>([]);
const findIdx = ref(-1);
const findInputEl = ref<HTMLInputElement | null>(null);

function openFind(): void {
  findOpen.value = true;
  void nextTick(() => findInputEl.value?.focus());
}

function closeFind(): void {
  findOpen.value = false;
  findQuery.value = '';
  findMatches.value = [];
  findIdx.value = -1;
  ta.value?.focus();
}

function runFind(): void {
  const q = findQuery.value.trim();
  const src = store.wf.script;
  findMatches.value = [];
  findIdx.value = -1;
  if (!q) return;
  const lower = src.toLowerCase();
  const needle = q.toLowerCase();
  let from = 0;
  while (from <= src.length) {
    const i = lower.indexOf(needle, from);
    if (i < 0) break;
    findMatches.value.push({ start: i, end: i + q.length });
    from = i + q.length;
  }
  if (findMatches.value.length) {
    // 从当前光标之后开始定位。
    const cur = ta.value?.selectionStart ?? 0;
    findIdx.value = findMatches.value.findIndex((m) => m.start >= cur);
    if (findIdx.value < 0) findIdx.value = 0;
    selectMatch();
  }
}

function selectMatch(): void {
  const el = ta.value;
  const m = findMatches.value[findIdx.value];
  if (!el || !m) return;
  el.focus();
  el.setSelectionRange(m.start, m.end);
  const line = srcLineAt(m.start);
  el.scrollTop = Math.max(0, (line - 1) * lineHeightPx() - 60);
  syncScroll();
}

function srcLineAt(offset: number): number {
  return store.wf.script.slice(0, offset).split('\n').length;
}

function findStep(back = false): void {
  if (!findMatches.value.length) return;
  findIdx.value = back
    ? (findIdx.value - 1 + findMatches.value.length) % findMatches.value.length
    : (findIdx.value + 1) % findMatches.value.length;
  selectMatch();
}

function onFindKeydown(e: KeyboardEvent): void {
  if (e.key === 'Enter') {
    e.preventDefault();
    findStep(e.shiftKey);
  } else if (e.key === 'Escape') {
    e.preventDefault();
    closeFind();
  }
}

// ── B14：run 历史折叠区（最近 5 次，store 本地累积）─────────────────

const wfHistory = computed(() => store.wfRunHistory[wf.value?.workflowId ?? ''] ?? []);

// ── 工具栏（收敛：⋯ 菜单收纳低频操作）────────────────────────────────

const menuOpen = ref(false);
const menuRoot = ref<HTMLElement | null>(null);

function onDocMousedown(e: MouseEvent): void {
  if (menuRoot.value && !menuRoot.value.contains(e.target as Node)) menuOpen.value = false;
}
function closeMenu(): void {
  menuOpen.value = false;
}

function stemOf(): string {
  const sf = wf.value?.scriptFile || store.wf.filePath || '';
  if (!sf) return wf.value?.name || '';
  return sf.replace(/^(workspace|global):/, '').replace(/\.rhai$/, '');
}

const storageText = computed(() => {
  if (wf.value?.storage === 'workspace') return '工作区';
  if (wf.value?.storage === 'global') return '全局';
  if (wf.value?.builtin) return '内置';
  return '';
});

/** run input 内 Ctrl/Cmd+Enter 运行。 */
function onRunInputKeydown(e: KeyboardEvent): void {
  if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') {
    e.preventDefault();
    runOrResume();
  }
}

async function copyReport(): Promise<void> {
  if (!reportPath.value) return;
  try {
    await navigator.clipboard.writeText(reportPath.value);
    toast('report 路径已复制', 'ok');
  } catch {
    toast(`report：${reportPath.value}`, 'info');
  }
}

function onValidate(): void {
  closeMenu();
  validateWorkflow(true);
}

function onSaveAs(): void {
  closeMenu();
  promptModal('另存为新文件', (name) => {
    saveWorkflowAs(name).catch((e) => toastError(e, '另存为失败'));
  }, { label: '新文件名', value: wf.value?.name || '', placeholder: '例如 my-workflow' });
}

function onRename(): void {
  closeMenu();
  if (isBuiltin.value) return;
  const cur = stemOf();
  promptModal('重命名文件', (name) => {
    renameWorkflow(cur, name).catch((e) => toastError(e, '重命名失败'));
  }, { label: '新名字', value: cur, placeholder: '文件名（不含 .rhai）' });
}

function onMoveTo(): void {
  closeMenu();
  if (isBuiltin.value) return;
  const cur = (wf.value?.storage || 'workspace') as WorkflowStorage;
  const target: WorkflowStorage = cur === 'workspace' ? 'global' : 'workspace';
  moveWorkflow(target).catch((e) => toastError(e, '移动失败'));
}

function onImport(): void {
  closeMenu();
  promptModal('导入工作流', (path) => {
    importWorkflow(path).catch((e) => toastError(e, '导入失败'));
  }, { label: '脚本绝对路径（.rhai）', placeholder: 'D:\\path\\to\\workflow.rhai' });
}

function onReveal(): void {
  closeMenu();
  void revealWorkflow();
}

function onDelete(): void {
  closeMenu();
  const name = wf.value?.name || store.selectedWorkflowId || '';
  confirmModal(
    '删除工作流',
    `将删除「${name}」并关闭当前工作流，下次启动不再自动恢复。此操作不可逆。确定删除？`,
    () => {
      deleteWorkflow().catch((e) => toastError(e, '删除失败'));
    },
    { danger: true, confirmText: '删除（不可逆）' },
  );
}

function onStop(): void {
  void stopWorkflow();
}

function runOrResume(): void {
  if (isPaused.value) {
    void resumeWorkflow();
    return;
  }
  if (isRunning.value) return;
  void runWorkflow(runInput.value, notifyPrimary.value);
}

// ── 进度 / 事件 ───────────────────────────────────────────────────────

const startedAt = computed(() => {
  const r = run.value;
  if (!r) return 0;
  return r.startedAt ?? store.wfStartOverride[r.runId] ?? 0;
});

const elapsedText = computed(() => {
  if (!startedAt.value) return '';
  const at = run.value?.finishedAt || (isRunning.value ? now.value : 0);
  if (!at) return fmtDuration(0);
  return fmtDuration(at - startedAt.value);
});

const doneCount = computed(
  () => (run.value?.steps || []).filter((s) => s.status === 'done').length,
);
const progressPct = computed(() => {
  const steps = run.value?.steps || [];
  if (!steps.length) return 0;
  return Math.round((doneCount.value / steps.length) * 100);
});

const resultText = computed(() => {
  const r = run.value;
  if (!r || r.status !== 'done' || r.result === undefined || r.result === null) return '';
  try {
    return JSON.stringify(r.result, null, 2);
  } catch {
    return String(r.result);
  }
});

const reportPath = computed(() => run.value?.reportPath || wf.value?.reportPath || '');

const logEl = ref<HTMLElement | null>(null);

function eventPrefix(kind: string): string {
  return kind === 'phase' ? '[phase]'
    : kind === 'agent' ? '[agent]'
    : kind === 'parallel' ? '[parallel]'
    : kind === 'pause' ? '[pause]'
    : kind === 'complete' ? '[complete]'
    : kind === 'error' ? '[error]'
    : kind === 'resume' ? '[resume]'
    : '[log]';
}

// run running 时每秒刷新 elapsed。
watch(
  isRunning,
  (on) => {
    if (on && elapsedTimer === null) {
      elapsedTimer = window.setInterval(() => {
        now.value = Date.now();
      }, 1000);
    } else if (!on && elapsedTimer !== null) {
      window.clearInterval(elapsedTimer);
      elapsedTimer = null;
    }
  },
  { immediate: true },
);
onBeforeUnmount(() => {
  if (elapsedTimer !== null) window.clearInterval(elapsedTimer);
  document.removeEventListener('mousedown', onDocMousedown);
});

// 事件日志追加时贴近底部。
watch(
  () => run.value?.events.length ?? 0,
  () => {
    void nextTick(() => {
      const el = logEl.value;
      if (!el) return;
      if (el.scrollHeight - el.scrollTop - el.clientHeight < 60) el.scrollTop = el.scrollHeight;
    });
  },
);

const diagnostics = computed(() => store.wf.diagnostics);
const metaLine = computed(() => {
  const n = store.wf.metaName;
  if (!n) return '';
  return n + (store.wf.metaDescription ? ` — ${store.wf.metaDescription}` : '');
});

onMounted(() => document.addEventListener('mousedown', onDocMousedown));
</script>

<template>
  <section class="wf-page">
    <div class="wf-toolbar">
      <div class="wf-file">
        <span class="wf-name" :title="wf?.scriptFile || ''">{{ stemOf() || '未打开工作流' }}</span>
        <span v-if="storageText" class="wcs-badge wf-storage">{{ storageText }}</span>
        <span v-if="wf?.dirty" class="wcs-dot running" title="未刷盘"></span>
      </div>
      <span class="spacer"></span>
      <button v-if="isRunning || isPaused" type="button" class="wcs-btn sm" title="停止当前运行" @click="onStop">
        Stop
      </button>
      <button
        type="button"
        class="wcs-btn primary"
        :disabled="isRunning || (editorDisabled && !isPaused) || (!isPaused && !store.wf.script.trim())"
        :title="isPaused ? '继续暂停的工作流' : isRunning ? '运行中…' : '运行 Rhai 脚本 · Ctrl+Enter'"
        @click="runOrResume"
      >
        {{ isPaused ? 'Resume' : 'Run' }}
      </button>
      <div ref="menuRoot" class="wf-menu-root">
        <button
          type="button"
          class="wcs-icon-btn"
          :class="{ active: menuOpen }"
          title="更多操作"
          @click="menuOpen = !menuOpen"
        >
          <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="true">
            <circle cx="3.5" cy="8" r="1.3" fill="currentColor" />
            <circle cx="8" cy="8" r="1.3" fill="currentColor" />
            <circle cx="12.5" cy="8" r="1.3" fill="currentColor" />
          </svg>
        </button>
        <div v-if="menuOpen" class="wf-menu" role="menu">
          <button type="button" class="menu-item" role="menuitem" @click="onValidate">校验</button>
          <button type="button" class="menu-item" role="menuitem" @click="onSaveAs">另存为新文件</button>
          <button
            type="button"
            class="menu-item"
            :disabled="isBuiltin"
            :title="isBuiltin ? '内置预设不可改名' : ''"
            role="menuitem"
            @click="onRename"
          >重命名</button>
          <button
            type="button"
            class="menu-item"
            :disabled="isBuiltin"
            :title="isBuiltin ? '内置预设不可移动' : '工作区 ⇄ 全局'"
            role="menuitem"
            @click="onMoveTo"
          >移动到另一库</button>
          <button type="button" class="menu-item" role="menuitem" @click="onImport">导入 .rhai…</button>
          <button type="button" class="menu-item" role="menuitem" @click="onReveal">在资源管理器中显示</button>
          <div class="menu-sep"></div>
          <button type="button" class="menu-item danger" role="menuitem" @click="onDelete">删除</button>
        </div>
      </div>
    </div>

    <!-- pause：12px 卡片 + Resume（非整条染色横幅） -->
    <div v-if="isPaused" class="wf-pause-card">
      <span class="wcs-dot running"></span>
      <span class="txt">
        已暂停（{{ run?.pause?.kind || '' }}{{ run?.pause?.message ? ' — ' + run.pause.message : '' }}）
      </span>
      <button type="button" class="wcs-btn sm primary" @click="runOrResume">Resume</button>
    </div>

    <div class="wf-body">
      <div v-if="editorDisabled" class="wcs-empty editor-empty">{{ store.wf.loading ? '正在加载脚本…' : '未打开工作流' }}</div>
      <div v-else class="wf-editor" :class="{ flash: flashLine !== null }">
        <div ref="gutterEl" class="wf-gutter wcs-mono">
          <div
            v-for="n in lineCount"
            :key="n"
            class="wf-gutter-line"
            :class="{ active: flashLine === n }"
            :title="`跳转到第 ${n} 行`"
            @click="jumpToLine(n)"
          >{{ n }}</div>
        </div>
        <div class="wf-stack">
          <div v-if="findOpen" class="wf-find">
            <input
              ref="findInputEl"
              v-model="findQuery"
              type="text"
              class="wf-find-input"
              placeholder="查找（Enter 下一个 / Shift+Enter 上一个 / Esc 关闭）"
              @input="runFind"
              @keydown="onFindKeydown"
            />
            <span v-if="findMatches.length" class="wf-find-count">{{ findIdx + 1 }}/{{ findMatches.length }}</span>
            <button type="button" class="wcs-icon-btn sm" title="上一个（Shift+Enter）" @click="findStep(true)">
              <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 11.5V3.5M4.5 7L8 3.5 11.5 7" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" /></svg>
            </button>
            <button type="button" class="wcs-icon-btn sm" title="下一个（Enter）" @click="findStep(false)">
              <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 4.5v8M4.5 9L8 12.5 11.5 9" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" /></svg>
            </button>
            <button type="button" class="wcs-icon-btn sm" title="关闭（Esc）" @click="closeFind">
              <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M4.5 4.5l7 7M11.5 4.5l-7 7" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" /></svg>
            </button>
          </div>
          <pre ref="preEl" class="wf-highlight wcs-mono" aria-hidden="true"><code v-html="highlightHtml"></code></pre>
          <textarea
            ref="ta"
            class="wf-input wcs-mono"
            spellcheck="false"
            wrap="off"
            :value="store.wf.script"
            placeholder="let meta = #{ name: &quot;my-workflow&quot;, description: &quot;描述这个工作流做什么&quot; };&#10;&#10;// agent(prompt, #{duty: &quot;designer&quot;}) 调用已有 worker&#10;phase(&quot;设计&quot;);&#10;let d = agent(&quot;分析需求：&quot; + args.input, #{ duty: &quot;designer&quot; });&#10;complete(d);"
            @input="onInput"
            @keydown="onKeydown"
            @scroll.passive="syncScroll"
          ></textarea>
        </div>
      </div>
      <div v-if="diagnostics || metaLine" class="wf-diagnostics" :class="diagnostics ? (diagnostics.ok ? 'ok' : 'err') : ''">
        <template v-if="diagnostics">
          <template v-if="diagnostics.ok">{{ diagnostics.name ? `${diagnostics.name} — ` : '' }}校验通过{{ diagnostics.description ? ` · ${diagnostics.description}` : '' }}</template>
          <template v-else>
            校验失败：{{ diagnostics.error || '未知错误' }}
            <button
              v-if="errorLine"
              type="button"
              class="wf-diag-jump"
              :title="`跳转到第 ${errorLine} 行`"
              @click="jumpToLine(errorLine)"
            >跳转到第 {{ errorLine }} 行 ↧</button>
          </template>
        </template>
        <template v-else>{{ metaLine }}</template>
      </div>
    </div>

    <div class="wf-runbar">
      <div class="wf-run-input">
        <textarea
          v-model="runInput"
          rows="2"
          placeholder="本次运行的任务文本 → args.input（可留空）· Ctrl+Enter 运行"
          @keydown="onRunInputKeydown"
        ></textarea>
        <label class="wf-notify" title="运行结束后把结果注入 Primary 侧栏（含 report 路径）">
          <input v-model="notifyPrimary" type="checkbox" />
          <span>注入 Primary</span>
        </label>
      </div>
      <div class="wf-progress" :class="{ 'has-run': !!runStatus }">
        <template v-if="runStatus">
          <span class="wf-status-chip" :class="statusBadgeClass(runStatus)">
            <span class="wcs-dot" :class="{ running: isRunning }"></span>{{ wfStatusText(runStatus) }}
          </span>
          <span v-if="elapsedText" class="wf-elapsed wcs-mono" title="运行时长">{{ elapsedText }}</span>
          <span v-if="run?.steps?.length" class="wf-progress-count">{{ doneCount }}/{{ run.steps.length }} 步</span>
          <span v-if="run?.currentPhase" class="wf-phase-pill">{{ run.currentPhase }}</span>
          <span v-if="run?.steps?.length" class="wf-steps">
            <span
              v-for="s in run.steps"
              :key="s.id"
              class="wcs-badge wf-step"
              :class="statusBadgeClass(s.status)"
              :title="`${s.id}${s.skippedReason ? ' · ' + s.skippedReason : ''}${s.lastError ? ' · ' + s.lastError : ''}`"
            >{{ s.duty }} · {{ wfStatusText(s.status || 'pending') }}</span>
          </span>
          <!-- 2px 细进度条 -->
          <span class="wf-progress-track" :title="`${progressPct}%`">
            <span class="wf-progress-fill" :style="{ width: `${progressPct}%` }"></span>
          </span>
        </template>
        <span v-else class="wf-idle-hint">尚未运行 · Ctrl+Enter 或 Run 启动</span>
      </div>
      <details class="wf-history">
        <summary>
          <span>运行历史</span>
          <span v-if="wfHistory.length" class="wf-hist-count">{{ wfHistory.length }}/5</span>
          <svg class="wf-hist-caret" width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M6 4l4 4-4 4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </summary>
        <div v-if="!wfHistory.length" class="wf-hist-empty">暂无历史 · 运行过的工作流会保留最近 5 次结果</div>
        <div v-else class="wf-hist-list">
          <div v-for="h in wfHistory" :key="h.runId" class="wf-hist-row">
            <span class="wcs-badge wf-step" :class="statusBadgeClass(h.status)">{{ wfStatusText(h.status) }}</span>
            <span v-if="h.startedAt" class="wf-hist-time wcs-mono" :title="new Date(h.startedAt).toLocaleString()">{{ fmtRelative(h.startedAt) }}</span>
            <span v-if="h.steps" class="wf-hist-steps">{{ h.steps }} 步</span>
            <span v-if="h.lastError" class="wf-hist-err" :title="h.lastError">{{ h.lastError }}</span>
          </div>
        </div>
      </details>
      <div ref="logEl" class="wf-log wcs-mono">
        <div v-if="!run?.events?.length" class="wcs-empty log-empty">事件日志（phase / agent / complete / error）</div>
        <div v-for="(ev, i) in run?.events || []" :key="i" class="wf-log-line" :class="`ev-${ev.kind}`">
          {{ eventPrefix(ev.kind) }} {{ ev.message }}
        </div>
      </div>
      <div v-if="reportPath" class="wf-report">
        <span class="rp-label">report</span>
        <span class="rp-path wcs-mono" :title="reportPath">{{ reportPath }}</span>
        <button type="button" class="wcs-btn sm" @click="copyReport">复制</button>
      </div>
      <div v-if="wf?.lastError" class="wf-lasterr">{{ wf.lastError }}</div>
      <div v-if="resultText" class="wf-result">
        <div class="result-head">运行结果（complete 值）</div>
        <pre class="result-pre wcs-mono">{{ resultText }}</pre>
      </div>
    </div>
  </section>
</template>

<style scoped>
.wf-page {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
.wf-toolbar {
  flex: none;
  min-height: 48px;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 16px;
  border-bottom: 1px solid var(--wcs-alias-line);
}
.wf-file {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}
.wf-name {
  font-size: var(--wcs-text-14);
  font-weight: 500;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  max-width: 40%;
}
.spacer {
  flex: 1;
}

/* ⋯ 菜单 */
.wf-menu-root {
  position: relative;
  flex: none;
}
.wf-menu {
  position: absolute;
  top: calc(100% + 6px);
  right: 0;
  width: 200px;
  background: var(--wcs-specific-popover-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-menu);
  padding: 6px;
  z-index: 130;
}
.menu-item {
  display: block;
  width: 100%;
  text-align: left;
  padding: 6px 10px;
  border-radius: var(--wcs-specific-radius-control);
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg);
  white-space: nowrap;
}
.menu-item:hover:not(:disabled) {
  background: var(--wcs-specific-row-hover);
}
.menu-item:disabled {
  opacity: 0.4;
  cursor: not-allowed;
}
.menu-item.danger {
  color: var(--wcs-alias-err);
}
.menu-item.danger:hover {
  background: color-mix(in srgb, var(--wcs-alias-err) 12%, transparent);
}
.menu-sep {
  height: 1px;
  margin: 5px 6px;
  background: var(--wcs-alias-line);
}

/* pause：12px 卡片 */
.wf-pause-card {
  flex: none;
  display: flex;
  align-items: center;
  gap: 10px;
  margin: 10px 16px 0;
  padding: 8px 14px;
  border: 1px solid color-mix(in srgb, var(--wcs-alias-warn) 45%, transparent);
  border-radius: var(--wcs-specific-radius-card);
  background: var(--wcs-alias-panel);
  color: var(--wcs-alias-fg-muted);
  font-size: var(--wcs-text-13);
}
.wf-pause-card .txt {
  flex: 1;
  min-width: 0;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.wf-body {
  flex: 1 1 0;
  min-height: 120px;
  display: flex;
  flex-direction: column;
  padding: 10px 16px 0;
}
.editor-empty {
  flex: 1;
  display: grid;
  place-items: center;
}
.wf-editor {
  flex: 1;
  min-height: 0;
  display: flex;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-code-bg);
  overflow: hidden;
}
/* 三层同字体同行高（13/20）；--wf-line-h 供 JS 跳行计算（密度档覆盖） */
.wf-gutter,
.wf-highlight,
.wf-input {
  font-size: var(--wcs-text-13);
  line-height: 20px;
  --wf-line-h: 20px;
  tab-size: 2;
}
.wf-gutter {
  width: 44px;
  flex: none;
  text-align: right;
  padding: 8px 0 8px 8px;
  color: var(--wcs-alias-fg-faint);
  background: var(--wcs-alias-raised);
  border-right: 1px solid var(--wcs-alias-line);
  overflow: hidden;
  user-select: none;
}
.wf-gutter-line {
  height: 20px;
  line-height: 20px;
  padding-right: 8px;
  cursor: pointer;
  border-radius: 0 3px 3px 0;
}
.wf-gutter-line:hover {
  color: var(--wcs-alias-fg);
  background: var(--wcs-alias-hover);
}
.wf-gutter-line.active {
  color: var(--wcs-alias-fg);
  background: color-mix(in srgb, var(--wcs-alias-warn) 30%, transparent);
}
.wf-stack {
  position: relative;
  flex: 1;
  min-width: 0;
}
/* B14：Ctrl+F 浮动查找条（覆盖编辑器右上角，z 高于三层） */
.wf-find {
  position: absolute;
  top: 6px;
  right: 6px;
  z-index: 5;
  display: flex;
  align-items: center;
  gap: 4px;
  padding: 4px 6px;
  background: var(--wcs-specific-popover-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-control);
  box-shadow: var(--wcs-alias-shadow-menu);
}
.wf-find-input {
  width: 180px;
  font-size: var(--wcs-text-12);
  padding: 3px 8px;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-input-bg, var(--wcs-alias-panel));
  color: var(--wcs-alias-fg);
  outline: none;
}
.wf-find-input:focus {
  border-color: var(--wcs-alias-accent);
}
.wf-find-count {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  min-width: 34px;
  text-align: center;
  white-space: nowrap;
}
.wf-highlight,
.wf-input {
  position: absolute;
  inset: 0;
  margin: 0;
  padding: 8px 10px;
  border: none;
  white-space: pre;
  overflow: auto;
}
.wf-highlight {
  z-index: 1;
  pointer-events: none;
  color: var(--wcs-alias-fg);
}
.wf-highlight code {
  display: block;
}
.wf-input {
  z-index: 2;
  background: transparent;
  color: transparent;
  caret-color: var(--wcs-alias-fg);
  resize: none;
  outline: none;
  border-radius: 0;
}
.wf-input::placeholder {
  color: var(--wcs-alias-fg-placeholder);
}
.wf-input::selection {
  background: var(--wcs-alias-selection);
  color: transparent;
}
/* Rhai token 色（三层叠层配套，色值在 tokens.css 分主题定义） */
:deep(.tok-kw) { color: var(--wcs-tok-kw); }
:deep(.tok-builtin) { color: var(--wcs-tok-builtin); }
:deep(.tok-api) { color: var(--wcs-tok-api); }
:deep(.tok-fn) { color: var(--wcs-tok-fn); }
:deep(.tok-str) { color: var(--wcs-tok-str); }
:deep(.tok-num) { color: var(--wcs-tok-num); }
:deep(.tok-com) { color: var(--wcs-tok-com); font-style: italic; }
:deep(.tok-var) { color: var(--wcs-tok-var); }

/* 诊断：12px 卡片 */
.wf-diagnostics {
  flex: none;
  margin-top: 8px;
  padding: 8px 12px;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-card);
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  white-space: pre-wrap;
  word-break: break-all;
  max-height: 66px;
  overflow: auto;
}
.wf-diagnostics.err {
  color: var(--wcs-alias-err);
  border-color: color-mix(in srgb, var(--wcs-alias-err) 38%, transparent);
}
.wf-diag-jump {
  display: inline-block;
  margin-left: 8px;
  padding: 1px 8px;
  border: 1px solid color-mix(in srgb, var(--wcs-alias-err) 45%, transparent);
  border-radius: var(--wcs-specific-radius-btn);
  background: color-mix(in srgb, var(--wcs-alias-err) 10%, transparent);
  color: var(--wcs-alias-err);
  font-size: var(--wcs-text-12);
  cursor: pointer;
  vertical-align: baseline;
}
.wf-diag-jump:hover {
  background: color-mix(in srgb, var(--wcs-alias-err) 18%, transparent);
}
.wf-diagnostics.ok {
  color: var(--wcs-alias-ok);
}
/* B14：跳行 flash —— 编辑器边框短暂亮黄 */
.wf-editor.flash {
  animation: wf-flash 1.2s ease-out;
}
@keyframes wf-flash {
  0% { box-shadow: 0 0 0 2px color-mix(in srgb, var(--wcs-alias-warn) 55%, transparent); }
  100% { box-shadow: 0 0 0 2px transparent; }
}

.wf-runbar {
  flex: none;
  height: 34%;
  min-height: 170px;
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 10px 16px 12px;
  border-top: 1px solid var(--wcs-alias-line);
}
.wf-run-input textarea {
  width: 100%;
  font-size: var(--wcs-text-13);
  min-height: 40px;
}
.wf-notify {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  margin-top: 4px;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  cursor: pointer;
  user-select: none;
}
.wf-notify:hover {
  color: var(--wcs-alias-fg);
}
.wf-progress {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
  min-height: 22px;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
}
.wf-status-chip {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 0 10px;
  height: 22px;
  border-radius: var(--wcs-specific-radius-btn);
  border: 1px solid var(--wcs-alias-line-strong);
  font-weight: 500;
}
.wf-status-chip.busy { color: var(--wcs-alias-run); border-color: var(--wcs-alias-run); }
.wf-status-chip.done { color: var(--wcs-alias-ok); border-color: var(--wcs-alias-ok); }
.wf-status-chip.failed { color: var(--wcs-alias-err); border-color: var(--wcs-alias-err); }
.wf-status-chip.paused { color: var(--wcs-alias-warn); border-color: var(--wcs-alias-warn); }
.wf-elapsed { color: var(--wcs-alias-fg-muted); }
.wf-progress-count { color: var(--wcs-alias-fg-muted); }
.wf-phase-pill {
  padding: 0 10px;
  height: 22px;
  display: inline-flex;
  align-items: center;
  border-radius: var(--wcs-specific-radius-btn);
  background: color-mix(in srgb, var(--wcs-alias-accent) 12%, transparent);
  color: var(--wcs-alias-accent);
  font-size: var(--wcs-text-12);
}
.wf-steps {
  display: inline-flex;
  gap: 4px;
  flex-wrap: wrap;
}
.wf-step {
  border: 1px solid currentColor;
  background: transparent;
}
.wf-idle-hint {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
}
/* B14：run 历史折叠区（最近 5 次摘要） */
.wf-history {
  flex: none;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-panel);
  font-size: var(--wcs-text-12);
}
.wf-history summary {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 4px 10px;
  cursor: pointer;
  color: var(--wcs-alias-fg-muted);
  list-style: none;
  user-select: none;
}
.wf-history summary::-webkit-details-marker {
  display: none;
}
.wf-history summary:hover {
  color: var(--wcs-alias-fg);
}
.wf-hist-caret {
  transition: transform var(--wcs-alias-motion-base) var(--wcs-alias-ease-move);
}
.wf-history[open] .wf-hist-caret {
  transform: rotate(90deg);
}
.wf-hist-count {
  color: var(--wcs-alias-fg-dim);
}
.wf-hist-list {
  max-height: 132px;
  overflow: auto;
  border-top: 1px solid var(--wcs-alias-line);
  padding: 2px 0;
}
.wf-hist-row {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 3px 10px;
  white-space: nowrap;
  min-width: 0;
}
.wf-hist-row:hover {
  background: var(--wcs-alias-hover);
}
.wf-hist-time {
  color: var(--wcs-alias-fg-dim);
  flex: none;
}
.wf-hist-steps {
  color: var(--wcs-alias-fg-dim);
  flex: none;
}
.wf-hist-err {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  color: var(--wcs-alias-err);
}
.wf-hist-empty {
  padding: 6px 10px;
  color: var(--wcs-alias-fg-dim);
  border-top: 1px solid var(--wcs-alias-line);
}
/* 2px 细进度条 */
.wf-progress-track {
  flex: none;
  width: 96px;
  height: 2px;
  border-radius: var(--wcs-specific-radius-btn);
  background: var(--wcs-alias-hover);
  overflow: hidden;
}
.wf-progress-fill {
  display: block;
  height: 100%;
  background: var(--wcs-alias-accent);
  transition: width var(--wcs-alias-motion-base) var(--wcs-alias-ease-move);
}
.wf-log {
  flex: 1;
  min-height: 0;
  overflow: auto;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-code-bg);
  padding: 4px 0;
  font-size: var(--wcs-text-12);
}
.log-empty {
  padding: 10px;
}
.wf-log-line {
  padding: 1px 10px;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  white-space: pre-wrap;
  word-break: break-all;
}
.wf-log-line.ev-error { color: var(--wcs-alias-err); }
.wf-log-line.ev-complete { color: var(--wcs-alias-ok); }
.wf-log-line.ev-phase { color: var(--wcs-alias-accent); }
.wf-log-line.ev-pause { color: var(--wcs-alias-warn); }
.wf-report {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: var(--wcs-text-12);
}
.rp-label {
  color: var(--wcs-alias-fg-dim);
  flex: none;
}
.rp-path {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  color: var(--wcs-alias-accent);
}
.wf-lasterr {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-err);
  white-space: pre-wrap;
  word-break: break-all;
}
/* 结果框：12px 容器 */
.wf-result {
  border: 1px solid color-mix(in srgb, var(--wcs-alias-ok) 45%, transparent);
  border-radius: var(--wcs-specific-radius-card);
  overflow: hidden;
}
.result-head {
  padding: 6px 12px;
  font-size: var(--wcs-text-12);
  font-weight: 500;
  color: var(--wcs-alias-ok);
  background: color-mix(in srgb, var(--wcs-alias-ok) 10%, transparent);
}
.result-pre {
  margin: 0;
  padding: 8px 12px;
  font-size: var(--wcs-text-12);
  max-height: 120px;
  overflow: auto;
  white-space: pre-wrap;
  word-break: break-all;
}
</style>
