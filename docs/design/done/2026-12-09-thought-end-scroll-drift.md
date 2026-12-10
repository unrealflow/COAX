# 2026-12-09 思考结束后会话流逐轮上移

> 状态：已实现，`build.ps1 -Dev -Fast` 0 Warning / 0 Error；逐轮上移的视觉效果待用户实测。
> 用户原话（2026-12-09）：本次修改后，出现思考内容然后思考内容消失后，Chat 内容整体会往上移，多来几次后就上移到看不见了。
> 范围：只改 `TranscriptAutoScroll` 的跟随落点与留白回收。折叠三态、折叠外观、会话内容列居中保持原样。
> 前一轮（折叠当拍不回滚）见 `2026-12-09-thought-end-scroll-jank.md`。

## 1. 根因

- 折叠时「收缩吸收」会把夹回量补成底部留白（`_shrinkReserve`），让当拍视口完全不动。这段留白计入 `Extent`，
  所以 `MaxOffset` 比内容末尾更靠下。
- 跟随 / 跳底的落点用的是 `MaxOffset`：折叠后内容只要增长，追帧就朝留白里的「底部」下移，
  屏幕上整段内容随之向上移动，底部留下空白。
- 另有一处泄漏：偏移还原待办（`_pendingRestoreOffset`）期间到来的内容增长，回吐分支被直接跳过，
  那段留白永久多留；留白越多，每次追底上移得越多，累计到上限 1500px 后内容移出视口。
- 追帧触发用的是原始 `e.ExtentDelta.Y`：留白自己抬高 `Extent` 也会启动追帧，把视口推进留白。

## 2. 落地

| 文件 | 改动 |
|---|---|
| `Controls/TranscriptAutoScroll.cs` | 新增 `FollowTarget = Max(0, MaxOffset − _shrinkReserve)`，`JumpToEnd` / `Tick` / 预算耗尽的瞬时落点都用它 |
| 同上 | `Tick` 在落点比当前偏移更靠上时停表退出：跟随不回拽视口 |
| 同上 | 追帧触发改用扣掉留白变化的 `contentDelta`，留白抬高 `Extent` 不再启动追帧 |
| 同上 | 还原待办期间的增长记入 `_deferredReclaim`，`CancelPendingRestore` 兑现还原时按量交还留白 |

- 吸收收缩的还原路径不变：`TryRestoreOffset` 仍按含留白的 `MaxOffset` 把偏移还原到折叠前位置。
- `ResetShrinkReserve` 先清空记账再撤销待办，避免同一拍两次改写 `Padding`。

## 3. 取证状态

- 构建：`build.ps1 -Dev -Fast -NoKill -NoElevate`，0 Warning / 0 Error。
- 改动后的 fold 快档探针跑了两次：一次 31/31 全绿，一次 30/31，红项落在既有的
  `anchor.following expand`（`headerOnScreen=False`、`clamp=True`、`seen=30/30`）；该段是锚定断言，本轮未改其路径。
- 改动前的一轮全量 fold 探针（`thought.end` / `chase` / `follow.smooth`）为 0 个 `ok=False`，作为对照。
- **未验证**：真实宿主多轮「思考出现 → 消失」后的视觉效果与逐轮偏移；等用户实测。
- 未跑全量取证（`-Full`）与 `-Live`。

## 4. 边界与代价

- 跟随态在留白存在时停在「内容末尾」，留白不会再把内容推离视口；留白仍按后续增长等价回吐。
- 显式导航（滚轮 / `End` / 跳转）与吸收收缩的还原走原路径，语义不变。
- 探针等待缩放的尝试（见 `done/2026-12-09-probe-feedback-loop.md` §6.1）在 `thought.end` 上产生假红，已撤回，
  不影响本轮的跟随落点改动。
