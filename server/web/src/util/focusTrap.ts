// ─────────────────────────────────────────────────────────────────────────────
// B12：弹窗焦点陷阱（Vue 自定义指令 v-focus-trap）。
//  - 打开：记录触发元素（还原焦点用），聚焦弹窗内第一个可聚焦元素
//  - Tab / Shift+Tab 在弹窗内循环；关闭（unmount）后焦点还原到触发元素
// 用法：<div v-focus-trap class="wcs-modal-mask" role="dialog" aria-modal="true">
// ─────────────────────────────────────────────────────────────────────────────

export interface FocusTrapEl extends HTMLElement {
  __trapOpener?: HTMLElement | null;
  __trapKey?: (e: KeyboardEvent) => void;
}

function focusables(el: HTMLElement): HTMLElement[] {
  const sel =
    'button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), a[href], [tabindex]:not([tabindex="-1"])';
  return Array.from(el.querySelectorAll<HTMLElement>(sel)).filter((x) => x.offsetParent !== null);
}

export const vFocusTrap = {
  mounted(el: FocusTrapEl): void {
    el.setAttribute('tabindex', '-1');
    el.__trapOpener = document.activeElement as HTMLElement | null;
    // 聚焦弹窗内第一个可聚焦元素
    requestAnimationFrame(() => {
      const first = focusables(el)[0];
      if (first) first.focus();
    });
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Tab') return;
      const items = focusables(el);
      if (!items.length) return;
      const first = items[0];
      const last = items[items.length - 1];
      const active = document.activeElement as HTMLElement | null;
      if (e.shiftKey) {
        if (active === first || (active && !el.contains(active))) {
          e.preventDefault();
          last.focus();
        }
      } else if (active === last || (active && !el.contains(active))) {
        e.preventDefault();
        first.focus();
      }
    };
    el.addEventListener('keydown', onKey);
    el.__trapKey = onKey;
  },
  unmounted(el: FocusTrapEl): void {
    if (el.__trapKey) el.removeEventListener('keydown', el.__trapKey);
    const opener = el.__trapOpener;
    if (opener && document.contains(opener)) opener.focus();
  },
};
