# NativeAOT 全量迁移与 IL/AOT 对比

> 日期：2026-11-27（任务单日期 2026-11-24）
> 范围：`D:\SDK\COAX`（`desktop\Coax.Desktop`、`Coax.Acp`、`Coax.MockAgent`、`Coax.Spike`；`server\ChatACP.WorkerServer.Core`、`ChatACP.WorkerServer.Tests`）
> 验收基准：用户原话「准备切换到完全使用 NativeAOT，必须修复所有 NativeAOT 兼容性问题，不兼容的依赖替换为兼容或自写，并另外添加 NativeAOT 单独的 Build 和 Run 脚本，与现有的 IL 的 Build 和 Run 进行包体大小、运行内存占用、启动时间、运行效率等对比。核实功能一切正常后提交并推送到远端。」

## 0. 结论

- 生产发布链路已可完全切换 NativeAOT：`desktop\publish-aot.ps1` 逐项发布 Desktop / MockAgent / Spike，`dotnet publish -p:PublishAot=true` 全链路 **0 error、0 IL2026、0 IL3050、0 IL2xxx 警告**，未使用任何全局 `NoWarn` / `SuppressTrimAnalysisWarnings` / `UnconditionalSuppressMessage`。
- AOT 产物 `artifacts\win-x64-aot`：**64.5 MiB / 14 文件 / 0 PDB**，主 exe 37.17 MiB（原生单文件），MockAgent 4.8 MiB。
- IL 基线保留并可运行：根 `build.ps1` / `run.ps1` / `desktop\publish.ps1` 行为不变；新增 `-OutputDir` / `-SkipMockAgent` / `-SkipSpike` 均为向后兼容的可选参数。
- 四维对比（同机、同源码、Release、win-x64）：包体 **-44.9%**（117.07 → 64.47 MiB）、启动中位数 **-74.3%**（1,337.7 → 344.4 ms）、WorkingSet 均值 **-14.5%**（379.74 → 324.68 MiB）、Spike r1 CPU 时间中位数 **-81.3%**（250.0 → 46.9 ms）。
- 功能核实：xUnit 384/384 通过（一次全量）；AOT Spike `r1` 28/28、`r3` 全 PASS、`turn` 全 PASS；AOT 与 IL 两套 GUI 取证各 111 张 PNG、`err.txt` 0 字节。

## 1. 变更清单

| 文件 | 变更 |
|---|---|
| `desktop\Directory.Build.props` | 新增 `Condition="'$(PublishAot)' == 'true'"` 的 AOT 属性组（RID、TrimMode、SelfContained、InvariantGlobalization、源生成 JSON 开关、分析器、StripSymbols）。IL 链路不读取。 |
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

## 2. NativeAOT 配置

`desktop\Directory.Build.props` 的 AOT 属性组只在 `PublishAot=true` 时生效：

```xml
<PropertyGroup Condition="'$(PublishAot)' == 'true'">
  <RuntimeIdentifier Condition="'$(RuntimeIdentifier)' == ''">win-x64</RuntimeIdentifier>
  <SelfContained>true</SelfContained>
  <PublishTrimmed>true</PublishTrimmed>
  <TrimMode>full</TrimMode>
  <InvariantGlobalization>true</InvariantGlobalization>
  <InvariantTimezone>true</InvariantTimezone>
  <UseSystemResourceKeys>true</UseSystemResourceKeys>
  <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
  <EnableTrimAnalyzer>true</EnableTrimAnalyzer>
  <EnableAotAnalyzer>true</EnableAotAnalyzer>
  <StripSymbols>true</StripSymbols>
</PropertyGroup>
```

`desktop\publish-aot.ps1` 再显式传同一组参数（`PublishAot` / `PublishTrimmed` / `TrimMode=full` / `InvariantGlobalization` / `JsonSerializerIsReflectionEnabledByDefault=false` / 两个分析器 / `DebugType=none` / `StripSymbols` / `GenerateDocumentationFile=false`），保证直接调用脚本不依赖调用方命令行状态。

要点：

- **不启用 `PublishSingleFile`**：AOT 产物本身就是原生单 exe；再叠加单文件会在首次启动解压原生库，并和随包 `conpty\` 目录语义冲突。
- **PDB**：`StripSymbols=true` + 发布后删除残留 `*.pdb`。未开 `DebugType=none` 时探测目录曾达 283–291 MiB（`Coax.Desktop.pdb` 135 MB、`libSkiaSharp.pdb` 80 MB、`libHarfBuzzSharp.pdb` 20 MB）；收口后 64.5 MiB。
- **`InvariantGlobalization=true` / `InvariantTimezone=true`**：不依赖系统 ICU；界面文本、日期与排序按不变文化。GUI 冒烟未发现可读性回归（§7.3）。若产品后续要求本地化格式，改回 `false`，代价是目标机需有系统 ICU。
- **`BuiltInComInteropSupport=true` 保留**：AOT 发布与运行均正常（拖放、剪贴板路径在取证截图中可用）；未观测到 `.NET` 内置 COM 互操作错误。若后续出现 `Marshal.GetObjectForIUnknown` 类异常，再改条件属性关闭。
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
  -Runs 5 -EfficiencyRuns 5 -MemorySamples 5 `
  -OutFile artifacts\bench\compare-il-aot-final.json
```

输出 JSON（含完整命令与原始样本）与同名 `.md`（汇总 + 明细）。脚本只读发布目录并启动其中 exe；缺 Spike 时直接失败，不产出替代数据。

## 6. IL vs AOT 对比数据

**环境**：Windows 10.0.19045 / 16 逻辑核 / .NET SDK 10.0.300 / Release / win-x64 / 同一份 `TestSpace`。
**命令**：见 §5.3；原始数据在 `artifacts\bench\compare-il-aot-final.json` 与 `.md`。
**生成时间**：2026-11-27 21:06:47（+08:00）。

### 6.1 汇总

| 指标 | IL | AOT | 差值 |
|---|---:|---:|---:|
| 发布目录总大小 | 117.07 MiB（245 文件） | 64.47 MiB（14 文件） | **-44.9%** |
| 主 exe | 0.26 MiB | 37.17 MiB | +14022.4% |
| 单文件形态 exe | 110.4 MiB | 37.17 MiB | **-66.3%** |
| 启动中位数 | 1,337.7 ms | 344.4 ms | **-74.3%** |
| 启动最小值 | 1,317.8 ms | 35.8 ms | -97.3%（异常样本，见 §6.5） |
| WorkingSet 均值 | 379.74 MiB | 324.68 MiB | **-14.5%** |
| WorkingSet 峰值 | 384.95 MiB | 329.11 MiB | -14.5% |
| Private 均值 | 355.64 MiB | 337.42 MiB | -5.1% |
| Paged 均值 | 355.64 MiB | 337.42 MiB | -5.1% |
| Spike r1 总耗时中位数 | 4,243.5 ms | 4,144.9 ms | -2.3% |
| Spike r1 CPU 时间中位数 | 250.0 ms | 46.9 ms | **-81.3%** |

单文件数据来源：`pwsh -File desktop\publish.ps1 -SingleFile -SkipMockAgent -SkipSpike -OutputDir artifacts\win-x64-singlefile`，产出 1 个 110.4 MiB 的 `Coax.Desktop.exe`；AOT 主 exe 37.17 MiB 本身即原生单文件。

### 6.2 启动原始样本（ms）

| # | IL | AOT |
|---:|---:|---:|
| 1 | 1,405.1 | 344.5 |
| 2 | 1,336.1 | 344.4 |
| 3 | 1,347.5 | 38.5（无首帧 trace） |
| 4 | 1,337.7 | 389.6 |
| 5 | 1,317.8 | 35.8（无首帧 trace） |

### 6.3 内存原始样本（MiB，稳定运行 10 s 后每秒 1 次）

| # | IL WorkingSet | IL Private | AOT WorkingSet | AOT Private |
|---:|---:|---:|---:|---:|
| 1 | 377.02 | 352.74 | 322.48 | 335.00 |
| 2 | 377.85 | 353.50 | 323.32 | 335.82 |
| 3 | 384.95 | 361.01 | 329.11 | 342.78 |
| 4 | 379.18 | 355.19 | 324.22 | 336.71 |
| 5 | 379.71 | 355.75 | 324.25 | 336.77 |

### 6.4 效率原始样本（Coax.Spike r1，ms）

| # | IL 总耗时 | IL CPU | AOT 总耗时 | AOT CPU |
|---:|---:|---:|---:|---:|
| 1 | 4,243.5 | 203.1 | 4,131.8 | 62.5 |
| 2 | 4,262.2 | 218.8 | 4,160.7 | 31.2 |
| 3 | 4,224.9 | 296.9 | 4,146.6 | 31.2 |
| 4 | 4,289.7 | 250.0 | 4,144.9 | 109.4 |
| 5 | 4,232.3 | 296.9 | 4,125.3 | 46.9 |

r1 是 28 项本地文件/配置断言，总耗时以磁盘 IO 与等待为主，因此总耗时差异小（-2.3%）；CPU 时间差异显著（-81.3%），体现 AOT 去掉了 JIT 与运行时代码生成。

### 6.5 异常样本与口径

- AOT 启动第 3、5 次为 38.5 / 35.8 ms，`trace 首帧` 为 `n/a`。这是 `WaitForInputIdle` 在渲染完成前提前返回的就绪误判（进程句柄已就绪），不代表真实启动耗时。AOT 的其余 3 次为 344–390 ms，中位数 344.4 ms 与之一致。
- IL 首轮探测曾出现 5,043 ms 冷启动样本（首次装载 Avalonia 与 BCL）。本表使用默认 5 次采样，未剔除任何样本；中位数反映稳定态。
- 主 exe 变大是 AOT 的预期：运行时与托管代码编译进原生 exe，不再依赖同目录 200+ 个 dll；总包体因此显著变小。

## 7. 功能核实证据

### 7.1 xUnit（server\ChatACP.WorkerServer.Tests，IL/net9.0）

```powershell
dotnet test server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj -c Release
```

结果：**Passed 384 / Failed 0 / Skipped 0**（耗时约 4 s）。

已知 flaky：`AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 依赖外部写线程与 CAS 窗口的时序。在 HEAD 基线 worktree（未含本轮改动）连跑 5 次：2 次通过、3 次失败；本轮工作树表现相同（首轮失败、全量重跑通过）。该用例与 AOT 无关，基线同样不稳定；未在本轮修改测试。

### 7.2 Coax.Spike（AOT 产物）

```powershell
artifacts\win-x64-aot-spike\Coax.Spike.exe r1   D:\SDK\COAX\TestSpace   # RESULT: PASS，28/28 checks
artifacts\win-x64-aot-spike\Coax.Spike.exe r3   D:\SDK\COAX\TestSpace   # RESULT: PASS
artifacts\win-x64-aot-spike\Coax.Spike.exe turn D:\SDK\COAX\TestSpace   # RESULT: PASS
```

`r3` 覆盖 leader 端点推导、归属仲裁、spawn/reconnect 与编排计划契约；`turn` 覆盖 primary/worker 的 stopReason 结算。IL Spike `r1` 同样 `RESULT: PASS`（28/28）。

### 7.3 GUI 冒烟（AOT，`run-aot.ps1 -Shot`）

```powershell
pwsh -File desktop\run-aot.ps1 -Shot $env:TEMP\coax-aot-shot3-2a3c751a -ShotWait 5 -ShotExit -Quiet -Wait
# EXIT 0；png=111；err-bytes=0；PNG_EMPTY=0
```

| 冒烟项 | 证据 |
|---|---|
| 启动 / 首帧 | `00-main.png`（1440×900，`rendered_ok`）；`99-perf.probe.txt` 记录峰值内存与帧间隔 |
| 加载会话 | `20-markdown.png`、`43-multisession.png`（多会话页签） |
| 发送消息 | `45-turn-transcript.png`（mock 一轮对话落盘）、`45b/45c` 跳转底 |
| 工具行渲染 | `00h2-tool-detail.png`、`31-chat-actions.png`、`04-轨迹.png` |
| 终端抽屉 | `13-terminal.png`、`13c-terminal-live.png`、`13d-gbk.png`（ConPTY + 编码） |
| 主题切换 | `51a-theme-switched.png` / `51b-theme-restored.png` + `51-theme.probe.txt`：`packs=Smoke AOT title='Smoke AOT' subtitle='AOT SMOKE'`；同点像素 `#21252A → #141B23 → #21252B` |
| 布局恢复 | `41-layout-workbench.png`、`50-rail-collapsed.png`、`50-rail-narrow-expanded.png`、`50c-details-maximized.png`、`50-layout-interactions.probe.txt`（L8b 切工作区后列宽/页签保持） |

主题切换阶段说明：应用的主题弹层渲染在自绘标题栏命中区，隐藏桌面的后台坐标点击无法命中（实测点击后菜单不关闭、命令不触发）。因此该阶段在取证剧本内直接调用 `Theme.ReloadPacks()` + `ApplyThemeByName()`，仍是真实 AOT 进程与真实窗口重绘；夹具主题包写入隔离 `CHATACP_HOME` 并在截图后删除。

IL 基线同样跑通：`pwsh -File run.ps1 -Shot ... -ShotExit -Quiet -Wait` → `EXIT 0、png=111、err-bytes=0`。

## 8. 回滚方式

1. **发布层**：生产退回 IL 只需继续使用 `pwsh -File desktop\publish.ps1` 或根 `build.ps1` / `run.ps1`；AOT 脚本与产物不参与 IL 链路。
2. **配置层**：AOT 属性组带 `Condition="'$(PublishAot)' == 'true'"`，不传 `-p:PublishAot=true` 时完全不生效；删除该 `PropertyGroup` 即回到迁移前。
3. **代码层**：`git revert <commit>`。依赖版本未升级（`packages.lock.json` 未因 AOT 变更），无锁文件冲突。
4. **产物层**：`artifacts\win-x64-aot` 与 `.publish-form-win-x64-aot.txt` 可整体删除；IL 的 `artifacts\win-x64` 与形态标记不受影响。

## 9. 限制与未验证项

- AOT 仅在本机 **win-x64** 实测；`-Runtime win-arm64` 路径已透传，未在 ARM 设备运行验证。
- 主题切换通过应用内取证阶段完成（原因见 §7.3），未做"鼠标点弹层"的端到端点击验证。
- `InvariantGlobalization=true` / `InvariantTimezone=true` 改变了文化行为（不依赖 ICU）；本轮 GUI 取证未发现文本/布局异常，但未逐语言核对日期与排序。
- `BuiltInComInteropSupport=true` 未移除；AOT 下未观测到异常，但拖放/`IDataObject` 只做了取证截图覆盖，未做专项 OLE 交互测试。
- `AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 为既有 flaky（基线 3/5 失败），未修复。
- 四个非 Windows Avalonia 后端仍随 `Avalonia.Desktop` 进入闭包；未做 `Avalonia.Win32` 替换（本轮 0 告警，替换收益仅为体积）。
