# 2026-12-10 空态建议 chip 与「新建 Worker」圆角收方

> 状态：已修复并验证（Mock）。需求来自用户截图反馈：空态三条建议 chip 与 rail 主键
> 「+ 新建 Worker」呈「彻底的椭圆」，应为略方的圆角矩形，参考 ChatACP。

## 1. 量测（参考图 `image-9f59cb70…png`，595×653）

- 缩放标定：AGENT 下拉高 35 物理像素，ChatACP `--control-h: 28px`，即 1.25×。
- chip 高 41 物理 = 32.8 CSS，边框 1px。左上角轮廓按圆拟合 r≈20.5 物理 = 16.4 CSS，
  等于高度一半：参考图的 chip 实际仍是胶囊（与 ChatACP `next.css` 及 0.24.6 产物的
  `border-radius:999px` 一致），只是 chip 宽仅约 161 CSS（4.9:1），视觉读作圆角矩形。
- 「新建 Worker」在 ChatACP 的同源样式是 `.top-btn.primary`（100% 宽 / 32 高 / 999px）。
- 结论：用户要的是「比现在的长胶囊更方」，圆角取 ChatACP 的 `--radius-chip: 12px` 档位。

## 2. 落地

| 选择器 | 位置 | 之前 | 之后 |
|---|---|---|---|
| `Button.suggestionChip` | `Themes/CoaxControls.axaml:2954` | `CoaxRadiusPill`（999） | `CoaxRadiusMd`（12） |
| `Button.workerSuggestionChip` | `Themes/CoaxControls.axaml:1703` | `CoaxRadiusPill` | `CoaxRadiusMd` |
| `Button.newWorker`（两处重复声明） | `Themes/CoaxControls.axaml:1414` / `1424` | `CoaxRadiusPill` | `CoaxRadiusMd` |

`CoaxRadiusMd` 的值是 12（`App.axaml:49`）。宽度与布局未动：chip 仍 360 宽，主键仍全宽；
本轮只改圆角。

## 3. 验证（Mock，非 Live）

- `pwsh -File build.ps1 -Dev -Fast`：0 Warning / 0 Error（23.1 s）。
- `pwsh -File run.ps1 -Dev -Shot <tmp> -ShotExit -Quiet -Wait -NoBuild`：exit 0，120 PNG，
  `err.txt` 0 字节。
- style dump：`Button.suggestionChip [360x31] r=12,12,12,12`；
  `Button.newWorker [231x32] r=12,12,12,12`；`Button.workerSuggestionChip [147x31] r=12,12,12,12`。
- PNG 像素拟合（`00j-session-tabs.png`，newWorker 实心底 `#FF3E4452`）：中段最左 x=728，
  顶行首个实心像素 x=739（r=12 在 1px 深度处内缩约 11.1），y=136 处 x=731（理论 731.1）。
- 证据：`docs/evidence/2026-12-10-chip-corner/`（两张 PNG + `measure.txt`）。

## 4. 未做与边界

- 未做 `-Live` 目视；未跑单测（用户口径：同意编译、不跑测试、不改测试）。
- 参考图 chip 宽约 161 CSS，Coax chip 为 360 CSS。若后续要求更贴近参考的紧凑比例，
  需另外把 chip 从 `HorizontalAlignment=Stretch` 改为内容宽居中；本轮未改，
  避免超出「圆角收方」的范围。
