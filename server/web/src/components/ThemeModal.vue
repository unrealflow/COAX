<script setup lang="ts">
import { computed, ref, watch } from 'vue';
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
import { closeModal, store } from '../stores/store';
import { vFocusTrap } from '../util/focusTrap';

// ── 主题包（~/.chatacp/theme-packs，Codex-Dream-Skin 包格式）──────────

const themeOpen = computed(() => store.modal?.kind === 'theme');
const packs = ref<ThemePackMeta[]>([]);
const packLoading = ref(false);
const packError = ref('');
const activePack = ref<string | null>(null);
/** C5：密度档位（comfortable / standard / compact）。 */
const density = ref<ThemeDensity>(getDensity());
const DENSITIES: Array<{ id: ThemeDensity; label: string; desc: string }> = [
  { id: 'comfortable', label: '舒适', desc: '宽松间距' },
  { id: 'standard', label: '标准', desc: '默认' },
  { id: 'compact', label: '紧凑', desc: '高信息密度' },
];

function pickDensity(d: ThemeDensity): void {
  density.value = d;
  applyDensity(d);
}

watch(themeOpen, (open) => {
  if (!open) return;
  packError.value = '';
  activePack.value = getCurrentPackId();
  void loadPacks();
});

async function loadPacks(): Promise<void> {
  packLoading.value = true;
  try {
    packs.value = await listThemePacks();
  } catch (e) {
    packError.value = (e as Error).message || '读取主题包目录失败';
  } finally {
    packLoading.value = false;
  }
}

/** 回到基础 dark/light（并卸载主题包）。 */
async function pickBase(t: 'dark' | 'light'): Promise<void> {
  clearThemePack();
  applyTheme(t);
  activePack.value = null;
}

async function pickPack(id: string): Promise<void> {
  packError.value = '';
  try {
    await applyThemePack(id);
    activePack.value = id;
  } catch (e) {
    packError.value = (e as Error).message || '应用主题包失败';
  }
}
</script>

<template>
  <!-- 主题（560：基础平涂预览 + 包壁纸缩略） -->
  <div v-if="themeOpen" v-focus-trap role="dialog" aria-modal="true" class="wcs-modal-mask" @mousedown.self="closeModal">
    <div class="wcs-modal-card xwide">
      <h3>主题</h3>
      <div class="theme-base-row">
        <button
          type="button"
          class="theme-opt"
          :class="{ active: !activePack && getTheme() === 'dark' }"
          @click="pickBase('dark')"
        >
          <span class="theme-swatch">
            <i class="sw sw-1" style="background: #1f1f1e"></i>
            <i class="sw sw-2" style="background: #2c2c2a"></i>
            <i class="sw sw-3" style="background: #417cdd"></i>
          </span>
          <span class="theme-opt-name">深色</span>
        </button>
        <button
          type="button"
          class="theme-opt"
          :class="{ active: !activePack && getTheme() === 'light' }"
          @click="pickBase('light')"
        >
          <span class="theme-swatch">
            <i class="sw sw-1" style="background: #f8f8f6"></i>
            <i class="sw sw-2" style="background: #ffffff"></i>
            <i class="sw sw-3" style="background: #417cdd"></i>
          </span>
          <span class="theme-opt-name">浅色</span>
        </button>
        <span class="spacer"></span>
        <button
          v-if="activePack"
          type="button"
          class="wcs-btn sm"
          title="卸载主题包，回到基础主题"
          @click="pickBase(getTheme())"
        >
          恢复默认
        </button>
      </div>
      <!-- C5：密度档位 -->
      <div class="theme-density-row">
        <span class="density-label">密度</span>
        <button
          v-for="d in DENSITIES"
          :key="d.id"
          type="button"
          class="density-opt"
          :class="{ active: density === d.id }"
          :title="d.desc"
          @click="pickDensity(d.id)"
        >{{ d.label }}</button>
      </div>
      <p class="wcs-field-hint">
        主题包目录：<code>~/.chatacp/theme-packs</code>（放入即用，可带壁纸 / 玻璃）
      </p>
      <div v-if="packLoading" class="wcs-empty">读取中…</div>
      <div v-else-if="packError" class="wcs-field-danger">{{ packError }}</div>
      <div v-else-if="!packs.length" class="wcs-empty">
        目录内暂无主题包<br />
        <span class="dim">将 theme.json + theme.css（+ 背景图）放入上述目录即可</span>
      </div>
      <div v-else class="theme-pack-list">
        <button
          v-for="p in packs"
          :key="p.id"
          type="button"
          class="theme-pack-item"
          :class="{ active: activePack === p.id }"
          :title="`${p.id} · ${p.appearance}`"
          @click="pickPack(p.id)"
        >
          <span class="tp-thumb">
            <img v-if="p.image" :src="p.image" alt="" loading="lazy" />
          </span>
          <span class="tp-main">
            <span class="tp-name">{{ p.name }}</span>
            <span class="tp-meta">{{ p.appearance }}{{ p.hasImage ? ' · 壁纸' : ' · 平涂' }}</span>
          </span>
          <svg
            class="tp-check"
            :class="{ show: activePack === p.id }"
            width="14"
            height="14"
            viewBox="0 0 16 16"
            fill="none"
            aria-hidden="true"
          >
            <path d="M3.5 8.5l3 3 6-6.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </button>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* ── 主题：基础平涂预览（无壁纸）── */
.theme-base-row {
  display: flex;
  align-items: center;
  gap: 10px;
  margin: 10px 0 8px;
}
.theme-opt {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 6px;
  padding: 10px;
  border: 1px solid var(--wcs-alias-line-strong);
  border-radius: var(--wcs-specific-radius-card);
  background: transparent;
  cursor: pointer;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.theme-opt:hover {
  border-color: var(--wcs-alias-fg-faint);
}
.theme-opt.active {
  border-color: var(--wcs-alias-focus-ring);
}
.theme-swatch {
  display: flex;
  width: 72px;
  height: 40px;
  border-radius: var(--wcs-specific-radius-control);
  overflow: hidden;
}
.sw {
  flex: 1;
}
.theme-opt-name {
  font-size: var(--wcs-text-13);
  font-weight: 500;
}
/* C5：密度档位 */
.theme-density-row {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 10px 0 8px;
}
.density-label {
  font-size: var(--wcs-text-12);
  color: var(--wcs-alias-fg-dim);
  flex: none;
}
.density-opt {
  padding: 3px 12px;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-btn);
  background: transparent;
  color: var(--wcs-alias-fg-muted);
  font-size: var(--wcs-text-12);
  cursor: pointer;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.density-opt:hover {
  color: var(--wcs-alias-fg);
  background: var(--wcs-alias-hover);
}
.density-opt.active {
  color: var(--wcs-alias-fg);
  border-color: var(--wcs-alias-focus-ring);
  background: color-mix(in srgb, var(--wcs-alias-accent) 12%, transparent);
}

/* ── 主题包列表：64 高 + 72×40 缩略 ── */
.theme-pack-list {
  max-height: 280px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
  margin-top: 8px;
}
.theme-pack-item {
  display: flex;
  align-items: center;
  gap: 12px;
  width: 100%;
  min-height: 64px;
  text-align: left;
  padding: 8px 12px;
  border: 1px solid var(--wcs-alias-line);
  border-radius: var(--wcs-specific-radius-card);
  background: transparent;
  cursor: pointer;
  transition: border-color var(--wcs-alias-motion-fast) var(--wcs-alias-ease-out);
}
.theme-pack-item:hover {
  background: var(--wcs-specific-row-hover);
}
/* 选中 = 1px focus 描边（非蓝块） */
.theme-pack-item.active {
  border-color: var(--wcs-alias-focus-ring);
}
.tp-thumb {
  width: 72px;
  height: 40px;
  flex: none;
  border-radius: var(--wcs-specific-radius-control);
  background: var(--wcs-alias-chip);
  overflow: hidden;
  display: block;
}
.tp-thumb img {
  width: 100%;
  height: 100%;
  object-fit: cover;
  display: block;
}
.tp-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.tp-name {
  font-size: var(--wcs-text-13);
  font-weight: 500;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.tp-meta {
  font-size: var(--wcs-text-11);
  color: var(--wcs-alias-fg-dim);
}
.tp-check {
  flex: none;
  color: var(--wcs-alias-accent);
  visibility: hidden;
}
.tp-check.show {
  visibility: visible;
}

.spacer {
  flex: 1;
}
</style>
