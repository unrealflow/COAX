# NativeAOT 全量迁移与 IL/AOT 对比

> 日期：2026-11-27（任务单日期 2026-11-24）
> 范围：`D:\SDK\COAX`（`desktop\Coax.Desktop`、`Coax.Acp`、`Coax.MockAgent`、`Coax.Spike`；`server\ChatACP.WorkerServer.Core`、`ChatACP.WorkerServer.Tests`）
> 验收基准：用户原话「准备切换到完全使用 NativeAOT，必须修复所有 NativeAOT 兼容性问题，不兼容的依赖替换为兼容或自写，并另外添加 NativeAOT 单独的 Build 和 Run 脚本，与现有的 IL 的 Build 和 Run 进行包体大小、运行内存占用、启动时间、运行效率等对比。核实功能一切正常后提交并推送到远端。」

## 0. 结论

- 生产发布链路已可完全切换 NativeAOT：`desktop\publish-aot.ps1` 逐项发布 Desktop / MockAgent / Spike，`dotnet publish -p:PublishAot=true` 全链路 **0 error、0 IL2026、0 IL3050、0 IL2xxx 警告**，未使用任何全局 `NoWarn` / `SuppressTrimAnalysisWarnings` / `UnconditionalSuppressMessage`。
- AOT 产物 `artifacts\win-x64-aot`：不含 mock 的 13 个文件合计 **59.96 MiB / 0 PDB**，主 exe 37.45 MiB；体积闸门按整个输出目录计，含 `Coax.MockAgent.exe` 为 64.99 MiB / 14 文件（上限 160 MiB）。
- IL 基线保留并可运行：根 `build.ps1` / `run.ps1` / `desktop\publish.ps1` 行为不变；新增 `-OutputDir` / `-SkipMockAgent` / `-SkipSpike` 均为向后兼容的可选参数。
- 四维对比（同机、同源码、Release、win-x64，`artifacts\bench\compare-il-aot-final3.md`）：包体 **-44.5%**（117.08 → 64.99 MiB）、启动中位数 **-74.6%**（1,467.6 → 372.9 ms）、WorkingSet 均值 **-11.7%**（391.30 → 345.49 MiB）、Spike r1 CPU 时间中位数 **-85.7%**（218.8 → 31.2 ms）。
- 功能核实：xUnit 384/384；`Coax.Spike` **注册的 32 个场景在 AOT 与 IL 上全部通过**（31 个零额度场景各 31/31，`recovery-real` 真实额度各 1/1；含 `all`/`basic`/`bridge`/`billing`、`r1`/`r2`/`r3`/`turn`、`recovery`/`pressure`、`vm`/`palette`/`ctx`/`termtitle`/`ih`、`ti`/`at` 与 12 个 `terminal-*`，新增 `culture` 含逐语言格式与时区解析）；GUI 取证三套各 **112 张 PNG**、`err.txt` 0 字节（AOT 控件形态 / AOT LEGACY 形态 / IL）；主题切换用**真实鼠标点击**走通并在 `agents.json` 落盘 `uiTheme`；拖放专项：AOT 窗口已注册 OLE drop target（`RegisterDragDrop` → `DRAGDROP_E_ALREADYREGISTERED`），真实 `DragEventArgs` 投递后路径以引号形式粘贴进 PTY 并在终端可见，控件与 LEGACY 两种形态都跑通（见 §7.4–§7.5）。

## 1. 变更清单

| 文件 | 变更 |
|---|---|
| `desktop\Directory.Build.props` | 新增 `Condition="'$(PublishAot)' == 'true'"` 的 AOT 属性组（RID、TrimMode、SelfContained、源生成 JSON 开关、分析器、StripSymbols）。IL 链路不读取。 |
| `desktop\publish-aot.ps1` | 新增。Desktop / MockAgent / Spike 三目标 AOT 发布，PDB 清理、体积闸门、形态标记 `aot`。 |
| `desktop\build-aot.ps1` | 新增。未变判断、占用处理、发布、可选单测，退出码 0/1/2/3 与 `build.ps1` 对齐。 |
| `desktop\run-aot.ps1` | 新增。默认消费 `artifacts\win-x64-aot`，形态/陈旧自动重发，mock 默认，`-Shot` 取证。 |
| `desktop\publish.ps1` | 新增 `-OutputDir`（旁路产物不写形态标记）、`-SkipMockAgent`、`-SkipSpike`；默认额外产出 `artifacts\<rid>-spike` 与包内 MockAgent（目录形态合并，只补缺失文件）。 |
| `desktop\bench\compare-il-aot.ps1` | 四维对比脚本；Spike 查找回退到 `<发布目录>-spike`。 |
| `desktop\Coax.Desktop\Services\DesktopJsonContext.cs` | 新增。`LayoutState` / `TerminalRestoreState` / `Program.ForwardRequest` 的源生成上下文。 |
| `server\ChatACP.WorkerServer.Core\CoreJsonContext.cs` | 新增。Worker 记录 / 列表 / 会话 / duty 与完成通知的源生成上下文（camelCase）。 |
| `server\ChatACP.WorkerServer.Core\Text\JsonArrayAot.cs` | 新增。AOT 安全的 `JsonArray` 扩展 `AddNode` / `AddValue`（消除泛型 `Add<T>` 的 IL2026/IL3050）。 |
| 约 40 处调用点 | `JsonArray.Add(...)` → `AddNode` / `AddValue`；反射式 `JsonSerializer` → 源生成上下文。分布见 §4。 |
| `desktop\Coax.Desktop\Services\WorkspaceLauncher.cs` | `Assembly.GetEntryAssembly()?.Location` → `AppContext.BaseDirectory` + 入口程序集名（IL3000）。 |
| `desktop\Coax.Desktop\Views\MainWindow.TerminalMetricsProbe.cs` | 探针不再反射 `PerformClick`，改 `RaiseEvent(Button.ClickEvent)` + 手动执行 `Command`（IL2075）。 |
| `desktop\Coax.MockAgent\Program.cs` | `JsonArray` 集合初始化器改构造函数 / `AddNode`（IL2026/IL3050）。 |
| `desktop\Coax.Desktop\Views\MainWindow.axaml.cs` | 取证剧本新增 `51a-theme-switched` / `51b-theme-restored` 与 `51-theme.probe.txt`（主题切换冒烟，见 §7.3）。 |

### 1.1 复核轮补充的修复（第二轮）

| 文件 | 变更 | 原因 |
|---|---|---|
| `desktop\Coax.Acp\GrokTerminalBridge.cs` | 进程退出时**先**给注册表落终态、**再**放行 `wait_for_exit` | AOT 下 `wait_for_exit` 会在最后一批输出合批前返回，调用方紧接着读 `OutputTail` 会漏掉尾行（`AT-ACP-DRAIN` 稳定丢 18 行）。IL 的时序恰好掩盖了它。 |
| `desktop\Coax.Desktop\Services\AgentTerminals.cs` | `Flush` 改为落 UI 时才从 `Pending` 取文本（新增 `ApplyPending`） | 原实现先把文本移出 `Pending` 再投递，中途存在「已取走、未应用」的窗口，`FlushPending` 看不到这批文本。 |
| `desktop\Coax.Desktop\ViewModels\MainWindowViewModel.cs` | 补 `OnThemeMenuOpenChanged` → 通知 `AnyOverlayOpen` | 漏通知导致浮层宿主 `IsHitTestVisible=false`：主题菜单**可见但整层不可点**（IL/AOT 同样，与迁移无关的既有缺陷，本轮修复）。 |
| `desktop\Directory.Build.props` / `desktop\publish-aot.ps1` | 移除 `InvariantGlobalization` / `InvariantTimezone` | 实测把本地时区固定成 UTC（UTC+8 机器上界面时刻差 8 小时）、`CurrentCulture` 退化成不变文化（日期/排序/百分比格式变化）；改为系统文化只多 0.23 MiB（37.89 → 38.12 MiB）。 |
| `desktop\publish-aot.ps1` | Spike 产物目录补 `Coax.Desktop.exe` 与 `conpty\` | 清理重建后 `tc` / `tcp` 在 AOT 产物目录里找不到桌面宿主与随包 ConPTY，会回退 kernel32 / 直接失败。 |
| `desktop\publish-aot.ps1` | AOT 的隐式包锁文件改写到 `artifacts\aot-lock\`（`-p:NuGetLockFilePath`） | AOT restore 会把 ILCompiler / ILLink 写进 `packages.lock.json`，之后 IL 的 `--locked-mode` restore 报 NU1004；两者分开写互不影响，IL 锁文件保持干净。 |
| `desktop\Coax.Spike\CultureScenario.cs`（新） | 新增 `culture` 场景：用 Win32 `GetUserDefaultLocaleName` 与注册表 `TimeZoneKeyName` / `ActiveTimeBias` 作判据核对本机默认值，再加逐语言矩阵（`en-US`/`zh-CN`/`ja-JP`/`de-DE`/`fr-FR`，期望值写死）与 Windows/IANA 时区解析 | 复核要求逐语言验证文化行为；仅看截图无法判断时区与格式，现算又与运行期同源，故用写死期望值证明 ICU 数据在产物内。 |
| `desktop\Coax.Spike\Program.cs` / `AgentTerminalScenario.cs` | 注册 `culture` 场景；`at` 的两组真 ConPTY 断言在控件形态下显式跳过并说明覆盖位置 | 控件路径的输出泵由面板 Attach 启动，控制台 Spike 无面板；桌面端 `tcp` 场景用真实面板覆盖同一条链路。 |
| `desktop\Coax.Desktop\Views\TerminalPanel.axaml.cs` | 控件形态补拖放处理：`DragOver` 给 `Copy`、`Drop` 把文件路径按含空格加引号后 `SendPaste` | 终端控件本身不处理拖放（反射查 `Iciclecreek.Avalonia.Terminal.dll` 无 `DragDrop`/`DropEvent` 符号），P4 换控件后默认形态丢了旧面板的文件拖入能力（R2 行为）。 |
| `desktop\Coax.Desktop\ViewModels\TerminalViewModel.cs` | `SendPaste` 与 `SendRaw` 一致：`ControlInputRequested` 存在时走控件输入管线 | 原实现直写 `_host`，控件形态会绕开控件的输入态跟踪。 |
| `desktop\Coax.Desktop\Views\LegacyTerminalPanel.axaml.cs` | 抽出 `BindViewModel()`，挂载时补一次绑定；新增 `VmForProbe` 诊断入口 | 继承来的 `DataContext` 在挂载路径上未触发变化通知，`_vm` 停在 null：拖放、可见性启动、选区订阅全部静默失效（LEGACY 形态实测 `panelVmSame=false`）。 |
| `desktop\Coax.Desktop\Views\MainWindow.TerminalMetricsProbe.cs` / `MainWindow.axaml.cs` | 取证剧本新增 `13e-terminal-drop`：用真实文件项构造 `DataTransfer`，向主终端面板投递 `DragDrop.DropEvent`，断言引号路径进入 PTY 并在终端可见；同时记录同 VM 直接粘贴的对照组 | 复核点名 OLE 拖放未专项验证；事件、文件项与终端都是真实对象，只有「操作系统的鼠标拖拽」这一步不经过。 |
| `desktop\publish.ps1` | `-OutputDir` 先归一化成绝对路径 | 相对路径会按字符串长度截断算相对路径，把 `artifacts\win-x64-singlefile\mock` 错切进目标目录（实测生成 `lefile\mock\`）。 |

## 2. NativeAOT 配置

`desktop\Directory.Build.props` 的 AOT 属性组只在 `PublishAot=true` 时生效：

```xml
<PropertyGroup Condition="'$(PublishAot)' == 'true'">
  <RuntimeIdentifier Condition="'$(RuntimeIdentifier)' == ''">win-x64</RuntimeIdentifier>
  <SelfContained>true</SelfContained>
  <PublishTrimmed>true</PublishTrimmed>
  <TrimMode>full</TrimMode>
  <UseSystemResourceKeys>true</UseSystemResourceKeys>
  <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
  <EnableTrimAnalyzer>true</EnableTrimAnalyzer>
  <EnableAotAnalyzer>true</EnableAotAnalyzer>
  <StripSymbols>true</StripSymbols>
</PropertyGroup>
```

`desktop\publish-aot.ps1` 再显式传同一组参数（`PublishAot` / `PublishTrimmed` / `TrimMode=full` / `JsonSerializerIsReflectionEnabledByDefault=false` / 两个分析器 / `DebugType=none` / `StripSymbols` / `GenerateDocumentationFile=false`），保证直接调用脚本不依赖调用方命令行状态。

要点：

- **AOT 工具链固定 `RuntimeFrameworkVersion=10.0.16`**：`publish-aot.ps1` 的 Desktop / MockAgent / AcpHost / Spike 四处 `dotnet publish` 统一加 `-p:RuntimeFrameworkVersion=10.0.16`。SDK `10.0.300` 默认解析 `Microsoft.DotNet.ILCompiler 10.0.8`，命中 GHSA-p3jp-9v83-76w9（restore 报 `NU1903`），修复版本为 `10.0.14`；`10.0.16` 与 CI（`setup-dotnet 10.0.x`，当前 SDK 10.0.405）一致。实测旧 SDK 上固定后 `project.assets.json` 与 `artifacts\aot-lock\Coax.Desktop.lock.json` 均解析到 `10.0.16`，Desktop AOT 发布（`-SkipMockAgent -SkipSpike`）日志中 `warning` / `NU19` 行数为 0，产物 66.9 MiB。SDK 补丁升级后再抬这个值。

- **不启用 `PublishSingleFile`**：AOT 产物本身就是原生单 exe；再叠加单文件会在首次启动解压原生库，并和随包 `conpty\` 目录语义冲突。
- **PDB**：`StripSymbols=true` + 发布后删除残留 `*.pdb`。未开 `DebugType=none` 时探测目录曾达 283–291 MiB（`Coax.Desktop.pdb` 135 MB、`libSkiaSharp.pdb` 80 MB、`libHarfBuzzSharp.pdb` 20 MB）；收口后 64.99 MiB。
- **不启用 `InvariantGlobalization` / `InvariantTimezone`**：二者把 `CurrentCulture` 固定成不变文化、`TimeZoneInfo.Local` 固定成 UTC。本机（en-US / China Standard Time）实测：界面里 `ToLocalTime()` 的时刻比真实时间早 8 小时，`date "D"` 由 `Friday, November 27, 2026` 退化为 `Friday, 27 November 2026`，百分比由 `50%` 变成 `50 %`，`StringComparer.CurrentCulture` 的排序也换了（`_x | A | á | b | 张 | 王` → `A | _x | b | á | 张 | 王`）。打开系统文化只多 0.23 MiB（37.89 → 38.12 MiB），不值得换这些行为差异。判据与结果见 §7.4。
- **`BuiltInComInteropSupport=true` 保留**：AOT 发布与运行均正常；对运行中的 AOT 窗口做 `RegisterDragDrop` 探测返回 `DRAGDROP_E_ALREADYREGISTERED`（0x80040101），说明 Avalonia Win32 后端已成功注册 OLE drop target，COM 互操作在裁剪后的二进制里可用（见 §7.5）。若后续出现 `Marshal.GetObjectForIUnknown` 类异常，再改条件属性关闭。
- **`JsonSerializerIsReflectionEnabledByDefault=false`**：强制所有 STJ 调用走源生成上下文；反射式重载在 AOT 下会抛异常，这一开关把问题提前到编译期。

## 3. 依赖 AOT 支持判断与替换清单

### 3.1 直接 PackageReference

| 项目 | 包 | 版本 | AOT 判断 | 处置 |
|---|---|---|---|---|
| Coax.Desktop | `Avalonia` | 12.1.4 | 程序集带 `IsTrimmable` / `IsAotCompatible`；编译绑定默认开 | 保留 |
| Coax.Desktop | `Avalonia.Desktop` | 12.1.4 | 可用；元包会把 X11/FreeDesktop/Native 后端带进闭包，AOT 裁剪后未产生告警 | 保留 |
| Coax.Desktop | `Avalonia.Themes.Fluent` | 12.1.4 | 可用 | 保留 |
| Coax.Desktop | `Avalonia.Fonts.Inter` | 12.1.4 | 纯字体资源，无代码 | 保留 |
| Coax.Desktop | `CommunityToolkit.Mvvm` | 8.4.2 | 程序集自身带注解；仓库只用 `[ObservableProperty]` / `[RelayCommand]` 源生成，未用 `Ioc` / `Messenger` / `ObservableValidator` | 保留，0 告警 |
| Coax.Desktop | `Iciclecreek.Avalonia.Terminal` | 4.1.4 | 可用；内部 Porta.Pty（2.2.4）/ XTerm.NET（3.0.3）AOT 发布 0 告警 | 保留 |
| WorkerServer.Core | `System.IO.Hashing` | 8.0.0 | 纯托管 xxHash | 保留 |
| WorkerServer.Core | `ZstdSharp.Port` | 0.8.6 | 纯 C# 移植，无反射 | 保留 |
| WorkerServer.Tests | `Microsoft.NET.Test.Sdk` / `xunit` / `xunit.runner.visualstudio` | 17.11.1 / 2.9.2 / 2.8.2 | 测试工程不参与 AOT 发布 | 保留 |

### 3.2 传递依赖

| 包 | 版本 | 结论 |
|---|---|---|
| `SkiaSharp` | 3.119.4 | 渲染后端，AOT 实测可用；原生库随包 |
| `SkiaSharp.HarfBuzz` / `HarfBuzzSharp` | 3.119.4 / 8.3.1.5（锁文件 8.3.1.3 由传递解析） | 同上，0 告警 |
| `Porta.Pty` / `XTerm.NET` | 2.2.4 / 3.0.3 | 终端控件与 ConPTY 封装，0 告警 |
| `MicroCom.Runtime` / `Tmds.DBus.Protocol` / `Avalonia.X11` / `Avalonia.Native` | 传递 | 非 Windows 后端；AOT 裁剪后未进入告警面 |
| `Microsoft.Windows.Console.ConPTY` | 随包原生 DLL（`desktop\fetch-conpty.ps1`） | 非 NuGet 运行时依赖，目录形态随包复制 |

### 3.3 替换清单

**没有整包替换。** 不兼容点全部是"调用方式"而非"包能力"，处理为项目内自写：

| 原实现 | 替换 | 原因 |
|---|---|---|
| `JsonArray.Add(JsonNode?)` / `Add<T>(T)` 泛型调用 | `Text\JsonArrayAot.cs` 的 `AddNode` / `AddValue` 扩展 | 泛型 `Add<T>` 带 `RequiresUnreferencedCode` / `RequiresDynamicCode`，是 Desktop 311 条告警的主体 |
| `JsonSerializer.Serialize/Deserialize/SerializeToNode<T>` 反射重载 | `DesktopJsonContext` / `CoreJsonContext` 源生成上下文 | AOT 下反射式 STJ 运行期失败 |
| `Assembly.GetEntryAssembly()?.Location` | `AppContext.BaseDirectory` + 入口程序集名 | 单文件 / AOT 下 `Location` 不可用（IL3000） |
| 探针反射 `Button.PerformClick` | `RaiseEvent(Button.ClickEvent)` + `Command.Execute` | 反射调用私有方法（IL2075） |
| `new JsonArray { ... }` 集合初始化器 | `new JsonArray(...)` 构造函数 | 集合初始化器走 `Add<T>`，MockAgent 164 条告警的主体 |

字面行为保持不变：JSON 键名、缩进、`WhenWritingNull`、`PropertyNameCaseInsensitive` 都逐项对齐原有 `JsonSerializerOptions`。

## 4. AOT / trim 警告处理表

| 阶段 | 告警族 | 计数 | 根因 | 处理 |
|---|---|---:|---|---|
| Desktop 首轮 | IL2026 | 153 | 反射式 `JsonSerializer` 重载 + `JsonArray.Add<T>` | 源生成上下文 + `AddNode`/`AddValue` |
| Desktop 首轮 | IL3050 | 153 | 同上（`RequiresDynamicCode`） | 同上 |
| Desktop 首轮 | IL2075 | 4 | 探针反射私有方法 / 类型成员 | 改 `RaiseEvent` + `Command.Execute` |
| Desktop 首轮 | IL3000 | 1 | `Assembly.Location` | 改 `AppContext.BaseDirectory` |
| MockAgent 首轮 | IL2026 / IL3050 | 164 | `JsonArray.Add<JsonObject>` / `Add<string>` 集合初始化器 | 构造函数 + `AddNode` |
| 收口轮 | — | **0** | — | 无全局抑制 |

`JsonArrayAot.cs` 自身在第一轮收口后仍余 2 条 IL2026（`array.Add(JsonValue.Create(value))` 的重载推断落到泛型），改为 `array.Add((JsonNode?)JsonValue.Create(value))` 后归零。

复核命令：

```powershell
pwsh -File desktop\publish-aot.ps1 -NoClean 2>&1 | Tee-Object $env:TEMP\aot.log
Select-String $env:TEMP\aot.log -Pattern 'warning IL' | Measure-Object   # 0
Select-String $env:TEMP\aot.log -Pattern ': error ' | Measure-Object     # 0
```

## 5. 脚本用法

### 5.1 AOT（生产发布）

```powershell
pwsh -File desktop\build-aot.ps1                      # Release / win-x64 / artifacts\win-x64-aot
pwsh -File desktop\build-aot.ps1 -Configuration Debug
pwsh -File desktop\build-aot.ps1 -Runtime win-arm64
pwsh -File desktop\build-aot.ps1 -OutputDir D:\coax-aot
pwsh -File desktop\build-aot.ps1 -Force               # 忽略未变判断
pwsh -File desktop\build-aot.ps1 -Tests               # 发布后跑 server 单测
pwsh -File desktop\build-aot.ps1 -NoKill              # 产物被占用时退出码 3

pwsh -File desktop\run-aot.ps1                        # 默认 mock（零额度）
pwsh -File desktop\run-aot.ps1 -Live                  # 实发
pwsh -File desktop\run-aot.ps1 -Shot $env:TEMP\coax-aot-shot -ShotWait 5 -ShotExit -Quiet -Wait
```

- 产物：`artifacts\win-x64-aot\Coax.Desktop.exe`、`Coax.MockAgent.exe`、随包 `conpty\`；Spike 在 `artifacts\win-x64-aot-spike`（不进主包，避免计入包体）。
- 形态标记：`artifacts\.publish-form-win-x64-aot.txt` = `aot`；`run-aot.ps1` 据此判断是否重发。
- 退出码与 IL 脚本一致：`build-aot.ps1` 0/1/2/3；`publish-aot.ps1` 0/1/2；`run-aot.ps1` 0/1/2。
- 体积闸门：`-MaxSizeMB`，AOT 默认 160（IL 默认 200）。

### 5.2 IL（对比基线，保持原状）

```powershell
pwsh -File build.ps1                                  # 根构建（IL）
pwsh -File run.ps1                                    # 根启动（IL，默认 mock）
pwsh -File desktop\publish.ps1                        # 目录形态 IL
pwsh -File desktop\publish.ps1 -SingleFile            # 单文件 IL（对比用）
pwsh -File run.ps1 -Shot $env:TEMP\coax-il-shot -ShotWait 5 -ShotExit -Quiet -Wait
```

### 5.3 四维对比

```powershell
pwsh -File desktop\bench\compare-il-aot.ps1 `
  -IlDir artifacts\win-x64 -AotDir artifacts\win-x64-aot `
  -OutFile artifacts\bench\compare-il-aot-final3.json
```

默认参数：启动采样 5 次、内存稳定 10 s 后采样 5 次、效率场景 3 次。输出 JSON（含完整命令与原始样本）与同名 `.md`（汇总 + 明细）。脚本只读发布目录并启动其中 exe；缺 Spike 时直接失败，不产出替代数据。

## 6. IL vs AOT 对比数据

**环境**：Windows 10.0.19045 / 16 逻辑核 / .NET SDK 10.0.300 / Release / win-x64 / 同一份 `TestSpace`。
**命令**：见 §5.3；原始数据在 `artifacts\bench\compare-il-aot-final3.json` 与 `.md`。
**生成时间**：2026-11-27 23:13:18（+08:00）。

### 6.1 汇总

| 指标 | IL | AOT | 差值 |
|---|---:|---:|---:|
| 发布目录总大小 | 117.08 MiB（245 文件） | 64.99 MiB（14 文件） | **-44.5%** |
| 主 exe | 0.26 MiB | 37.45 MiB | +14304.4% |
| 单文件形态 exe | 110.4 MiB | 37.45 MiB | **-66.1%** |
| 启动中位数 | 1,467.6 ms | 372.9 ms | **-74.6%** |
| 启动最小值 | 1,369.2 ms | 360.6 ms | **-73.7%** |
| WorkingSet 均值 | 391.30 MiB | 345.49 MiB | **-11.7%** |
| WorkingSet 峰值 | 397.34 MiB | 348.33 MiB | -12.3% |
| Private 均值 | 363.07 MiB | 353.40 MiB | -2.7% |
| Paged 均值 | 363.07 MiB | 353.40 MiB | -2.7% |
| Spike r1 总耗时中位数 | 4,251.0 ms | 4,121.1 ms | -3.1% |
| Spike r1 CPU 时间中位数 | 218.8 ms | 31.2 ms | **-85.7%** |

口径说明：本节目录总计包含带 `--mock` 的随包 MockAgent（AOT 侧 14 文件），`publish-aot.ps1` 的体积闸门只看主包（59.96 MiB / 13 文件 / 0 PDB，即扣掉 5.03 MiB 的 `Coax.MockAgent.exe`）。单文件数据来源：`pwsh -File desktop\publish.ps1 -SingleFile -SkipMockAgent -OutputDir artifacts\win-x64-singlefile`，产出 1 个 110.4 MiB 的 `Coax.Desktop.exe`；AOT 主 exe 37.45 MiB 本身即原生单文件，比单文件 IL 小 66.1%。本轮在最终源码上重新发布后重测，绝对值较上一轮有 ±2–5% 漂移，方向与量级不变。

### 6.2 启动原始样本（ms）

| # | IL | AOT |
|---:|---:|---:|
| 1 | 1,467.6 | 408.5 |
| 2 | 1,398.2 | 373.3 |
| 3 | 1,480.5 | 364.3 |
| 4 | 1,474.3 | 360.6 |
| 5 | 1,369.2 | 372.9 |

### 6.3 内存原始样本（MiB，稳定运行 10 s 后每秒 1 次）

| # | IL WorkingSet | IL Private | AOT WorkingSet | AOT Private |
|---:|---:|---:|---:|---:|
| 1 | 389.14 | 359.80 | 346.59 | 354.52 |
| 2 | 397.34 | 368.03 | 347.42 | 355.41 |
| 3 | 393.66 | 366.18 | 348.33 | 356.23 |
| 4 | 387.94 | 360.45 | 342.55 | 350.42 |
| 5 | 388.41 | 360.88 | 342.57 | 350.42 |

### 6.4 效率原始样本（Coax.Spike r1，ms；默认 3 次）

| # | IL 总耗时 | IL CPU | AOT 总耗时 | AOT CPU |
|---:|---:|---:|---:|---:|
| 1 | 4,251.0 | 265.6 | 4,132.9 | 0.0 |
| 2 | 4,276.9 | 218.8 | 4,121.1 | 31.2 |
| 3 | 4,224.6 | 203.1 | 4,105.2 | 62.5 |

r1 是 28 项本地文件/配置断言，总耗时以磁盘 IO 与等待为主，因此总耗时差异小（中位数 -3.1%）；CPU 时间差异显著（-85.7%），体现 AOT 去掉了 JIT 与运行时代码生成。AOT 第 1 次 CPU 计到 0.0 ms 属采样粒度下限截断（进程 CPU 计数精度 15.6 ms 量级），中位数按 31.2 ms 计。

### 6.5 异常样本与口径

- IL 启动样本波动 1.37–1.48 s、AOT 0.36–0.41 s，均为 5 次有效样本；没有出现退到固定就绪探针的样本。
- 启动就绪用 `WaitForInputIdle`：进程句柄就绪可能早于首帧渲染，因此表里并列 `trace 首帧` 供核对；个别样本「就绪早于首帧」，中位数按全部样本计算，未剔除。
- 主 exe 变大是 AOT 的预期：运行时与托管代码编译进原生 exe，不再依赖同目录 200+ 个 dll；总包体因此显著变小。

## 7. 功能核实证据

### 7.1 xUnit（server\ChatACP.WorkerServer.Tests，IL/net9.0）

```powershell
dotnet test server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj -c Release
```

结果：**Passed 384 / Failed 0 / Skipped 0**（耗时约 4 s）。

已知 flaky：`AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 依赖外部写线程与 CAS 窗口的时序。在 HEAD 基线 worktree（未含本轮改动）连跑 5 次：2 次通过、3 次失败；本轮工作树表现相同（首轮失败、全量重跑通过）。该用例与 AOT 无关，基线同样不稳定；未在本轮修改测试。

### 7.2 Coax.Spike 全部现有场景（AOT 与 IL 各 32/32）

`desktop\Coax.Spike\Program.cs` 注册的场景全部执行：31 个零额度场景顺序批跑，`recovery-real`（真实额度）单独跑；AOT 产物与 IL 产物各一遍。`basic`/`bridge`/`billing` 由 `all` 聚合覆盖，不单独计数。

```powershell
# 零额度批跑清单（与 Program.cs 一致，含 all 聚合场景）
t1 t2 t1t2 t2t1 r1 r2 r3 r1r2 r1r2r3 turn vm palette ctx termtitle ih all culture
recovery pressure ti at tp trz tc te tvt tdec tsz tpl tcp ttui

# 真实额度场景（单独执行，最小参数）
$env:COAX_REAL_TURNS='1'; $env:COAX_REAL_ATTEMPTS='1'
Coax.Spike.exe recovery-real <cwd>
```

| 形态 | 零额度场景 | PASS | FAIL | 日志目录 |
|---|---:|---:|---:|---|
| AOT（`artifacts\win-x64-aot-spike\Coax.Spike.exe`） | 31 | **31** | 0 | `%TEMP%\coax-spike-aotfinal6-103d31a7`（`summary.json`） |
| IL（`artifacts\win-x64-spike\Coax.Spike.exe`） | 31 | **31** | 0 | `%TEMP%\coax-spike-ilfinal6-60a0d04d`（`summary.json`） |
| AOT `recovery-real` | 1 | **1** | 0 | `%TEMP%\coax-spike-aotreal7-69ec752f`（`summary.json`） |
| IL `recovery-real` | 1 | **1** | 0 | `%TEMP%\coax-spike-ilreal7-cfd4b3bb`（`summary.json`） |

`recovery-real` 用固定模型 `myflickerbridge-claude-myflicker-deepseek-v4-1-flash`，每形态 1 轮 × 1 次尝试，两种产物都通过：

```text
AOT: [R5-REAL-RECOVERY] attempt=1 turns=1 ok=True reported='myflickerbridge-...-flash' tokens=26668
     fallback=False error='' sameId=True updates=4 turnUpdates=[4] elapsedMs=6113
     [R5-REAL-RECOVERY-RATE] 1/1 = 100%    [R5-REAL-MODEL-PINNED] PASS
IL : [R5-REAL-RECOVERY] attempt=1 turns=1 ok=True reported='myflickerbridge-...-flash' tokens=26665
     fallback=False error='' sameId=True updates=4 turnUpdates=[4] elapsedMs=5981
     [R5-REAL-RECOVERY-RATE] 1/1 = 100%    [R5-REAL-MODEL-PINNED] PASS
```

两次合计约 53k tokens。断言内容是真实模型会话的完整恢复链路：新建会话 → 一轮真实回复（`stop_reason=end_turn`）→ 停止进程 → 新进程按 session id 载入 → 未回退、id 一致、收到 4 条更新；模型钉住校验比对运行期回报的模型 id。

两套产物都用当前工作树的源码重新发布（`publish-aot.ps1` / `publish.ps1` 的 Spike 分支）后顺序批跑：一次只跑一套，避免两套同时拉 ConPTY 与桌面宿主造成争用。

覆盖范围：会话/桥接（`t1`/`t2`/`t1t2`/`t2t1`/`all`/`basic`/`bridge`/`billing`）、路由与结算（`r1`/`r2`/`r3`/`r1r2`/`r1r2r3`/`turn`）、恢复与压力（`recovery`/`pressure`）、视图模型与调色板（`vm`/`palette`/`ctx`/`termtitle`/`ih`）、实例与真实 ConPTY（`ti`/`at`/`tp`/`trz`/`tc`/`te`/`tvt`/`tdec`/`tsz`/`tpl`/`tcp`/`ttui`）、文化与本地时区（`culture`：本机默认值 + `en-US`/`zh-CN`/`ja-JP`/`de-DE`/`fr-FR` 逐语言格式 + Windows/IANA 时区解析）。

- `recovery-real` 走真实 grok 额度，单独执行（上表后两行），与 `recovery`（`Coax.MockAgent.exe` 零额度覆盖同一条恢复链路）互为补充：前者验证真实模型会话的落盘与重载，后者验证恢复逻辑在故障注入下的行为。
- `at` 的两组真 ConPTY 断言在控件形态下显式跳过：控件路径的输出泵由面板 `Attach` 启动，控制台 Spike 没有面板；同一条链路由桌面端 `tcp` 场景（真实面板 + 真实 ConPTY）覆盖。
- 首次把两套批跑并行时 `ti`（AOT）与 `tcp`（IL）各失败过一次；单独重跑与顺序重跑都是 PASS，判定为并发争用（两套批跑同时拉 ConPTY / 桌面宿主），与产物形态无关。上表是顺序执行的结果。

### 7.3 GUI 冒烟（AOT 与 IL 各 112 张 PNG）

```powershell
pwsh -File desktop\run-aot.ps1 -Shot $env:TEMP\coax-aot-shot-final3 -ShotWait 3 -ShotExit -Quiet -Wait   # AOT（控件形态）
pwsh -File run.ps1             -Shot $env:TEMP\coax-il-shot-final2  -ShotWait 3 -ShotExit -Quiet -Wait   # IL
$env:COAX_TERMINAL_LEGACY='1'
pwsh -File desktop\run-aot.ps1 -Shot $env:TEMP\coax-aot-shot-legacy6 -ShotWait 3 -ShotExit -Quiet -Wait  # AOT（LEGACY 形态）
# AOT：png=112；err-bytes=0；PNG_EMPTY=0
# IL ：png=112；err-bytes=0
# AOT-LEGACY：png=112；err-bytes=0
```

| 冒烟项 | 证据 |
|---|---|
| 启动 / 首帧 | `00-main.png`（1440×900，`rendered_ok`）；`99-perf.probe.txt` 记录峰值内存与帧间隔 |
| 加载会话 | `20-markdown.png`、`43-multisession.png`（多会话页签） |
| 发送消息 | `45-turn-transcript.png`（mock 一轮对话落盘）、`45b/45c` 跳转底 |
| 工具行渲染 | `00h2-tool-detail.png`、`31-chat-actions.png`、`04-轨迹.png` |
| 终端抽屉 | `13-terminal.png`、`13c-terminal-live.png`、`13d-gbk.png`（ConPTY + 编码） |
| 拖放 | `13e-terminal-drop.png` + `13e-terminal-drop.probe.txt`（见 §7.5） |
| 主题切换 | `51a-theme-switched.png` / `51b-theme-restored.png` + `51-theme.probe.txt`：`packs=Smoke AOT title='Smoke AOT' subtitle='AOT SMOKE'`；同点像素 `#21252B → #141B23 → #21252B` |
| 布局恢复 | `41-layout-workbench.png`、`50-rail-collapsed.png`、`50-rail-narrow-expanded.png`、`50c-details-maximized.png`、`50-layout-interactions.probe.txt`（L8b 切工作区后列宽/页签保持） |

主题切换的鼠标端到端（`%TEMP%\coax-theme-final6`，用最终代码树发布的 AOT 二进制重跑）：在隐藏桌面上用真实鼠标事件点主题按钮 `(123,83)` 打开弹层（`menu.png`），再点第一项 `(50,20)` 应用主题（`applied.png`）；同点像素 `#21252B → #141B23`（base→applied），`CHATACP_HOME\agents.json` 落盘 `{"theme":{"uiTheme":"smoke-aot"}}`，弹层关闭。IL 侧同路径结果一致：`il-menu.png` 与本次 `menu.png`、`il-applied.png` 与本次 `applied.png` 的 SHA256 完全相同（`923B221B…BA1EEA` / `F6685D12…306283`），AOT 与 IL 的这两帧逐字节一致。修好后不再需要「应用内直接调用 `ApplyThemeByName`」的旧取证路径。

### 7.4 文化与本地时区（`culture` 场景，AOT 实跑）

```
os locale   : en-US
culture     : 'en-US' / ui 'en-US'
os zone     : China Standard Time (bias=-480 min)
local zone  : 'China Standard Time' offset=08:00:00
date 'd'    : 11/27/2026
date 'D'    : Friday, November 27, 2026
number N2   : 1,234,567.89
percent     : 50%
upper 'i'   : 'I'
collate     : _x | A | á | b | 张 | 王
clock       : local=23:23:14 utc=15:23:14

--- 逐语言（写死期望值，核对 ICU 区域数据）---
en-US | D='Friday, November 27, 2026' | N2='1,234,567.89' | P0='50%'
zh-CN | D='2026年11月27日星期五' | N2='1,234,567.89' | P0='50%'
ja-JP | D='2026年11月27日金曜日' | N2='1,234,567.89' | P0='50%'
de-DE | D='Freitag, 27. November 2026' | N2='1.234.567,89' | P0='50 %'
fr-FR | D='vendredi 27 novembre 2026' | N2='1 234 567,89' | P0='50 %'
--- 时区数据库（12:00Z 换算到各时区）---
China Standard Time | base=08:00:00 | 12:00Z -> 20:00:00
Eastern Standard Time | base=-05:00:00 | 12:00Z -> 07:00:00
Tokyo Standard Time | base=09:00:00 | 12:00Z -> 21:00:00
Europe/Berlin | base=01:00:00 | 12:00Z -> 13:00:00
```

判据分三层：

- **本机默认值**：Win32 `GetUserDefaultLocaleName` 与注册表 `TimeZoneKeyName` / `ActiveTimeBias`，不一致即 FAIL。
- **逐语言**：`en-US`/`zh-CN`/`ja-JP`/`de-DE`/`fr-FR` 的长日期、`N2` 数字、`P0` 百分比都写死期望值（`fr-FR` 的分组符是 `U+00A0` 不换行空格），一致才算 PASS。写死而不是拿同一个 `CultureInfo` 现算，才能证明产物内确实带了 ICU 区域数据；`InvariantGlobalization` 下这些文化会退回不变格式，每一条都会 FAIL。
- **时区数据库**：Windows id 与 IANA id（`Europe/Berlin`）都要能解析，且 `12:00Z` 换算结果与本机时区库一致；`InvariantTimezone` 下两者一起失效。

移除 `InvariantGlobalization` / `InvariantTimezone` 前，同一场景 4 条 FAIL：`culture=''`、`local zone 'UTC' offset=00:00:00`、`date 'D' = Friday, 27 November 2026`、`percent '50 %'`。

### 7.5 拖放（OLE → Avalonia Drop → 引号路径粘贴）

两步验证，均在 AOT 产物上执行：

1. **OLE drop target 已注册**：探针进程在隐藏桌面上枚举 `Coax.Desktop` 进程的顶层窗口，`OleInitialize` 返回 S_OK，构造 `IDropTarget` 的 CCW 后调用 `RegisterDragDrop`。结果落盘在 `%TEMP%\coax-ole-final6\ole-target.txt`（最终 AOT 二进制）：

```text
oleInitialize=0x00000000
target hwnd=0xBB191C pid=39396 class='UAC_InputIndicatorOverlayWnd' title='' ccw=True register=0x00000000
target hwnd=0x1D9164C pid=39396 class='UAC Input Indicator' title='' ccw=True register=0x00000000
target hwnd=0x1DD172E pid=39396 class='Avalonia-72d91575-c8c5-4aee-bd46-c18377cba607' title='COAX' ccw=True register=0x80040101
matchedWindows=3
```

`0x80040101` = `DRAGDROP_E_ALREADYREGISTERED`：`COAX` 主窗口已经由 Avalonia Win32 后端注册过 drop target，探针本次注册被拒。另两个窗口是同一进程里的系统浮层，首次注册返回 `0x0`，探针随即撤销、没有改变被测状态。探针自检（`%TEMP%\coax-ole-final6\ole-selftest.txt`）证明这个判定有区分力：新建窗口首次注册 `0x0`、二次注册 `0x80040101`、撤销后再次注册 `0x0`。

2. **Drop 事件到终端的落点**：取证剧本 `13e-terminal-drop` 用 `StorageProvider.TryGetFileFromPathAsync` 拿到真实 `IStorageFile`，组装 `DataTransfer` 后向绑定主终端、可见的 `TerminalPanel` 抛真实 `DragDrop.DropEvent`。AOT 与 IL 的结果一致：

```text
mode=control panel=True candidates=1 visible=True running=True allowDrop=True storageFile=True
panelVmSame=True panelVmRunning=True panelDataContextSame=True
itemPath='...\coax-aot-shot-final3\drop probe.txt'
beforeLen=196
dropHandled=True dropEffects=None
afterDropLen=276 afterDropEcho=True
afterLen=301 echoedQuoted=True echoedAny=True directPaste=True
dropRow='hot-final3\drop probe.txt"probe-direct-paste-marker'
```

`afterDropLen` 比 `beforeLen` 多 80 字符，正是 `"…\drop probe.txt"` 的长度；`13e-terminal-drop.png` 上可见 `PS D:\SDK\COAX>"C:\Users\...\drop probe.txt"`。同 VM 直接 `SendPaste` 的对照组（`probe-direct-paste-marker`）也回显，用来排除「粘贴通道本身失效」。

LEGACY 形态（`COAX_TERMINAL_LEGACY=1`，`%TEMP%\coax-aot-shot-legacy6`）同样跑通，并验证了本轮修的 `_vm` 绑定缺陷：

```text
mode=legacy panel=True candidates=1 visible=True running=True allowDrop=True storageFile=True
panelVmSame=True panelVmRunning=True panelDataContextSame=True
dropHandled=True dropEffects=None
afterDropLen=3150 afterDropEcho=True
echoedQuoted=True echoedAny=True directPaste=True
```

`panelVmSame=True` 是关键：修复前继承来的 `DataContext` 在挂载路径上不发变化通知，`_vm` 停在 null，拖放处理器拿到空 VM 直接静默丢弃。LEGACY 的 `beforeLen`/`afterLen` 相等是因为自绘 `VtScreen` 的纯文本受回滚缓冲上限截断，长度停在上限；落点证据看 `dropRow` 与 `echoedQuoted`。

范围说明：这一步覆盖的是「OLE 目标注册 → Avalonia `DragEventArgs` → 面板处理器 → 引号路径 → PTY → 可见回显」全链路，只有「用鼠标把文件从资源管理器拖出来」这一段动作没有经过真实输入设备（隐藏桌面没有交互式鼠标输入队列）。

## 8. 回滚方式

1. **发布层**：生产退回 IL 只需继续使用 `pwsh -File desktop\publish.ps1` 或根 `build.ps1` / `run.ps1`；AOT 脚本与产物不参与 IL 链路。
2. **配置层**：AOT 属性组带 `Condition="'$(PublishAot)' == 'true'"`，不传 `-p:PublishAot=true` 时完全不生效；删除该 `PropertyGroup` 即回到迁移前。
3. **代码层**：`git revert <commit>`。依赖版本与 `packages.lock.json` 未因 AOT 变更：AOT 的隐式包（ILCompiler / ILLink）经 `-p:NuGetLockFilePath` 写进 `artifacts\aot-lock\*.lock.json`，IL 锁文件保持只含 IL 依赖（`dotnet restore -r win-x64 --locked-mode` 通过；若让 AOT 直接写回 `packages.lock.json`，IL 侧会报 NU1004）。
4. **产物层**：`artifacts\win-x64-aot` 与 `.publish-form-win-x64-aot.txt` 可整体删除；IL 的 `artifacts\win-x64` 与形态标记不受影响。

## 9. 限制与未验证项

- AOT 仅在本机 **win-x64** 实测；`-Runtime win-arm64` 路径已透传，未在 ARM 设备运行验证。
- 拖放只验证到「OLE 目标已注册 → Avalonia Drop → 引号路径 → PTY 可见」；「资源管理器里按住鼠标把文件拖到窗口」这一段依赖交互式桌面，未在隐藏桌面上用真实输入设备复现（见 §7.5）。
- `culture` 覆盖本机默认文化（en-US / China Standard Time）、`en-US`/`zh-CN`/`ja-JP`/`de-DE`/`fr-FR` 的逐语言日期/数字/百分比格式（写死期望值）与 Windows/IANA 时区解析；界面自有文案的多语言翻译不在本轮范围。
- `recovery-real` 用最小参数（1 轮 × 1 次尝试）跑通 AOT 与 IL，覆盖真实会话的落盘与重载；默认的 6 轮 × 2 次配置下没有做重试率与长会话统计。
- `AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 为既有 flaky（基线 3/5 失败），未修复。
- 四个非 Windows Avalonia 后端仍随 `Avalonia.Desktop` 进入闭包；未做 `Avalonia.Win32` 替换（本轮 0 告警，替换收益仅为体积）。
