import './Composer.styles.css';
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
const fileInput = ref<HTMLInputElement | null>(null);
const dragging = ref(false);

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

const atOpen = ref(false);
const atQuery = ref('');
const atPos = ref(-1);
const atIndex = ref(0);
const atFiles = ref<string[]>([]);
let atAllFiles: string[] | null = null;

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
    if (e.key === '/' && !text.value) {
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
  if (e.isComposing || e.keyCode === 229) return;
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
