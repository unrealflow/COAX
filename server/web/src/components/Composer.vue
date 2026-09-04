<script setup lang="ts">
// composer（对话产品的脸，dsh InputBar.card + ChatACP .composer-shell 几何）：
// 22px 壳、34px 发送圆、15px 正文、最小高 52；无 pack 无阴影无玻璃；
// Stop 方块在发送位替换（同一槽）；只读 = 锁图标；快捷键提示移至空态芯片。
// B3：附件图片（粘贴/拖拽/选择 → 缩略图条 → 随 send 转发）；@ 文件引用 picker。
// D9：per-worker 草稿持久化（切选/刷新不丢）；D10：↑ 输入历史（最多 50 条）；
// D11：排队消息逐条可见可删；D14：空态建议提示词预填充。
import { computed, nextTick, onMounted, ref, watch } from 'vue';
import type { AttachImage, WorkerUiEntry } from '../api/types';
import {
  cancelPendingText,
  cancelActive,
  enqueuePendingText,
  flushPendingQueue,
  listWorkspaceFiles,
  sendText,
  store,
  toast,
  toggleCommandPalette,
} from '../stores/store';
import { updatePendingText } from '../stores/store.r4';
import { pathBasename } from '../util/format';
import UsageDonut from './UsageDonut.vue';

const props = defineProps<{ worker: WorkerUiEntry }>();

const text = ref('');
const ta = ref<HTMLTextAreaElement | null>(null);

const queued = computed(() => store.pendingQueue[props.worker.workerId] ?? []);
const queuedCount = computed(() => queued.value.length);

// R4-P0-1：排队消息 inline 编辑（Cindy QueueDock）
const editingQueueId = ref<number | null>(null);
const editingQueueText = ref('');

function startQueueEdit(q: { id: number; text: string }): void {
  editingQueueId.value = q.id;
  editingQueueText.value = q.text;
  void nextTick(() => {
    const el = document.querySelector('.queue-item-edit') as HTMLInputElement | null;
    el?.focus();
    el?.select();
  });
}

function saveQueueEdit(): void {
  const id = editingQueueId.value;
  if (id == null) return;
  const q = queued.value.find((x) => x.id === id);
  const text = editingQueueText.value;
  editingQueueId.value = null;
  editingQueueText.value = '';
  if (!q) return;
  // 空文本仅当仍有图片时允许（由 store 校验）
  updatePendingText(props.worker.workerId, id, text);
}

function cancelQueueEdit(): void {
  editingQueueId.value = null;
  editingQueueText.value = '';
}

function onQueueEditKey(e: KeyboardEvent): void {
  if (e.key === 'Enter') {
    e.preventDefault();
    saveQueueEdit();
  } else if (e.key === 'Escape') {
    e.preventDefault();
    cancelQueueEdit();
  }
}

function fit(): void {
  const el = ta.value;
  if (!el) return;
  el.style.height = 'auto';
  el.style.height = `${Math.min(200, el.scrollHeight + 2)}px`;
}

// ── D9：per-worker 草稿持久化 ─────────────────────────────────────────
const DRAFT_KEY = 'wcs_drafts';

function draftKey(workerId: string): string {
  return `${DRAFT_KEY}:${workerId}`;
}

function loadDraft(workerId: string): string {
  try {
    return localStorage.getItem(draftKey(workerId)) || '';
  } catch {
    return '';
  }
}

function saveDraft(workerId: string, value: string): void {
  try {
    if (value) localStorage.setItem(draftKey(workerId), value);
    else localStorage.removeItem(draftKey(workerId));
  } catch {
    /* ignore */
  }
}

// 切 worker：保存旧草稿、恢复新草稿并退出历史浏览。
watch(
  () => props.worker.workerId,
  (next, prev) => {
    if (prev) saveDraft(prev, text.value);
    text.value = loadDraft(next);
    histIdx.value = -1;
    void nextTick(fit);
  },
);
onMounted(() => {
  text.value = loadDraft(props.worker.workerId);
  fit();
});

// ── D10：输入历史（↑ 光标在首回溯；↓ 走到底恢复草稿） ─────────────────
const HISTORY_KEY = 'wcs_input_history';
const HISTORY_MAX = 50;

function loadHistory(): string[] {
  try {
    const v = JSON.parse(localStorage.getItem(HISTORY_KEY) || '[]');
    return Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : [];
  } catch {
    return [];
  }
}

function pushHistory(entry: string): void {
  const body = entry.trim();
  if (!body) return;
  const list = loadHistory();
  if (list[0] === body) return;
  list.unshift(body);
  try {
    localStorage.setItem(HISTORY_KEY, JSON.stringify(list.slice(0, HISTORY_MAX)));
  } catch {
    /* ignore */
  }
}

const histIdx = ref(-1);
const histDraft = ref('');

function onHistoryNav(dir: 1 | -1): boolean {
  const list = loadHistory();
  if (!list.length) return false;
  if (dir === -1) {
    if (histIdx.value === -1) {
      histDraft.value = text.value;
      histIdx.value = 0;
    } else if (histIdx.value < list.length - 1) {
      histIdx.value += 1;
    } else {
      return true; // 已到最旧一条：钉住
    }
  } else {
    if (histIdx.value > 0) {
      histIdx.value -= 1;
    } else {
      histIdx.value = -1;
      text.value = histDraft.value;
      void nextTick(fit);
      return true;
    }
  }
  text.value = list[histIdx.value];
  void nextTick(() => {
    fit();
    const el = ta.value;
    if (el) el.setSelectionRange(0, 0);
  });
  return true;
}

// D14：空态建议提示词预填充（seq 变化即触发；填入后聚焦并置光标到末尾）。
watch(
  () => store.ui.prefill,
  (p) => {
    if (!p || p.workerId !== props.worker.workerId) return;
    text.value = p.text;
    void nextTick(() => {
      fit();
      const el = ta.value;
      el?.focus();
      if (el) el.setSelectionRange(el.value.length, el.value.length);
    });
  },
);

watch(text, () => {
  saveDraft(props.worker.workerId, text.value);
  void nextTick(fit);
});

// ── B3：附件图片 ──────────────────────────────────────────────────────

const images = ref<AttachImage[]>([]);
const lightbox = ref<string | null>(null);
const fileInput = ref<HTMLInputElement | null>(null);
const dragging = ref(false);

/** T9：图片预检上限（dsh InputBar 预检语义：整批拒绝 + 明确文案）。 */
const MAX_IMAGES = 8;
const MAX_IMAGE_BYTES = 8 * 1024 * 1024;

function addFiles(files: FileList | File[]): void {
  const imgs = Array.from(files).filter((f) => f.type.startsWith('image/'));
  if (!imgs.length) return;
  if (images.value.length + imgs.length > MAX_IMAGES) {
    toast(`最多同时附加 ${MAX_IMAGES} 张图片（已有 ${images.value.length} 张），本次已忽略`, 'error');
    return;
  }
  const tooBig = imgs.filter((f) => f.size > MAX_IMAGE_BYTES);
  if (tooBig.length) {
    toast(`${tooBig.length} 张图片超过 8MB 上限，已忽略（可压缩后重试）`, 'error');
    return;
  }
  for (const f of imgs) {
    const reader = new FileReader();
    reader.onload = () => {
      images.value.push({ dataUrl: String(reader.result), mimeType: f.type });
    };
    reader.readAsDataURL(f);
  }
}

function onPaste(e: ClipboardEvent): void {
  const files = e.clipboardData?.files;
  if (files && files.length) {
    const imgs = Array.from(files).filter((f) => f.type.startsWith('image/'));
    if (imgs.length) {
      e.preventDefault();
      addFiles(imgs);
    }
  }
}

function onDragOver(e: DragEvent): void {
  if (e.dataTransfer?.types.includes('Files')) {
    e.preventDefault();
    dragging.value = true;
  }
}
function onDragLeave(): void {
  dragging.value = false;
}
function onDrop(e: DragEvent): void {
  e.preventDefault();
  dragging.value = false;
  if (e.dataTransfer?.files.length) addFiles(e.dataTransfer.files);
}

function onPickFiles(): void {
  fileInput.value?.click();
}
function onFileChange(e: Event): void {
  const el = e.target as HTMLInputElement;
  if (el.files?.length) addFiles(el.files);
  el.value = '';
}
function removeImage(i: number): void {
  images.value.splice(i, 1);
}

// ── B3：@ 文件引用 picker ──────────────────────────────────────────────

const atOpen = ref(false);
const atQuery = ref('');
const atPos = ref(-1); // text 中 @ 的位置（用于替换）
const atIndex = ref(0);
const atFiles = ref<string[]>([]);
let atAllFiles: string[] | null = null; // 全量文件列表缓存（本地一次）

/** 光标前最后一个 @ 且其后无空白 → 打开 picker（空格/输入结束触发关闭）。 */
function syncAtState(): void {
  const el = ta.value;
  const pos = el?.selectionStart ?? text.value.length;
  const before = text.value.slice(0, pos);
  const at = before.lastIndexOf('@');
  if (at >= 0) {
    const tail = before.slice(at + 1);
    if (!/[\s@]/.test(tail) && tail.length <= 120) {
      atPos.value = at;
      atQuery.value = tail;
      atOpen.value = true;
      void updateAtMatches();
      return;
    }
  }
  atOpen.value = false;
}

async function updateAtMatches(): Promise<void> {
  const q = atQuery.value.toLowerCase();
  const all = atAllFiles ?? (await listWorkspaceFiles());
  atAllFiles = all;
  const m = q
    ? all.filter((f) => f.toLowerCase().includes(q) || pathBasename(f).toLowerCase().includes(q))
    : all;
  atFiles.value = m.slice(0, 12);
  atIndex.value = 0;
}

function insertAt(path: string): void {
  const el = ta.value;
  const pos = el?.selectionStart ?? text.value.length;
  const before = text.value.slice(0, atPos.value);
  const after = text.value.slice(pos);
  text.value = `${before}@${path} ${after}`;
  atOpen.value = false;
  void nextTick(() => {
    const np = before.length + path.length + 2;
    el?.focus();
    el?.setSelectionRange(np, np);
  });
}

function onAtPick(e: MouseEvent, path: string): void {
  e.preventDefault();
  insertAt(path);
}

// ── send / 键盘 ────────────────────────────────────────────────────────

async function send(): Promise<void> {
  const body = text.value.trim();
  const imgs = images.value;
  if (!body && !imgs.length) return;
  pushHistory(body);
  histIdx.value = -1;
  if (props.worker.busy) {
    // A1：busy → 入队（busy→idle 自动 flush），不丢消息。
    enqueuePendingText(props.worker.workerId, body, imgs);
    text.value = '';
    images.value = [];
    return;
  }
  text.value = '';
  images.value = [];
  await sendText(body, imgs);
}

function onKeydown(e: KeyboardEvent): void {
  if (atOpen.value) {
    if (e.key === 'ArrowDown') {
      e.preventDefault();
      atIndex.value = (atIndex.value + 1) % Math.max(1, atFiles.value.length);
      return;
    }
    if (e.key === 'ArrowUp') {
      e.preventDefault();
      atIndex.value = (atIndex.value - 1 + atFiles.value.length) % Math.max(1, atFiles.value.length);
      return;
    }
    if (e.key === 'Enter' || e.key === 'Tab') {
      const f = atFiles.value[atIndex.value];
      if (f) {
        e.preventDefault();
        insertAt(f);
      } else if (e.key === 'Tab') {
        e.preventDefault();
      }
      return;
    }
    if (e.key === 'Escape') {
      atOpen.value = false;
      return;
    }
  }
  if (e.key !== 'Enter') {
    // B9：输入框为空时 `/` 打开命令面板（cindy 语义：composer 内斜杠命令）
    if (e.key === '/' && !text.value) {
      e.preventDefault();
      toggleCommandPalette(true);
      return;
    }
    // D10：↑（光标在首）/ ↓（浏览中）输入历史导航；非浏览态 ↓ 不拦截。
    if (e.key === 'ArrowUp' && (e.target as HTMLTextAreaElement).selectionStart === 0) {
      if (onHistoryNav(-1)) e.preventDefault();
      return;
    }
    if (e.key === 'ArrowDown' && histIdx.value >= 0) {
      if (onHistoryNav(1)) e.preventDefault();
      return;
    }
    return;
  }
  // IME 组合中的 Enter 不发送
  if (e.isComposing || e.keyCode === 229) return;
  // Enter 发送；Shift+Enter 换行；Ctrl+Enter 备选发送（B10）
  if (!e.shiftKey || e.ctrlKey || e.metaKey) {
    e.preventDefault();
    void send();
  }
}

/** T8：点 composer 卡片空白（非交互元素）不失焦——preventDefault + 焦点回输入框（cindy 语义）。 */
function onShellMousedown(e: MouseEvent): void {
  const target = e.target as HTMLElement;
  if (target.closest('button, input, textarea, a, .at-picker, .attach-thumb')) return;
  e.preventDefault();
  ta.value?.focus();
}

/** T7：同槽按钮——busy 时点击停止，否则发送。 */
function onSendClick(): void {
  if (props.worker.busy) void cancelActive();
  else void send();
}
const canSend = computed(() => !!text.value.trim() || images.value.length > 0);
</script>

<template>
  <div class="composer">
    <!-- D11：排队逐条可见（摘要 + 单条 ✕；busy 结束后自动按序发送） -->
    <div v-if="queuedCount" class="queue-block">
      <div class="queue-head">
        <span class="queue-info">排队中 {{ queuedCount }} 条 · 运行结束自动发送</span>
        <button type="button" class="queue-act" :disabled="props.worker.busy" @click="flushPendingQueue(props.worker.workerId)">
          立即发送
        </button>
        <button type="button" class="queue-act" @click="queued.forEach((x) => cancelPendingText(props.worker.workerId, x.id))">
          全部取消
        </button>
      </div>
      <div class="queue-list">
        <div v-for="q in queued" :key="q.id" class="queue-item" :class="{ editing: editingQueueId === q.id }">
          <input
            v-if="editingQueueId === q.id"
            v-model="editingQueueText"
            type="text"
            class="queue-item-edit"
            @keydown="onQueueEditKey"
            @blur="saveQueueEdit"
          />
          <span
            v-else
            class="queue-item-text"
            :title="q.text || '（图片）· 点击编辑'"
            @click="startQueueEdit(q)"
          >{{ q.text || '（图片）' }}</span>
          <button
            type="button"
            class="queue-item-x"
            title="移除这条排队消息"
            @click.stop="cancelPendingText(props.worker.workerId, q.id); cancelQueueEdit()"
          >
            <svg width="11" height="11" viewBox="0 0 16 16" aria-hidden="true">
              <path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
            </svg>
          </button>
        </div>
      </div>
    </div>
    <div
      class="composer-shell"
      :class="{ dragging }"
      data-ds-part="composer"
      @mousedown="onShellMousedown"
      @dragover="onDragOver"
      @dragleave="onDragLeave"
      @drop="onDrop"
    >
      <!-- B3：附件缩略图条（点击 lightbox，× 移除） -->
      <div v-if="images.length" class="attach-strip">
        <div v-for="(img, i) in images" :key="i" class="attach-thumb">
          <img :src="img.dataUrl" alt="附件预览" @click="lightbox = img.dataUrl ?? null" />
          <button type="button" class="thumb-x" title="移除附件" @click="removeImage(i)">
            <svg width="12" height="12" viewBox="0 0 16 16" aria-hidden="true">
              <path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
            </svg>
          </button>
        </div>
      </div>
      <div v-else-if="dragging" class="attach-strip">
        <div class="drop-hint">松开以添加图片</div>
      </div>
      <!-- B3：@ 文件引用 picker -->
      <div v-if="atOpen" class="at-picker" data-ds-part="at-picker">
        <div v-if="!atFiles.length" class="at-empty">无匹配文件</div>
        <button
          v-for="(f, i) in atFiles"
          :key="f"
          type="button"
          class="at-item"
          :class="{ active: i === atIndex }"
          @mousedown="onAtPick($event, f)"
        >
          <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M2 3.5h4l1.5 2H14v7H2z" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" />
          </svg>
          <span class="at-path">{{ f }}</span>
          <span class="at-name">{{ pathBasename(f) }}</span>
        </button>
      </div>
      <textarea
        ref="ta"
        v-model="text"
        rows="2"
        class="composer-input"
        placeholder="发送消息…（@ 引用文件，粘贴/拖拽图片）"
        @keydown="onKeydown"
        @input="syncAtState"
        @click="syncAtState"
        @paste="onPaste"
      ></textarea>
      <div class="composer-toolbar">
        <!-- B3：附件按钮（+ 只读锁） -->
        <button type="button" class="tool-btn" title="添加图片（粘贴 / 拖拽亦可）" @click="onPickFiles">
          <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M6 5.5 2 9.75a3.2 3.2 0 0 0 4.5 4.5l6.5-6.5a2.1 2.1 0 0 0-3-3L4 9.75" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
          </svg>
        </button>
        <input
          ref="fileInput"
          type="file"
          accept="image/*"
          multiple
          class="file-input"
          @change="onFileChange"
        />
        <span
          v-if="!worker.canWrite"
          class="readonly-chip"
          title="该 Worker 为只读职责（duty 不可写）"
        >
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <rect x="3.5" y="7" width="9" height="6.5" rx="1.5" stroke="currentColor" stroke-width="1.4" />
            <path d="M5.5 7V5.5a2.5 2.5 0 0 1 5 0V7" stroke="currentColor" stroke-width="1.4" />
          </svg>
          <span>只读</span>
        </span>
        <span class="spacer"></span>
        <UsageDonut :worker="worker" />
        <!-- T7：发送 ⇄ 停止同格交叉淡切（单按钮双 icon 叠放，150ms opacity+scale） -->
        <button
          type="button"
          class="send-btn"
          :class="{ busy: worker.busy }"
          :disabled="!worker.busy && !canSend"
          :title="worker.busy ? 'Stop（取消当前回合）· Ctrl+Shift+W' : '发送（Enter / Ctrl+Enter）'"
          :aria-label="worker.busy ? '停止当前回合' : '发送消息'"
          @click="onSendClick"
        >
          <span class="send-icons" aria-hidden="true">
            <svg class="icon-send" width="16" height="16" viewBox="0 0 16 16" fill="none">
              <path d="M8 12.75V3.25M4.5 6.75 8 3.25l3.5 3.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
            <svg class="icon-stop" width="14" height="14" viewBox="0 0 16 16">
              <rect x="4" y="4" width="8" height="8" rx="1.5" fill="currentColor" />
            </svg>
          </span>
        </button>
      </div>
    </div>
    <!-- B3：lightbox（点击遮罩关闭） -->
    <div v-if="lightbox" class="lightbox" @click.self="lightbox = null">
      <img :src="lightbox" alt="图片预览" />
    </div>
  </div>
</template>

<style scoped>
/* 底 8，左右随阅读列（800 居中） */
.composer {
  flex: none;
  padding: 8px 0 12px;
}
/* D11：排队块（逐条可见；与 composer 同宽，accent 10% 底） */
.queue-block {
  width: min(100% - 48px, 800px);
  margin: 0 auto 6px;
  border: 1px solid color-mix(in srgb, var(--wcs-alias-accent) 28%, transparent);
  border-radius: var(--wcs-specific-radius-card);
  background: color-mix(in srgb, var(--wcs-alias-accent) 7%, transparent);
  overflow: hidden;
}
.queue-head {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 5px 10px 4px;
}
.queue-info {
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-accent);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.queue-act {
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  background: transparent;
  border: none;
  border-radius: var(--wcs-specific-radius-btn);
  padding: 2px 8px;
  cursor: pointer;
}
.queue-act:hover:not(:disabled) {
  background: var(--wcs-alias-hover);
  color: var(--wcs-alias-fg);
}
.queue-act:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}
.queue-list {
  display: flex;
  flex-direction: column;
  gap: 2px;
  max-height: 128px;
  overflow-y: auto;
  padding: 0 6px 6px 10px;
}
.queue-item {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  padding: 2px 4px;
  border-radius: var(--wcs-specific-radius-control);
}
.queue-item:hover {
  background: color-mix(in srgb, var(--wcs-alias-accent) 8%, transparent);
}
.queue-item-text {
  flex: 1;
  min-width: 0;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  cursor: text;
  border-radius: var(--wcs-specific-radius-control);
  padding: 1px 4px;
}
.queue-item-text:hover {
  background: color-mix(in srgb, var(--wcs-alias-accent) 10%, transparent);
  color: var(--wcs-alias-fg);
}
.queue-item.editing {
  background: color-mix(in srgb, var(--wcs-alias-accent) 12%, transparent);
}
.queue-item-edit {
  flex: 1;
  min-width: 0;
  height: 22px;
  font-size: var(--wcs-text-12);
  font-family: inherit;
  color: var(--wcs-alias-fg);
  background: var(--wcs-specific-composer-bg, var(--wcs-alias-bg));
  border: 1px solid var(--wcs-alias-accent);
  border-radius: var(--wcs-specific-radius-control);
  padding: 0 6px;
  outline: none;
}
.queue-item-x {
  flex: none;
  width: 18px;
  height: 18px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  border: none;
  border-radius: 50%;
  background: transparent;
  color: var(--wcs-alias-fg-dim);
  cursor: pointer;
}
.queue-item-x:hover {
  background: color-mix(in srgb, var(--wcs-alias-err) 16%, transparent);
  color: var(--wcs-alias-err);
}
.composer-shell {
  position: relative;
  width: min(100% - 48px, 800px);
  margin: 0 auto;
  border: 1px solid var(--wcs-alias-line-strong);
  /* 22px 对话大容器档（无 pack：无阴影、无玻璃；pack 层在 base.css） */
  border-radius: var(--wcs-alias-radius-composer);
  background: var(--wcs-specific-composer-bg);
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.composer-shell:focus-within {
  /* 1px focus-ring，不加 2px 外光（P1-16） */
  border-color: var(--wcs-alias-focus-ring);
}
.composer-shell.dragging {
  border-color: var(--wcs-alias-accent);
  border-style: dashed;
}
.composer-input {
  display: block;
  width: 100%;
  border: none;
  background: transparent;
  padding: 13px 16px 4px;
  min-height: 52px;
  max-height: 200px;
  outline: none;
  box-shadow: none;
  font-size: var(--wcs-text-15);
  line-height: 1.55;
}
.composer-input:focus {
  border: none;
  box-shadow: none;
}
.composer-toolbar {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 4px 10px 10px;
}
.tool-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 32px;
  height: 32px;
  border-radius: var(--wcs-specific-radius-btn);
  color: var(--wcs-alias-fg-dim);
  background: transparent;
  border: none;
  cursor: pointer;
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.tool-btn:hover {
  background: var(--wcs-alias-hover);
  color: var(--wcs-alias-fg);
}
.file-input {
  display: none;
}
.readonly-chip {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  height: 24px;
  padding: 0 10px;
  border-radius: var(--wcs-specific-radius-btn);
  background: var(--wcs-alias-chip);
  color: var(--wcs-alias-fg-muted);
  font-size: var(--wcs-text-12);
  font-weight: 500;
}
.spacer {
  flex: 1;
}
/* 发送圆：34px 固定品牌蓝；T7 发送⇄停止同格交叉淡切（双 icon 叠放 + 按压反馈） */
.send-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 34px;
  height: 34px;
  border-radius: 50%;
  flex: none;
  background: var(--wcs-specific-send-bg);
  color: var(--wcs-specific-send-fg);
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    opacity var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    transform var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.send-btn:hover:not(:disabled) {
  background: var(--wcs-alias-accent-hover);
}
.send-btn:active:not(:disabled) {
  transform: scale(0.96);
}
.send-btn:disabled {
  opacity: 0.4;
  cursor: not-allowed;
}
/* busy：停止态（灰底），icon 交叉淡切 */
.send-btn.busy {
  background: var(--wcs-alias-chip);
  color: var(--wcs-alias-fg);
}
.send-btn.busy:hover {
  background: var(--wcs-alias-active);
}
.send-icons {
  position: relative;
  width: 16px;
  height: 16px;
  display: block;
}
.send-icons svg {
  position: absolute;
  inset: 0;
  margin: auto;
  transition: opacity var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    transform var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.send-icons .icon-send {
  opacity: 1;
  transform: scale(1);
}
.send-icons .icon-stop {
  opacity: 0;
  transform: scale(0.7);
}
.send-btn.busy .send-icons .icon-send {
  opacity: 0;
  transform: scale(0.7);
}
.send-btn.busy .send-icons .icon-stop {
  opacity: 1;
  transform: scale(1);
}

/* ── B3：附件缩略图条 ─────────────────────────────────────────────── */
.attach-strip {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  padding: 10px 12px 0;
}
.attach-thumb {
  position: relative;
  width: 56px;
  height: 56px;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-btn);
  overflow: hidden;
}
.attach-thumb img {
  width: 100%;
  height: 100%;
  object-fit: cover;
  display: block;
  cursor: zoom-in;
}
.thumb-x {
  position: absolute;
  top: 2px;
  right: 2px;
  width: 18px;
  height: 18px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  border: none;
  border-radius: 50%;
  background: var(--wcs-alias-overlay);
  color: var(--wcs-alias-fg);
  cursor: pointer;
  opacity: 0.9;
}
.thumb-x:hover {
  background: var(--wcs-alias-err);
  color: var(--wcs-alias-on-err, #fff);
}
.drop-hint {
  display: flex;
  align-items: center;
  justify-content: center;
  width: 100%;
  height: 44px;
  border: 1px dashed var(--wcs-alias-accent);
  border-radius: var(--wcs-specific-radius-btn);
  color: var(--wcs-alias-accent);
  font-size: var(--wcs-text-12);
}
/* ── B3：@ picker ──────────────────────────────────────────────────── */
.at-picker {
  position: absolute;
  left: 12px;
  right: 12px;
  bottom: calc(100% - 4px);
  max-height: 260px;
  overflow: auto;
  background: var(--wcs-specific-modal-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-menu);
  padding: 4px;
  z-index: 20;
}
.at-empty {
  padding: 10px 12px;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
}
.at-item {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 6px 10px;
  border: none;
  border-radius: var(--wcs-specific-radius-btn);
  background: transparent;
  color: var(--wcs-alias-fg);
  font-size: var(--wcs-text-12);
  text-align: left;
  cursor: pointer;
}
.at-item svg {
  flex: none;
  color: var(--wcs-alias-fg-dim);
}
.at-item:hover,
.at-item.active {
  background: var(--wcs-alias-hover);
}
.at-item.active {
  color: var(--wcs-alias-accent);
}
.at-path {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.at-name {
  flex: none;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-muted);
}
/* ── B3：lightbox ──────────────────────────────────────────────────── */
.lightbox {
  position: fixed;
  inset: 0;
  display: grid;
  place-items: center;
  background: var(--wcs-alias-overlay);
  z-index: 240;
  cursor: zoom-out;
}
.lightbox img {
  max-width: min(90vw, 1200px);
  max-height: 90vh;
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-modal);
}
</style>
