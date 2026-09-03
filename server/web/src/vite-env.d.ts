/// <reference types="vite/client" />

/** B4：mathjax 浏览器组件包（副作用导入：注册全局 window.MathJax）。 */
declare module 'mathjax/tex-chtml.js';

declare module '*.vue' {
  import type { DefineComponent } from 'vue';
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const component: DefineComponent<Record<string, never>, Record<string, never>, any>;
  export default component;
}
