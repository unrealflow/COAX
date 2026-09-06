<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import WcsSelect from './WcsSelect.vue';
import type { WcsOption } from './WcsSelect.vue';
import type { ElicitationSchemaProperty } from '../api/types';
import { respondElicitation, store } from '../stores/store';
import { vFocusTrap } from '../util/focusTrap';

const elicitation = computed(() => store.pending.elicitations[0] || null);
const eliValues = reactive<Record<string, unknown>>({});
const eliError = ref('');
/** B11：已提交（等 agent 继续；请求 resolved 后弹窗自动关）。 */
const eliSubmitted = ref(false);

const eliFields = computed(() => {
  const schema = elicitation.value?.schema;
  if (!schema) return [];
  const props = schema.properties || {};
  const required = new Set(schema.required || []);
  return Object.entries(props).map(([key, p]) => {
    const prop: ElicitationSchemaProperty = p || {};
    let type = 'string';
    if (prop.enum?.length) type = 'enum';
    else if (prop.type === 'boolean') type = 'boolean';
    else if (prop.type === 'number' || prop.type === 'integer') type = 'number';
    return { key, prop, type, required: required.has(key) };
  });
});

watch(elicitation, (e) => {
  for (const k of Object.keys(eliValues)) delete eliValues[k];
  eliError.value = '';
  eliSubmitted.value = false;
  if (!e) return;
  const schema = e.schema;
  for (const f of Object.keys(schema?.properties || {})) {
    const p: ElicitationSchemaProperty = schema?.properties?.[f] || {};
    if (p.default !== undefined) eliValues[f] = p.default;
    else if (p.type === 'boolean') eliValues[f] = false;
    else if (p.type === 'number' || p.type === 'integer') eliValues[f] = 0;
    else if (p.enum?.length) eliValues[f] = p.enum[0];
    else eliValues[f] = '';
  }
});

function eliEnumOptions(p: ElicitationSchemaProperty): WcsOption[] {
  return (p.enum || []).map((v) => ({ value: String(v), label: String(v) }));
}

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
  eliError.value = '';
  const ok = await respondElicitation(e.requestId, { values: { ...eliValues } });
  // B11 / R6-P0-2：成功 → 「已提交…」；失败 → 留在表单 + 错误 + 重试（不设 submitted）
  if (ok) {
    eliSubmitted.value = true;
  } else {
    eliError.value = '提交失败，请重试';
  }
}

function openEliUrl(): void {
  const url = elicitation.value?.url;
  if (url) window.open(url, '_blank', 'noopener');
}
</script>

<template>
  <!-- elicitation -->
  <div v-if="elicitation" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask">
    <div class="wcs-modal-card wide">
      <h3>Agent 请求输入</h3>
      <p v-if="elicitation.message" class="wcs-modal-desc eli-message">{{ elicitation.message }}</p>

      <template v-if="elicitation.mode === 'form'">
        <label v-for="f in eliFields" :key="f.key" class="wcs-field">
          <span>{{ f.prop.title || f.key }}{{ f.required ? ' *' : '' }}<template v-if="f.prop.description"> — {{ f.prop.description }}</template></span>
          <WcsSelect
            v-if="f.type === 'enum'"
            :model-value="String(eliValues[f.key] ?? '')"
            :options="eliEnumOptions(f.prop)"
            block
            @update:model-value="eliValues[f.key] = $event"
          />
          <input
            v-else-if="f.type === 'number'"
            v-model="eliValues[f.key]"
            type="number"
            :min="f.prop.minimum"
            :max="f.prop.maximum"
          />
          <WcsSelect
            v-else-if="f.type === 'boolean'"
            :model-value="eliValues[f.key] ? 'yes' : 'no'"
            :options="[{ value: 'yes', label: '是' }, { value: 'no', label: '否' }]"
            block
            @update:model-value="eliValues[f.key] = $event === 'yes'"
          />
          <input v-else v-model="eliValues[f.key]" type="text" />
        </label>
        <p v-if="!eliFields.length && !eliError" class="wcs-field-hint">（该请求未携带可填写字段）</p>
        <p v-if="eliError" class="wcs-field-danger">{{ eliError }}</p>
        <!-- B11：已提交态（等 agent 继续；请求 resolved 后弹窗自动关） -->
        <p v-if="eliSubmitted" class="eli-submitted">
          <span class="wcs-dot running"></span> 已提交，等待 agent 继续…
        </p>
        <div v-if="!eliSubmitted" class="wcs-modal-actions">
          <button type="button" class="wcs-btn" @click="respondElicitation(elicitation.requestId, { cancelled: true })">取消</button>
          <button type="button" class="wcs-btn primary" @click="submitElicitation">{{ eliError && eliError.startsWith('提交失败') ? '重试' : '提交' }}</button>
        </div>
      </template>

      <template v-else>
        <p class="eli-url wcs-mono">{{ elicitation.url || '' }}</p>
        <div class="wcs-modal-actions">
          <button type="button" class="wcs-btn" @click="respondElicitation(elicitation.requestId, { cancelled: true })">取消请求</button>
          <button type="button" class="wcs-btn primary" @click="openEliUrl">在新标签页打开</button>
        </div>
      </template>
    </div>
  </div>
</template>

<style scoped>
.eli-message {
  white-space: pre-wrap;
  word-break: break-word;
}
.eli-url {
  margin: 8px 0;
  padding: 8px 10px;
  background: var(--wcs-alias-code-bg);
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-control);
  font-size: var(--wcs-text-12);
  word-break: break-all;
}
/* B11：elicitation 已提交态 */
.eli-submitted {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 8px 0;
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-muted);
}
</style>
