<script setup lang="ts">
import './Composer.styles.css';
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { AgentCommandInfo, AttachImage, WorkerUiEntry } from '../api/types';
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
import { updatePendingText } from '../stores/storeHelpers';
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
const queueEditEl = ref<HTMLInputElement | null>(null);

function startQueueEdit(q: { id: number; text: string }): void {
  editingQueueId.value = q.id;
  editingQueueText.value = q.text;
  void nextTick(() => {
    // FE-19：模板 ref 定位（querySelector 在多实例下会命中错误节点）
    queueEditEl.value?.focus();
    queueEditEl.value?.select();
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

watch(
  () => [props.worker.workerId, props.worker.activeLocalId] as const,
  ([nextWid], prev) => {
    const prevWid = prev?.[0];
    if (prevWid && prevWid !== nextWid) saveDraft(prevWid, text.value);
    if (!prev || prevWid !== nextWid) {
      text.value = loadDraft(nextWid);
      histIdx.value = -1;
    }
    void nextTick(() => {
      fit();
      ta.value?.focus();
    });
  },
);
onMounted(() => {
  text.value = loadDraft(props.worker.workerId);
  fit();
  ta.value?.focus();
});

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
      return true;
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

const images = ref<AttachImage[]>([]);
const lightbox = ref<string | null>(null);
function onLightboxKey(e: KeyboardEvent): void {
  if (e.key !== 'Escape' || !lightbox.value) return;
  e.preventDefault();
  e.stopPropagation();
  lightbox.value = null;
}
watch(lightbox, (v) => {
  if (v) document.addEventListener('keydown', onLightboxKey, true);
  else document.removeEventListener('keydown', onLightboxKey, true);
});
onBeforeUnmount(() => document.removeEventListener('keydown', onLightboxKey, true));
const fileInput = ref<HTMLInputElement | null>(null);
const dragging = ref(false);

const MAX_IMAGES = 8;
const MAX_IMAGE_BYTES = 8 * 1024 * 1024;

function addFiles(files: FileList | File[]): void {
  const imgs = Array.from(files).filter((f) => f.type.startsWith('image/'));
  if (!imgs.length) return;
  // 仅跳过超限的那几张，合法的照常读取（对齐 ChatACP：逐文件拒绝而非整体放弃）。
  const fits = MAX_IMAGES - images.value.length;
  const tooBig = imgs.filter((f) => f.size > MAX_IMAGE_BYTES);
  const okSize = imgs.filter((f) => f.size <= MAX_IMAGE_BYTES);
  const accepted = okSize.slice(0, Math.max(0, fits));
  if (imgs.length > okSize.length) {
    toast(`${tooBig.length} 张图片超过 8MB 上限，已跳过（其余照常附加）`, 'error');
  } else if (okSize.length > accepted.length) {
    toast(`最多同时附加 ${MAX_IMAGES} 张图片（已有 ${images.value.length} 张），超出部分已忽略`, 'error');
  }
  for (const f of accepted) {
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

const atOpen = ref(false);
const atQuery = ref('');
const atPos = ref(-1);
const atIndex = ref(0);
const atFiles = ref<string[]>([]);
let atAllFiles: string[] | null = null;

// ── 斜杠命令内联面板（ChatACP composer palette 对齐）──────────────────
// 仅当 agent 汇报了 availableCommands（available_commands_update 捕获）时接管 '/'；
// 无命令则维持旧行为（空草稿 '/' 打开全局命令面板）。
const agentCommands = computed<AgentCommandInfo[]>(() => props.worker.availableCommands ?? []);
const slashOpen = ref(false);
const slashIdx = ref(0);
const slashFiltered = computed<AgentCommandInfo[]>(() => {
  if (!agentCommands.value.length) return [];
  if (!text.value.startsWith('/') || text.value.includes('\n')) return [];
  const q = text.value.trim().slice(1).toLowerCase();
  if (!q) return agentCommands.value.slice(0, 20);
  return agentCommands.value
    .filter(
      (c) =>
        c.name.toLowerCase().includes(q) || (c.description ?? '').toLowerCase().includes(q),
    )
    .slice(0, 20);
});
watch(slashFiltered, (list) => {
  if (!list.length) slashOpen.value = false;
  else slashOpen.value = true;
  slashIdx.value = 0;
});
function applySlash(cmd: AgentCommandInfo): void {
  text.value = `/${cmd.name} `;
  slashOpen.value = false;
  void nextTick(() => {
    const el = ta.value;
    el?.focus();
    const len = el?.value.length ?? 0;
    el?.setSelectionRange(len, len);
  });
}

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

async function send(): Promise<void> {
  const body = text.value.trim();
  const imgs = images.value;
  if (!body && !imgs.length) return;
  pushHistory(body);
  histIdx.value = -1;
  if (props.worker.busy) {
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
  // IME guard（dsh triple-guard 对齐）：确认输入法组合的任何按键都不进快捷路径
  // （此前只挡 Enter，候选词 ↑↓ 会被历史导航劫持）。
  if (e.isComposing || e.keyCode === 229) return;
  // 斜杠命令面板：门控在「过滤后的可见列表」上——无匹配时 Enter 落回发送语义
  // （对齐 ChatACP slash palette：↑↓ 边缘钳制不回绕，Enter/Tab 应用）。
  if (slashOpen.value && slashFiltered.value.length > 0) {
    if (e.key === 'ArrowDown') {
      e.preventDefault();
      slashIdx.value = Math.min(slashFiltered.value.length - 1, slashIdx.value + 1);
      return;
    }
    if (e.key === 'ArrowUp') {
      e.preventDefault();
      slashIdx.value = Math.max(0, slashIdx.value - 1);
      return;
    }
    if (e.key === 'Enter' || e.key === 'Tab') {
      e.preventDefault();
      const c = slashFiltered.value[slashIdx.value];
      if (c) applySlash(c);
      return;
    }
    if (e.key === 'Escape') {
      e.preventDefault();
      slashOpen.value = false;
      return;
    }
  }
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
    // '/' 打开命令面板：有 agent 命令时由内联斜杠面板接管（见 slashFiltered），
    // 无命令时保持旧行为——空草稿 '/' 打开全局命令面板。
    if (e.key === '/' && !text.value && !agentCommands.value.length) {
      e.preventDefault();
      toggleCommandPalette(true);
      return;
    }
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
  if (!e.shiftKey || e.ctrlKey || e.metaKey) {
    e.preventDefault();
    void send();
  }
}

function onShellMousedown(e: MouseEvent): void {
  const target = e.target as HTMLElement;
  if (target.closest('button, input, textarea, a, .at-picker, .attach-thumb')) return;
  e.preventDefault();
  ta.value?.focus();
}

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
            ref="queueEditEl"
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
      <!-- 斜杠命令面板（agent availableCommands；/ 前缀时出现） -->
      <div v-if="slashOpen && slashFiltered.length" class="at-picker slash-picker" data-ds-part="slash-picker" role="listbox" aria-label="命令面板">
        <button
          v-for="(c, i) in slashFiltered"
          :key="c.name"
          type="button"
          class="at-item slash-item"
          role="option"
          :aria-selected="i === slashIdx"
          :class="{ active: i === slashIdx }"
          @mousedown.prevent="applySlash(c)"
        >
          <span class="slash-name">/{{ c.name }}</span>
          <span v-if="c.description" class="at-name slash-desc">{{ c.description }}</span>
        </button>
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
          :title="worker.busy ? 'Stop（取消当前回合）· Ctrl+Shift+X' : '发送（Enter / Ctrl+Enter）'"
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
    <div v-if="lightbox" class="lightbox" role="dialog" aria-modal="true" aria-label="图片预览" @click.self="lightbox = null">
      <img :src="lightbox" alt="图片预览" />
    </div>
  </div>
</template>
