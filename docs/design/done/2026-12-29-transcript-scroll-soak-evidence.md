状态：已完成（2026-12-29 归档）

# 会话流 soak 滚动取证：先量「到底有没有滚」，再分滚动 / 加载

## 1. 背景

用户指出：soak 期间内存几乎不涨，怀疑「滚动因为 bug 基本没发生」，要求先把滚动本身记录下来；
允许改代码。此前 `--mem-soak-input` 只在 `StartTrace.Enabled` 下打一行日志，且 `to=`
是设置后当拍立刻读回的偏移，无法区分「被夹取 / 被跟随态覆盖 / 根本没设置」。

## 2. 改动

- 新增 `Services/ScrollSoakTrace.cs`（仅 `--mem-soak-input` 使用）：落盘
  `%COAX_MEM_LOG_DIR%\scroll-soak-yyyyMMdd.log`（缺省 `%LOCALAPPDATA%\Coax\logs`），
  每条追加写，失败静默停用。
- `Views/MainWindow.Lifecycle.cs` 的 soak 定时器逐拍记录：
  请求偏移 `req`、**下一拍布局完成后回读的偏移** `from`、`max` / `ext` / `vp`、
  三态 `mode`、列表条数 `items`、是否还有更早 `earlier`、已翻页数 `pages`、
  `kids`（面板子控件数）、`realized`（实现区间）；每 16 拍输出一行 `sum`
  （累计位移 `travel`、观测最小 / 最大偏移、`stuck`（本拍没动）、`unmoved`（请求 ≠ 回读）、
  以及实测最高的行：类型、折叠态、估高、字符数、正文控件宽高）。
- soak 到顶时像用户一样触发 `LoadEarlierCommand`（间隔 ≥ 7 拍，`CanExecute` 才执行），
  否则只在首屏窗口里来回。
- `Program.cs` 新增两个取证开关：
  - `--mem-soak-earlier-pages <n>`：最多翻 n 页，0 = 不限。翻满后只滚动不加载，
    用来把「滚动本身的增长」和「换页灌入历史的增长」分开量；
  - `--mem-soak-scroll-stop <秒>`：到点停止写偏移（日志照写），用来判断停手后对象是否回收。

## 3. 取证：滚动确实发生过，但此前只有 4.7 屏

第一次运行（180 s，未翻页）日志节选：

```
tick=3  from=0  req=250 max=2873 ext=3587 vp=714 items=112 realized=0..21
tick=8  from=2416 req=2166 max=2416 ext=3130 vp=714 items=112 realized=67..106
sum ticks=160 travel=39615 observedMin=0 observedMax=2667 items=106 …
```

- 滚动写入每拍都在生效（每拍 250 px，160 拍累计 39,615 px），`mode=Browsing`；
- 但 `max` 只有 **2,667 px（4.7 屏）**，列表 **106–112 行**——`--load-session` 只恢复了尾部窗口，
  soak 在同一个窗口里来回扫了 15 遍。这就是「基本没有滚动」的实际形态：不是偏移没写进去，
  是**可滚的行程只有几屏**。

## 4. 取证：翻页后行程与加载量

同一会话（`01a28900-…`，214 MB 档案），到顶自动翻页：

| 运行 | 时长 | 拍数 | 累计位移 | 翻页 | 条数 | 观测最大偏移 |
|---|---|---|---|---|---|---|
| 不翻页 | 180 s | 661 | 39,615 px | 0 | 106 | 2,667 |
| 翻页不限 | 300 s | 1,121 | 264,895 px | 19 | 218 | 23,960 |
| 翻页不限 | 180 s | 661 | 154,546 px | 15 | 191 | 16,517 |
| 翻页上限 10 | 300 s | 976 | 237,628 px | 10 | 155 | 11,456 |

日志同时给出每拍回读到的偏移，`stuck` / `unmoved` 集中在翻页后的锚定还原窗口
（一次性约 4 拍写回被锚点补偿覆盖，之后恢复），不是滚动失效。

## 5. 取证：滚动 / 加载分开量

翻页上限 10、条数固定 155 后，纯滚动 136 s：

- `travel` 102,116 → 237,628 px（+135,500 px），`items` 恒为 155、`pages` 恒为 10；
- `priv` 382 → 420 MB，`heap` 在 118–195 MB 之间锯齿；内存日志 `alloc=2,427 MB/300 s`、
  `gc=175/160/42`、`compact=1`。

同一形态下把滚动在 150 s 停掉（`--mem-soak-scroll-stop 150`）：

- `travel` 冻结在 143,708 px，`heap` 稳定 173 MB，`priv` 368–369 MB；
- 140 s（滚动中）与 250 s（停手 100 s 后）两份 full dump：
  - 对象总数 **1,670,086 → 1,619,845**，托管 **184.5 → 190.9 MB**；
  - `StyleInstance` 56,460 → 55,684、`StyleClassActivator` 234,903 → 227,226、
    `DynamicResourceExpression` 38,753 → 38,744：**回落**；
  - `CompositionDrawListVisual` 7,379 → 8,496、`ServerCompositionDrawListVisual` 7,379 → 8,496：
    停手后仍小幅增加；
  - 字节增量几乎全部落在堆空闲（`Free` +6.9 MB）与取证自身的排队操作
    （`DispatcherOperation` +1.1 MB）。

结论：滚动期间的增长是**活动期对象 churn + GC 段增长**，停手即停；没有随滚动次数无界的托管泄漏。
滚动中的主要 churn 来自回收容器反复挂树 / 离树时新建的样式与组合对象（容器与控件树已复用），
与行内容无关。

## 6. 观察（非本轮结论）

- 首屏窗口的实测最高行是一条 6,528 字的 `AssistantRow`：在 366 px 正文列下实测 **6,137 px**
  （估高 2,220），其中 6,000 多像素都在这条行内部——此时滚动条在动、新行不会实现，观感即「滚不动」。
  该 366 px 是默认布局（1440 窗口 + 左栏 280 + 右栏 720）下的真实正文列宽，不是排版错误。
- 空闲压缩被 `--mem-soak-input` 每 250 ms 的 `NoteActivity` 一直挡住，长时间连续滚动时
  `compact` 只在收尾出现一次，`frag` 可到 50 MB 量级。

## 7. 复现

```powershell
# 隔离根
$env:CHATACP_HOME="$scratch\home"; $env:LOCALAPPDATA="$scratch\local"
$env:COAX_MEM_LOG_DIR="$scratch\logs"; $env:COAX_MEM_LOG_INTERVAL_MS='15000'
# 翻页上限 10，150 s 停手
Coax.Desktop.exe --mock --no-leader --cwd D:\SDK\COAX `
  --load-session 01a28900-3fa6-7f51-9c1b-d05396f8cae8 --mem-soak-input `
  --mem-soak-earlier-pages 10 --mem-soak-scroll-stop 150 --exit-after 310
```

产物：`logs\scroll-soak-<日期>.log`、`logs\memory-<日期>.log`；dump 用
`dotnet-dump collect --type Full -p <pid>` + `dumpheap -stat -ignoreGCState`。

## 8. 遗留

- 回收容器保持挂树（只移出视口）能否消掉挂树 / 离树的样式与组合对象 churn，进 `BACKLOG.md`。
- `--load-session` 只恢复尾部窗口属取证路径；live 会话由 agent `session/load` 灌入，窗口保持 400 行。
