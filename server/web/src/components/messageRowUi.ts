import { ref, watch, onBeforeUnmount, type Ref } from 'vue';
import { prefillComposer, store } from '../stores/store';

/** R7-B2 lightbox Esc + a11y wiring (no focus-trap). */
export function useMsgImgLightbox(imgLightbox: Ref<string | null>): void {
  function onImgLightboxKey(e: KeyboardEvent): void {
    if (e.key !== 'Escape' || !imgLightbox.value) return;
    e.preventDefault();
    e.stopPropagation();
    imgLightbox.value = null;
  }
  watch(imgLightbox, (v) => {
    if (v) document.addEventListener('keydown', onImgLightboxKey, true);
    else document.removeEventListener('keydown', onImgLightboxKey, true);
  });
  onBeforeUnmount(() => document.removeEventListener('keydown', onImgLightboxKey, true));
}

export type QuoteSel = { text: string; x: number; y: number } | null;

/** R7: selection quote → composer via prefill. */
export function useMsgQuote() {
  const quoteSel = ref<QuoteSel>(null);
  function onMsgMouseUp(e: MouseEvent): void {
    const root = e.currentTarget as HTMLElement | null;
    if (!root) return;
    const sel = window.getSelection();
    const t = sel?.toString()?.trim() || '';
    if (!t || t.length < 2) {
      quoteSel.value = null;
      return;
    }
    try {
      const anchor = sel?.anchorNode;
      if (anchor && !root.contains(anchor)) {
        quoteSel.value = null;
        return;
      }
    } catch {
      quoteSel.value = null;
      return;
    }
    quoteSel.value = {
      text: t,
      x: Math.min(e.clientX + 8, window.innerWidth - 80),
      y: Math.max(8, e.clientY - 36),
    };
  }
  function applyQuote(): void {
    const q = quoteSel.value?.text?.trim();
    quoteSel.value = null;
    const id = store.selectedWorkerId;
    if (!q || !id) return;
    const quoted = q.split('\n').map((l) => `> ${l}`).join('\n') + '\n\n';
    prefillComposer(id, quoted);
  }
  function clearQuoteSel(): void {
    quoteSel.value = null;
  }
  return { quoteSel, onMsgMouseUp, applyQuote, clearQuoteSel };
}
