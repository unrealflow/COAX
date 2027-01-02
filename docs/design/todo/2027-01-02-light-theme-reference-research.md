# 亮色主题配色与可读性参考调研：dsh 桌面版 / ZCode / OpenBot（2027-01-02）

> 状态：**调研结论（未实施）**。只读分析本机 dsh 桌面版 `app.asar`、ZCode 与 OpenBot 临时浅克隆源码；未修改 COAX 源码，未运行三款产品界面，未做像素采样。提交前已删除临时克隆与脚本。
> 关联：`desktop/Coax.Desktop/Services/CoaxPalette.cs`（内置 Light 当前值 `#ffffff / #f3f3f3 / #ececec / #005fb8 / #1f2328 / #5d6673 / #d0d7de`）、`docs/design/BACKLOG.md` §2.32。

## 0. 合同（5 行）

- **目标**：记录 dsh 桌面版、ZCode、OpenBot 亮色主题的权威来源与色值，提炼共性/差异，给出可直接落到 COAX 内置 Light 的取值建议。
- **非目标**：不修改任何 COAX 源码，不运行三款产品做截图或像素对照，不评估深色主题与代码高亮全量色板。
- **验收证据**：每款产品给出可追溯版本/commit/文件路径与关键令牌色值；对比度按 WCAG 2.1 相对亮度公式计算并标明底色口径；建议值给出同一口径的对比度。
- **允许放宽项**：ZCode 的 Tailwind 4 默认色阶与 dsh 的 Tailwind 无关色值需按默认值换算，已在正文标注 `INFERRED`；未查证项集中列在 §7。
- **时间盒**：单轮只读取证 + 文档提交；不构建、不跑 COAX 探针。

## 1. 结论先行

1. **三款亮色都不是“纯白通铺”**：dsh 页面底 `#ffffff` 但侧栏 `#f9fafb`、模块/选择器 `#f5f6f7`；ZCode 页面底 `#f8f8f8`、侧栏 `#f0f0f0`、卡片/输入 `#ffffff`；OpenBot 画布/侧栏 `#f5f5f6`、frame `#e8e8eb`、surface/sheet `#ffffff`。降低页面亮度的办法是**压低页面底、保留白色或近白表面**，而不是整体加灰。
2. **正文都保持高对比且偏近黑**：dsh `#0f1115`（对白底 18.90:1）、ZCode `#171717`（对 `#f8f8f8` 16.88:1）、OpenBot `#141414`（对 `#f5f5f6` 16.91:1）。三者都不使用纯黑作大段正文，靠 15–19:1 维持清晰。
3. **次级文本均守住 AA**：dsh 次级 `#61666b`（5.80:1）、ZCode 70% 中性黑（6.39–6.58:1）、OpenBot muted `#6b6b70`（对画布 4.86:1）。**极弱文本是分水岭**：dsh caption `#adb2b8` 仅 2.13:1、ZCode `subtlest` 40% 透明仅 2.52:1，只适合非关键提示/装饰；OpenBot 则把 placeholder 做到 `#5c5c61`（6.65:1），是三款里最清晰的。
4. **边框与 hover/选中靠低对比叠层**：边框为黑 7%–16% 等效细线；hover 为黑/蓝灰 5%–6% 叠层；选中为中性浅灰或浅蓝（dsh 强调选中 `#e4edfd`、sidebar active `#ebedf2`，ZCode 黑 5%/#f0f0f0，OpenBot `#e8e8eb`/accent-soft 12%）。不靠加粗边框或深灰底块分层。
5. **强调色分两类路线**：dsh 用深蓝 `#4176e6` 作链接/信息色、主按钮用近黑 `#0f1115`；ZCode 的 Zai 主题主品牌色为黑白 `#000000`，蓝色 `#0066dd` 只承担信息/交互语义；OpenBot 蓝色强调填充 `#007cf7`，但用于白底文字的 `accent-text` 压深到 `#0064c8`。亮蓝填充配白字在三款里普遍接近或低于 4.5:1（OpenBot `#007cf7` 4.02、dsh `#4176e6` 4.23），COAX 应取更深一档蓝。
6. **对 COAX 的具体建议**：内置 Light 改为底 `#f6f7f9`、面板 `#eef0f4`、次要面板 `#e7eaef`、正文 `#1b1f24`、次级 `#58616d`、占位（沿用 `CoaxMuted`）`#58616d`（若拆独立令牌可用 `#5f6976`）、边框 `#d0d7de`、强调 `#0a5fb8`；hover 保持 `CoaxRowHoverBg` 派生约 `#e9eaec`，选中/高亮取浅蓝 `#dbe8f8`（或 Accent 14% 叠底约 `#d5e2f0`）。核心文本/次级/占位/白字强调对比度全部 ≥ 4.5:1，页面底从 255 降到约 247，去掉纯白刺眼感。`CONFIRMED`（数值计算）；视觉观感未上机验证。

## 2. 取证口径与版本来源

| 产品 | 版本 / commit | 实际取证来源 | 亮色选择器 / 机制 |
|---|---|---|---|
| dsh 桌面版 | `@deepseek-ai/dsh-desktop` 与 `@deepseek-ai/dsh-client-ui-theme` 均 `0.3.0-rc.5`（`DeepSeek Harness.exe` FileVersion `0.3.0-rc.5`） | 本机 `D:\ProgramData\DeepSeek Harness\resources\app.asar` 内 `dsh/node_modules/@deepseek-ai/dsh-client-ui-theme/src/styles/design-platform.css`、`src/styles/base.css`、`src/boot-theme.ts`、`src/client` 对应组件 CSS；载入路径 `dsh-client-ui-layout/src/client/AppFrame.module.css`、`dsh-client-ui-conversation/src/client/skeleton/InputBar.module.css` | 默认 `body` 即亮色；暗色覆盖挂在 `body[data-ds-dark-theme]`。首屏提示 `boot-theme.ts` 亮底 `#fff` |
| ZCode | `zai-org/ZCode` v4.2.0，commit `82a618d43999f50b22115cfba5d602ec2c6b9e8b`（2026-12-07，`chore: sync ZCode source v4.2.0`） | 临时浅克隆 `packages/ui/src/styles.css`（`.theme-zai-light` 第 638–803 行）、`packages/ui/src/useTheme.ts`、`packages/ui/src/components/ui/input.tsx`、`packages/ui/src/LexicalChatInput.tsx`、`docs/ui/zai-themes.md` | 根节点 class `theme-zai-light`（`theme` = `light` 会规范化到此）；旧 `light` 变量作为无 class 时的底层回退 |
| OpenBot | `openbot-hub/openbot` v0.99.0，commit `6bf5af1b2aee532962a1761fbce0bc874e23e202`（2027-01-02，`Wait for a page to apply a dropdown choice before reporting a failure (#47320)`） | 临时浅克隆 `packages/brand/src/tokens-light.css`（`:root[data-openbot-color-scheme="light"]`）、`packages/brand/src/tokens.css`（根默认/暗色基值）、`src/renderer/src/styles/shell.css`（第 4–5 行同时引入 `tokens.css` 与 `tokens-light.css`）、`packages/brand/package.json` | 根属性 `data-openbot-color-scheme="light"`；亮色文件覆盖基础令牌，根 `tokens.css` 提供 `--openbot-accent: #007cf7` 等未覆盖项 |

说明：

- 对比度统一用 sRGB 相对亮度公式 `(Lmax+0.05)/(Lmin+0.05)`；半透明前景/背景先按 `alpha` 与底色合成再计算，文中均注明底色。
- ZCode 大量使用 `var(--color-neutral-900/950)`，`styles.css` 未显式声明该色阶；根样式 `@import "tailwindcss"`（`tailwindcss ^4.2.2`），因此按 Tailwind 4 默认 `neutral-900 = oklch(0.205 0 0)` 换算为 `#171717`、`neutral-950 = oklch(0.145 0 0)` 换算为 `#0a0a0a`。此项为 `INFERRED`（依赖 Tailwind 默认主题表）。
- ZCode `--color-foreground-subtle` / `--color-foreground-subtlest` 为 `color-mix(in oklab, neutral-900 70%/40%, transparent)`；对比度按线性 sRGB alpha 合成近似（视觉上 sRGB/oklab 混色略有差异）。
- 三款产品均未实际启动截图或像素采样；所有数值来自源码/asar 文本，实际渲染值可能受字体抗锯齿、GPU 合成、透明玻璃叠层影响。

## 3. 三款亮色主题取值

### 3.1 dsh 桌面版（0.3.0-rc.5）

来源令牌表：`design-platform.css` 中 `body`（亮色默认）与静态色阶；组件映射见表注。

| 类别 | 令牌 / 组件路径 | 亮色值 | 备注 |
|---|---|---|---|
| 页面底 | `--dsw-alias-bg-base` | `#ffffff`（bluish-00） | `boot-theme.ts` 首屏同为 `#fff` |
| 侧栏 / 面板底 | `--dsw-specific-sidebar-fill`；`AppFrame.module.css` sidebarCol | `#f9fafb`（bluish-50） | 与页面底仅 6 级灰差 |
| 浮层/层底 | `bg-layer-1/2/3`；`card-fill`；`menu` | `#ffffff`；`#fafafa`（neutral-50）；`rgba(252,253,254,0.7)` | 暗色下三层递增，亮色几乎全白靠描边/投影分层 |
| 输入框底 | `--dsw-specific-input-major`；`Input.module.css .wrap` 用 `bg-layer-1` | `#ffffff`；`#ffffff` | 聚焦描边改用 `state-business-primary`（`#4176e6`） |
| 次要控件/选择器底 | `--dsw-specific-selector` | `#f5f6f7`（bluish-60） | `tip` 同值 |
| 主文本 | `--dsw-alias-label-primary` | `#0f1115`（bluish-1000） | 18.90:1 对白底 |
| 次级文本 | `--dsw-alias-label-secondary` | `#61666b`（bluish-700） | 5.80:1 对白底 |
| 三级/输入占位 | `--dsw-alias-label-tertiary`；`Input.module.css ::placeholder`、`SearchField` | `#81858c`（bluish-600） | 3.71:1 对白底 |
| 输入区占位（composer） | `--dsw-alias-label-caption`；`InputBar.module.css .placeholder` | `#adb2b8`（bluish-400） | 2.13:1 对白底，仅装饰/提示级别 |
| 边框/分隔 | `--dsw-alias-border-l1/l2/l3/l4` | `rgba(0,0,0,0.04 / 0.10 / 0.12 / 0.16)` | 选中描边 `border-selected` `#adb2b8` |
| 强调色 | 链接/信息 `--dsw-alias-link`、`state-business-primary`、`button-info-fill` = deepseek-500；品牌主按钮 `--dsw-alias-brand-primary` | 蓝 `#4176e6`；主按钮近黑 `#0f1115`（hover `#434346` 即 bluish-750） | info hover 亮色反升到 deepseek-400 `#7aaaff` |
| hover | `--dsw-alias-interactive-bg-hover`；`hover-accent`；`active` | `rgba(38,49,72,0.06)`；`rgba(38,49,72,0.14)`；`rgba(38,49,72,0.10)` | 另有 `hover-solid` `#f1f3f5`（bluish-75） |
| 选中 | `sidebar-nav-item-active`；`sidebar-nav-item-active-accent`；`button-ghost-active-fill` | `#ebedf2`（bluish-100）；`#e4edfd`（deepseek-100）；`#ebedf2` | `appearance-selected-border` `bluish-700`；`border-selected` `bluish-400` |
| 语义色 | success / error / warn-label / done | `#22c55e` / `#ec1313` / `#dd8629` / `#7c3aed` | 浅底上 success 2.28:1、warn 2.79:1，不适合直接当小号正文色 |

### 3.2 ZCode（v4.2.0，`82a618d`）

来源：`packages/ui/src/styles.css` `.theme-zai-light`（638–803 行）；根回退段（282 行起）。`docs/ui/zai-themes.md` 说明 `light` 偏好会规范化到 `zai-light`，默认持久化值是 `zai-dark`（不是亮色）。

| 类别 | 令牌 | 亮色值 | 备注 |
|---|---|---|---|
| 页面底 | `--color-background` | `#f8f8f8` | 根回退为 `neutral-50` `#fafafa` |
| 侧栏 / 面板底 | `--color-sidebar`；`--color-panel` / `--color-header` | `#f0f0f0`；`#ffffff` / `#ffffff` | tab 底 `#f0f0f0`、tab-active `#ffffff` |
| 卡片/输入框/浮层底 | `--color-card` / `--color-input` / `--color-popover` / `--color-menu` | 均 `#ffffff` | popover-header `#f8f8f8`；surface `rgba(13,13,13,0.03)`；user bubble `rgba(13,13,13,0.05)` |
| 主文本 | `--color-foreground` → `neutral-900` | `#171717`（`INFERRED`：Tailwind 4 默认 `oklch(0.205 0 0)`） | 对 `#f8f8f8` 16.88:1 |
| 次级文本 | `--color-foreground-subtle` | `neutral-900` 70% 透明；在 `#f8f8f8` 上合成 ≈ `#5b5b5b` | 6.39:1；在白底 ≈ `#5d5d5d` 6.58:1 |
| 三级/占位文本 | `--color-foreground-subtlest`；`input.tsx` `placeholder:text-foreground-subtlest`；`LexicalChatInput.tsx` 对话输入占位同用此类 | `neutral-900` 40% 透明；在 `#f8f8f8` 上 ≈ `#9e9e9e`，白底 ≈ `#a2a2a2` | 2.52–2.55:1，明显低于 AA；仅适合非关键提示 |
| 边框/分隔 | `--color-border`；`--color-border-hover`；`--color-input-border-focused` | `rgba(13,13,13,0.10)`；`rgba(13,13,13,0.15)`；`var(--color-border-hover)` | 聚焦边框在 Zai light 下取 15% 而不是品牌黑 |
| 强调色 | `--color-brand`；`--color-primary`；`--color-accent`；`--color-interaction-ask-foreground` / surface | `#000000`；`#000000` / 前景 `#ffffff`；`#ebf4ff`；`#0066dd` / `#ebf4ff` | 语义蓝另见 terminal-blue `#0b7fff`；黑白 Zai 品牌色是主按钮/品牌主色 |
| hover | `--color-hover`、`--color-surface-hover`；`--color-menu-hover` | `rgba(13,13,13,0.05)`；`#f0f0f0` | surface-hover 同为 5% 黑 |
| 选中 | `--color-selected`；`--color-card-selected`；`--color-tab-active` | `rgba(13,13,13,0.05)`；`var(--color-input)` = `#ffffff`；`#ffffff` | 另有 `--color-accent` `#ebf4ff` 浅蓝底；find-highlight `#fff4eb` / active `#ffb26b` |
| 语义色 | success / destructive / warning | `#1e8a3e` / `#e03131` / `#e07b00` | 浅底对比度约 4.15–4.25（page），边缘接近 AA；surface 文字见 `#166b32`、`#914e00`、`#b42020` |

### 3.3 OpenBot（v0.99.0，`6bf5af1`）

来源：`packages/brand/src/tokens-light.css`（选择器 `:root[data-openbot-color-scheme="light"]`）与 `packages/brand/src/tokens.css` 根默认；`src/renderer/src/styles/shell.css:4-5` 同时引入两份样式。

| 类别 | 令牌 | 亮色值 | 备注 |
|---|---|---|---|
| 页面底 / 画布 | `--openbot-bg-canvas` | `#f5f5f6` | frame `#e8e8eb`；sheet-inset `#f0f0f2`；tabs-bar `#ececee` |
| 侧栏 / 面板底 | `--openbot-bg-sidebar` / `--openbot-bg-frame` | `#f5f5f6` / `#e8e8eb` | sheet/grouped/surface 另为 `#ffffff` |
| 输入框 / 卡片 / 控件底 | `--openbot-bg-sheet`、`bg-surface`、`bg-control`；`bg-control-hover` / active | `#ffffff`；`#f0f0f2` / `#e8e8eb` | `bg-surface-raised` `#fcfcfc`；玻璃态 surface `rgba(20,20,20,0.04)`，hover `0.07` |
| 主文本 | `--openbot-text-primary` | `#141414` | 对 `#f5f5f6` 16.91:1 |
| 次级文本 | `--openbot-text-secondary`；`--openbot-text-muted` | `#3a3a3c`；`#6b6b70` | muted 对画布 4.86:1、白底 5.30:1；`settings-text-muted` / `text-readable` 用 `rgba(20,20,20,0.6)` |
| 占位文本 | `--openbot-text-placeholder` | `#5c5c61` | 对白底 6.65:1；比 muted 更深，是三款中唯一显著高于 AA 的占位色 |
| 弱文本 | `--openbot-text-dim` | `#8e8e93` | 对画布 2.99:1，仅装饰/不关键状态 |
| 边框/分隔 | `--openbot-border`；`--openbot-border-strong`；`--openbot-border-grouped` | `rgba(20,20,20,0.07)`；`rgba(20,20,20,0.10)`；`#e3e3e6` | glass-border `rgba(20,20,20,0.12)`；focus 取 `text-muted` |
| 强调色 | `--openbot-accent`（根 `tokens.css`）；亮色覆盖 `accent-text` / `accent-hover` / soft | `#007cf7`；`#0064c8` / `#006ad4` / `rgba(0,124,247,0.12)` | 强调上的前景 `--openbot-text-on-accent` = `#ffffff`；soft/strong alpha 12% / 26% |
| hover | `--openbot-hover`；`--openbot-glass-surface-hover`；`--openbot-bg-control-hover` | `rgba(20,20,20,0.05)`；`rgba(20,20,20,0.07)`；`#f0f0f2` | 另有 accent-soft 12% 作浅蓝活动底 |
| 选中 | `--openbot-bg-control-active`；accent-soft / strong | `#e8e8eb`；`rgba(0,124,247,0.12)` / `rgba(0,124,247,0.26)` | 勾选/强调选中走 accent-soft，通用控件按下走 control-active |
| 语义色 | success / warning / danger 及各自 `-text` | `#1fa85a` / `#f08a00` / `#e8222d`；文字 `#187a41` / `#9c5200` / `#c0141d` | 文字版明显压深，白底对比 5.39 / 5.80 / 6.25 |

## 4. 关键文本对比度汇总（WCAG 2.1）

| 产品 | 前景色 | 底色 | 对比度 | 结论 |
|---|---|---|---|---|
| dsh | `#0f1115` 主文本 | `#ffffff` | 18.90 | 远超 AAA |
| dsh | `#61666b` 次级 | `#ffffff` / `#f9fafb` | 5.80 / 5.55 | 达 AA |
| dsh | `#81858c` 三级/输入占位 | `#ffffff` | 3.71 | 低于 AA 4.5 |
| dsh | `#adb2b8` caption/composer 占位 | `#ffffff` | 2.13 | 仅装饰级 |
| dsh | `#4176e6` 链接/信息按钮 | `#ffffff` | 4.23 | 略低于 AA |
| dsh | `#22c55e` / `#ec1313` / `#dd8629` | `#ffffff` | 2.28 / 4.50 / 2.79 | 仅 error 踩线 AA |
| ZCode | `#171717` 主文本 | `#f8f8f8` / `#ffffff` | 16.88 / 17.93 | 远超 AAA |
| ZCode | 70% 中性黑（≈`#5b5b5b`）次级 | `#f8f8f8` / `#ffffff` | 6.39 / 6.58 | 达 AA |
| ZCode | 40% 中性黑（≈`#9e9e9e`）占位 | `#f8f8f8` / `#ffffff` | 2.52 / 2.55 | 低于 AA |
| ZCode | `#0066dd` ask 前景 | `#ebf4ff` | 4.80 | 达 AA |
| ZCode | `#ffffff` 主按钮 | `#000000` | 21.00 | 最高 |
| OpenBot | `#141414` 主文本 | `#f5f5f6` / `#ffffff` | 16.91 / 18.42 | 远超 AAA |
| OpenBot | `#3a3a3c` 次级 | `#f5f5f6` | 10.42 | 清晰 |
| OpenBot | `#6b6b70` muted | `#f5f5f6` / `#ffffff` | 4.86 / 5.30 | 达 AA |
| OpenBot | `#5c5c61` 占位 | `#ffffff` | 6.65 | 高于 AA |
| OpenBot | `#8e8e93` dim | `#f5f5f6` | 2.99 | 仅装饰级 |
| OpenBot | `#0064c8` accent-text | `#f5f5f6` / `#ffffff` | 5.27 / 5.74 | 达 AA |
| OpenBot | `#ffffff` 对 accent `#007cf7` | `#007cf7` | 4.02 | 低于 AA（正文） |
| COAX 当前 | `#1f2328` / `#5d6673` | `#ffffff` / `#ececec` | 15.80 / 4.92 | 当前已达 AA，但页面纯白刺眼 |

## 5. 三款共性与差异

### 5.1 共性

- **白底不是纯白通铺，而是“亮页面 + 白表面 + 浅灰面板”**：三款都用 1–3 级细微灰差区分页面/侧栏/控件；dsh 最克制（页面 `#fff`、侧栏 `#f9fafb`），ZCode 与 OpenBot 更明确（页面 `#f8f8f8`/`#f5f5f6`，卡片/输入回白）。
- **主文本用近黑而非纯黑**：`#0f1115` / `#171717` / `#141414`，都维持 16.9–18.9:1；降低了纯黑的硬对比但仍远超 AAA。
- **次级文本守住 AA**：`#61666b`、70% 中性黑、`#6b6b70` 均在 4.86–6.58:1；说明“降亮度”不能以牺牲次级文字可读性为代价。
- **边框/分隔低对比**：黑系 4%–16% 透明，不靠深色实线；层级主要靠底色阶梯、圆角、投影和留白。
- **hover/选中用轻量叠层**：hover 统一约 5%–6% 前景叠层；选中用浅灰或 accent 11%–16% 浅蓝。
- **语义色区分“填充色”和“文字色”**：OpenBot 明确拆出 `success-text #187a41` / `danger-text #c0141d` / `warning-text #9c5200`；ZCode 也有 `-surface-foreground` 变体。亮色下直接拿高饱和填充色当小字，对比度容易不足。

### 5.2 差异

- **dsh：低对比 chrome，强调保守**。面板几乎全白，层级靠 0.5px 边框和阴影；三级/caption 文本压到 3.71/2.13，输入占位明显偏淡。蓝色只做链接/信息，主按钮反而是近黑；玻璃/菜单有独立浅色半透明值。适合“安静、信息密度高”的桌面工具，但不要照搬它的弱文本。
- **ZCode：黑白品牌 + 灰色画布 + 白色卡片**。Zai light 的品牌主色是纯黑，蓝色只在 ask/终端/图表里出现；页面 `#f8f8f8` 与侧栏 `#f0f0f0`、卡片 `#ffffff` 分工清楚。占位符用 40% 透明黑（约 2.5:1）是三款里最弱的可读性选择，COAX 不应跟随。
- **OpenBot：令牌最体系化、文字分级最完整**。除 hover/selected 外，还单独提供 `bg-control`、`bg-surface-raised`、`glass-surface`、`text-readable`、`placeholder` 和每个语义色的 `-text` 版本；`placeholder #5c5c61` 比 muted 还深，优先保证输入提示可读。唯一要注意的是亮蓝填充 `#007cf7` 配白字只有 4.02:1，需要正文场景改用 `#0064c8` 文字色或压深填充。
- **强调色路线差异**：dsh/OpenBot 是蓝色强调体系，ZCode 是黑白品牌 + 蓝色语义。COAX 当前是蓝色强调（`#005fb8`），延续蓝色体系即可，取更深一档蓝同时保住白字与蓝字对比度。

## 6. 对 COAX 内置 Light 的具体取值建议

当前值见 `desktop/Coax.Desktop/Services/CoaxPalette.cs:94-127`（`BuiltinLight`）；占位符通过 `Themes/PagePanels.axaml:398` 的 `TextBox.field` 绑定 `CoaxMuted`。以下仅为取值建议，本次未改源码。

### 6.1 建议色表

| 语义 | COAX 字段/派生令牌 | 当前值 | 建议值 | 关键对比度（建议值） |
|---|---|---|---|---|
| 页面底 | `Background` / `CoaxBg` | `#ffffff` | **`#f6f7f9`** | 正文 15.45:1；比纯白低约 8 级亮度，去掉刺眼感 |
| 面板 | `Panel` / `CoaxPanel` / `CoaxNavBg` | `#f3f3f3` | **`#eef0f4`** | 与页面有 8 级灰差，冷灰不脏；正文 14.51:1 |
| 次要面板 | `PanelAlt` / `CoaxPanelAlt` / `CoaxPanelAlt*` | `#ececec` | **`#e7eaef`** | 与面板再有 7 级层次；`CoaxFieldBg` 92% 叠底 ≈ `#e8ebf0`；正文 13.73:1 |
| 正文 | `Text` / `CoaxFg` | `#1f2328` | **`#1b1f24`** | 对底 15.45:1、对面板 14.51:1、对次要面板 13.73:1 |
| 次级 | `Muted` / `CoaxMuted` | `#5d6673` | **`#58616d`** | 对底 5.86:1、面板 5.50:1、次要面板 5.20:1、输入底 5.25:1 |
| 占位 | 当前复用 `CoaxMuted`；若拆独立令牌 | `#5d6673` | **`#58616d`（沿用 Muted）**；独立令牌可用 **`#5f6976`** | 对输入底 `#e8ebf0` 5.25:1（Muted）/ 4.66:1（独立占位）；对页面 5.20:1 |
| 边框/分隔 | `Line` / `CoaxLine` | `#d0d7de` | **`#d0d7de`（保持）** | 对底约 1.36:1，仅作分隔/轮廓，不承担文本可读性；可微调到 `#ced5de` 不加粗 |
| 强调 | `Accent` / `CoaxAccent` / `CoaxAccentAlt` | `#005fb8` | **`#0a5fb8`** | 白字对强调 6.28:1；强调对底 5.86:1、面板 5.17:1、次要面板 5.21:1；浅蓝高亮上 5.06:1 |
| hover | `CoaxRowHoverBg`（派生 `Over(Text,0.06,bg)`） | 约 `#f0f1f2`（由原 Text 派生） | 保持 6% 派生，新值约 **`#e9eaec`**；如需显式值用 `#e9ebee` | 与底差约 4–5 级，接近三款的 5% 黑叠层；不改文字对比度 |
| 选中/高亮 | `Highlight` / `CoaxHighlight`；`CoaxGlassRowSelected` / `CoaxAccent14/16` | `#dbeafe` | **`#dbe8f8`**；行选中可用 Accent 14% 叠底约 **`#d5e2f0`** | 正文对 `#dbe8f8` 13.34:1；强调对 `#dbe8f8` 5.06:1、对 `#d5e2f0` 4.78:1 |

补充：

- 语义色当前 `Ok #1a7f37`、`Warn #9a6700`、`Err #cf222e`、`Running #0969da`、`Purple #8250df` 在新底 `#f6f7f9` 上分别约 4.74 / 4.54 / 5.00 / 4.84 / 4.71:1，均 ≥ AA，可保持不动（`Ok/Warn` 接近 4.5，若再调低底色亮度需复算）。
- `CoaxAccentFg` 由 `LuminanceOf(Accent) > 0.6` 选深/白字；`#0a5fb8` 亮度远低于 0.6，会自动选白色，白字对比 6.28:1。
- 若同步保留 `TextSelection #b3d7ff`、`SelectionInactive #eaeef2`，建议与新底协调为 `#b8d9fa` / `#e9edf2`，避免新浅灰底上选中条偏亮；此项属于可选统一。

### 6.2 如何做到“不过亮”且文字清晰

1. **降低页面底，不降低正文黑**：页面从 `#ffffff` 降到 `#f6f7f9`（亮度 255→约 247，与 OpenBot `#f5f5f6`、ZCode `#f8f8f8` 同区间），正文保持近黑 `#1b1f24`，对比度仍有 15.45:1。降低的是纸面反光，不是文字锐度。
2. **用相邻 6–8 级灰差做层次**：`#f6f7f9 → #eef0f4 → #e7eaef` 三档各差 6–8 级，接近 dsh 的 `#fff → #f9fafb → #f5f6f7` 和 OpenBot 的 `#f5f5f6 → #e8e8eb → #ffffff`。层次靠低差级联而不是浓重灰块，页面整体观感更轻。
3. **边框/阴影克制**：沿用当前 `#d0d7de`（约 1.36:1），不要进一步加深；与三款 7%–16% 黑边框同量级。卡片/输入通过白或浅灰底差 + 低透明边框区分。
4. **弱文本最低守 4.5:1**：次级 `#58616d` 在所有表面保持 5.2–5.9:1；占位若复用 `CoaxMuted` 为 5.25:1（输入底），若拆独立令牌取 `#5f6976` 仍有 4.66:1。明确不复制 dsh caption（2.13）或 ZCode `subtlest`（2.52）的极弱取值到承载信息的文本；这类低对比只适合装饰线、禁用态或纯图标水印。
5. **强调蓝取深一档**：`#0a5fb8` 比 OpenBot `#007cf7`（白字 4.02）和 dsh `#4176e6`（白字 4.23）更深，白字 6.28:1、蓝字在白底/浅蓝底 4.78–5.86:1 均过 AA；同时比纯黑主按钮柔和，保留 COAX 的蓝色品牌感。
6. **hover/选中只加浅色薄层**：hover 保持 6% 正文叠层（≈`#e9eaec`）；选中用 `#dbe8f8` 或 Accent 14% 叠底（`#d5e2f0`），正文/强调在选中底上仍 ≥4.7:1，不采用深灰选中块。
7. **语义色区分填充与文字**：现有语义色在新底上已 ≥4.54:1；后续新增状态徽章/提示文本时，优先用类似 OpenBot 的 `-text` 深色变体（或沿用当前 Ok/Warn/Err/Running/Purple），不要直接拿浅色填充绿/橙当小字。

### 6.3 落地位置与后续验证建议（本次未改）

- 落点：`desktop/Coax.Desktop/Services/CoaxPalette.cs` 的 `BuiltinLight` 字面值；占位符在 `Themes/PagePanels.axaml:398` 通过 `CoaxMuted` 生效，若拆独立占位令牌需同时调整该绑定。
- 真机验收建议：按 AGENTS.md §5 用 `pwsh scripts/agent/probe.ps1` 的 Light 场景回读布局树/像素采样，重点核对：页面底采样接近 `#f6f7f9`、侧栏/面板 `#eef0f4`、输入壳/字段 `#e8ebf0`、正文/次级/占位在 `#ffffff`、`#eef0f4`、`#e7eaef` 上的实际渲染对比；检查 hover/选中/聚焦边框在真实渲染中的可辨识度。本次调研未执行这些验证。

## 7. 未查证项与限制

- **未实际启动/截图/像素采样**：三款产品的桌面界面未在本轮运行，色值全部来自 asar/源码；实际渲染可能受字体平滑、GPU、透明玻璃、macOS vibrancy 等影响。
- **ZCode `neutral-900/950` 值**：来自 Tailwind 4.2.2 默认色阶换算（`oklch(0.205 0 0)` → `#171717`，`0.145` → `#0a0a0a`），`styles.css` 内未显式声明；若项目在构建期覆盖了 `@theme` 色阶，需以实际构建产物复核。`INFERRED`。
- **ZCode `text-muted-foreground`**：`textarea.tsx` 的占位类引用 `text-muted-foreground`，但本轮未在 `styles.css` 中找到对应 `--color-muted-foreground` 定义（可能来自 `shadcn/tailwind.css` 或构建期主题），未作为主结论采信；主输入 `LexicalChatInput.tsx` 与普通 `input.tsx` 已确认使用 `foreground-subtlest`。
- **ZCode oklab `color-mix` 合成**：对比度按 sRGB alpha 合成近似；`color-mix(in oklab, ...)` 实际混色在感知空间，合成灰值可能有 1–2 个灰阶差异。
- **dsh 桌面运行时令牌**：取自 `app.asar` 内 `dsh-client-ui-theme` 源码样式文件及组件样式；未验证运行时是否存在用户主题覆盖或平台差异（例如 macOS vibrancy 会改菜单/侧栏玻璃值）。`dsh` 的 `lib/client.js` 为压缩 bundle，未逐字比对 CSS 注入结果。
- **OpenBot 亮色启用链**：已确认 `tokens-light.css` 被 `src/renderer/src/styles/shell.css` 引入、选择器为 `:root[data-openbot-color-scheme="light"]`；未验证运行时谁写入该属性、以及桌面玻璃/移动端是否另有覆盖。
- **COAX 建议值**：对比度为静态计算值，未在 COAX 真机浅色主题上渲染验证；未修改任何源码、未跑 `build.ps1` / `probe.ps1`。建议落地后按 §6.3 做真机截图/布局树复核。
- 临时克隆与脚本清理：本轮结束后已删除 `%TEMP%\coax-light-research`（ZCode/OpenBot 克隆与导出文件）以及 `%TEMP%\coax-asar-*.js`、`%TEMP%\coax-contrast*.js`。
