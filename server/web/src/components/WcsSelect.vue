<script setup lang="ts">
// 自绘下拉（Cindy 契约：pill 触发器 + 12px 面板 + 8px 行高亮 + 面板宽 = 触发器宽）。
// 支持分组、键盘导航、禁用项、底部动作槽（如「＋ 添加工作区」）。
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue';

export interface WcsOption {
  value: string;
  label: string;
  title?: string;
  disabled?: boolean;
  group?: string;
}

const props = withDefaults(
  defineProps<{
    modelValue: string;
    options: WcsOption[];
    placeholder?: string;
    disabled?: boolean;
    title?: string;
    small?: boolean;
    block?: boolean;
    /** 占位型下拉（如「打开脚本…」）：modelValue 不对应任何选项时显示 placeholder。 */
    placeholderMode?: boolean;
  }>(),
  { placeholder: '请选择…', title: '', small: false, block: false, placeholderMode: false },
);

const emit = defineEmits<{
  (e: 'update:modelValue', value: string): void;
  (e: 'change', value: string): void;
}>();

const open = ref(false);
const root = ref<HTMLElement | null>(null);
const triggerEl = ref<HTMLElement | null>(null);
const panelEl = ref<HTMLElement | null>(null);
const activeIdx = ref(-1);

const selected = computed(() => props.options.find((o) => o.value === props.modelValue) || null);
const displayLabel = computed(() => {
  if (selected.value) return selected.value.label;
  return props.placeholder;
});

const groups = computed(() => {
  const out: Array<{ group: string; items: WcsOption[] }> = [];
  for (const o of props.options) {
    const g = o.group ?? '';
    const last = out[out.length - 1];
    if (last && last.group === g) last.items.push(o);
    else out.push({ group: g, items: [o] });
  }
  return out;
});

function choose(o: WcsOption): void {
  if (o.disabled) return;
  open.value = false;
  if (o.value !== props.modelValue) {
    emit('update:modelValue', o.value);
    emit('change', o.value);
  } else if (props.placeholderMode) {
    // 占位型下拉：重复选择同一项也要可触发。
    emit('update:modelValue', o.value);
    emit('change', o.value);
  }
}

/** 面板宽度 = 触发器宽（下限 208，避免窄触发器截断选项；左右边对齐 Cindy 契约）。 */
async function syncPanelWidth(): Promise<void> {
  await nextTick();
  const trig = triggerEl.value;
  const panel = panelEl.value;
  if (!trig || !panel) return;
  const w = Math.max(trig.offsetWidth, 208);
  panel.style.width = `${w}px`;
}

function toggle(): void {
  if (props.disabled) return;
  open.value = !open.value;
  if (open.value) {
    activeIdx.value = props.options.findIndex((o) => o.value === props.modelValue);
    void syncPanelWidth();
  }
}

function close(): void {
  open.value = false;
}

function onDocMousedown(e: MouseEvent): void {
  if (root.value && !root.value.contains(e.target as Node)) close();
}

function moveActive(delta: number): void {
  const n = props.options.length;
  if (!n) return;
  let i = activeIdx.value;
  for (let step = 0; step < n; step++) {
    i = (i + delta + n) % n;
    if (!props.options[i]?.disabled) break;
  }
  activeIdx.value = i;
}

function onKeydown(e: KeyboardEvent): void {
  if (props.disabled) return;
  if (!open.value) {
    if (e.key === 'ArrowDown' || e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      toggle();
    }
    return;
  }
  if (e.key === 'Escape') {
    e.preventDefault();
    close();
  } else if (e.key === 'ArrowDown') {
    e.preventDefault();
    moveActive(1);
  } else if (e.key === 'ArrowUp') {
    e.preventDefault();
    moveActive(-1);
  } else if (e.key === 'Enter') {
    e.preventDefault();
    const o = props.options[activeIdx.value];
    if (o) choose(o);
  }
}

onMounted(() => document.addEventListener('mousedown', onDocMousedown));
onBeforeUnmount(() => document.removeEventListener('mousedown', onDocMousedown));

defineExpose({ close });
</script>

<template>
  <div
    ref="root"
    class="wcs-select"
    :class="{ open, small: props.small, block: props.block, disabled: props.disabled }"
    tabindex="-1"
    @keydown="onKeydown"
  >
    <button
      ref="triggerEl"
      type="button"
      class="wcs-select-trigger"
      :title="props.title || displayLabel"
      :disabled="props.disabled"
      @click="toggle"
    >
      <slot name="label-left"></slot>
      <span class="wcs-select-label" :class="{ ph: !selected }">{{ displayLabel }}</span>
      <svg class="wcs-select-chevron" width="10" height="10" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <path d="M4 6l4 4 4-4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
      </svg>
    </button>
    <div v-if="open" ref="panelEl" class="wcs-select-pop" role="listbox">
      <template v-for="(g, gi) in groups" :key="gi">
        <div v-if="g.group" class="wcs-select-group">{{ g.group }}</div>
        <button
          v-for="o in g.items"
          :key="o.value"
          type="button"
          class="wcs-select-item"
          :class="{ active: o.value === props.modelValue, act: props.options[activeIdx]?.value === o.value }"
          :disabled="o.disabled"
          :title="o.title || o.label"
          role="option"
          :aria-selected="o.value === props.modelValue"
          @click="choose(o)"
          @mousemove="activeIdx = props.options.indexOf(o)"
        >
          <svg
            class="wcs-select-check"
            :class="{ show: o.value === props.modelValue }"
            width="12"
            height="12"
            viewBox="0 0 16 16"
            fill="none"
            aria-hidden="true"
          >
            <path d="M3.5 8.5l3 3 6-6.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
          <span class="wcs-select-item-label">{{ o.label }}</span>
        </button>
      </template>
      <div v-if="!props.options.length" class="wcs-select-item ph">（无选项）</div>
      <div v-if="$slots.footer" class="wcs-select-footer">
        <slot name="footer"></slot>
      </div>
    </div>
  </div>
</template>

<style scoped>
.wcs-select {
  position: relative;
  display: inline-flex;
  min-width: 0;
  outline: none;
}
.wcs-select.block {
  display: flex;
  width: 100%;
}
/* 触发器：pill、高 28（small 24）、1px Board、0 12、12/500 */
.wcs-select-trigger {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  max-width: 100%;
  height: 28px;
  padding: 0 12px;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-btn);
  background: var(--wcs-specific-btn-bg);
  color: var(--wcs-alias-fg);
  font-size: var(--wcs-text-12);
  font-weight: 500;
  white-space: nowrap;
  transition: background var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out),
    border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.wcs-select.small .wcs-select-trigger {
  height: 24px;
  padding: 0 10px;
}
.wcs-select-trigger:hover:not(:disabled) {
  background: var(--wcs-specific-btn-hover);
}
.wcs-select.open .wcs-select-trigger {
  border-color: var(--wcs-alias-focus-ring);
}
.wcs-select-trigger:disabled {
  opacity: 0.45;
}
.wcs-select-label {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.wcs-select-label.ph {
  color: var(--wcs-alias-fg-placeholder);
  font-weight: 400;
}
.wcs-select-chevron {
  flex: none;
  color: var(--wcs-alias-fg-dim);
  transition: transform var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.wcs-select.open .wcs-select-chevron {
  transform: rotate(180deg);
}
/* 面板：宽 = 触发器（JS 同步），12px、padding 6、浮层菜单阴影档 */
.wcs-select-pop {
  position: absolute;
  top: calc(100% + 4px);
  left: 0;
  max-height: 300px;
  overflow: auto;
  background: var(--wcs-specific-popover-bg);
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  box-shadow: var(--wcs-alias-shadow-menu);
  z-index: 120;
  padding: 6px;
}
.wcs-select-group {
  padding: 6px 10px 2px;
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
  user-select: none;
}
.wcs-select-item {
  display: flex;
  align-items: center;
  gap: 6px;
  width: 100%;
  text-align: left;
  padding: 5px 10px;
  /* inner 档：下拉行高亮 8px */
  border-radius: var(--wcs-specific-radius-control);
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg);
  white-space: nowrap;
}
.wcs-select-check {
  flex: none;
  color: var(--wcs-alias-accent);
  visibility: hidden;
}
.wcs-select-check.show {
  visibility: visible;
}
.wcs-select-item-label {
  overflow: hidden;
  text-overflow: ellipsis;
}
.wcs-select-item.active {
  font-weight: 500;
}
.wcs-select-item:hover:not(:disabled),
.wcs-select-item.act:not(:disabled) {
  background: var(--wcs-specific-row-hover);
}
.wcs-select-item:disabled {
  opacity: 0.4;
  cursor: not-allowed;
}
.wcs-select-item.ph {
  color: var(--wcs-alias-fg-placeholder);
}
.wcs-select-footer {
  margin-top: 4px;
  padding-top: 4px;
  border-top: 1px solid var(--wcs-alias-line);
}
</style>
