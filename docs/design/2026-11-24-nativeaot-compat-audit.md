# NativeAOT 兼容性静态审计（Coax 全解决方案）

> 审计对象：`D:\SDK\COAX`（`desktop\Coax.slnx` + `server\ChatACP.WorkerServer.slnx`）
> 审计性质：**只读静态审计**。本文件是本次唯一新增文件，未修改任何产品源码、`csproj`、脚本。
> 证据口径：本会话的文件读取、`grep` 命中、NuGet 包程序集字节扫描、本机 .NET SDK targets 核对。
> 标注「未验证」的条目表示需要 AOT 产物实测才能定论，本文不做推测性断言。
> 落地验收基准以用户原话为准：AOT 发布 0 error / 0 trim 警告、不兼容依赖替换、AOT 专用 Build/Run 脚本、四维对比、测试与 GUI 冒烟无回归、提交推送。

## 审计基线与并行改动

- **审计基线**：`main` @ `c51c3a7ce34e73d9c6041b546b1a4bb8f7c55cd2`。文中除特别注明外，`文件:行` 与「0 命中」类结论都指这个基线。
- **工作区并行改动**：审计进行期间，主会话在同一工作区边审边改，已落盘 `desktop\Coax.Desktop\Services\DesktopJsonContext.cs`、`server\ChatACP.WorkerServer.Core\CoreJsonContext.cs`、`server\ChatACP.WorkerServer.Core\Text\JsonArrayAot.cs`，并把 `Program.cs`、`LayoutStore.cs`、`TerminalRestoreStore.cs`、`TranscriptRecorder.cs`、`GrokSessionDisk.cs`、`NotifyInbox.cs`、`WorkerService.*.cs` 等调用点切到源生成上下文。因此 **P0-2 在基线上成立、在工作区已部分落地**；P0-1 经本会话复核在工作区仍为 0 命中。
- 本文件不做"已完成/已修复"的结论，只给基线与可复核的验证命令；工作区改动的最终判定以 AOT 发布日志为准。

---

## 0. 结论

1. **依赖层没有"必须删除"的包**。6 个直接包全部可以在 NativeAOT 下编译；风险集中在传递依赖（`SkiaSharp`、`HarfBuzzSharp`、`MicroCom.Runtime`、`Tmds.DBus.Protocol`）没有声明 `IsAotCompatible`，以及 `Avalonia.Desktop` 元包把三个非 Windows 后端一起拉进了 `win-x64` 闭包。
2. **唯一必然阻断项是 `System.Text.Json` 的反射式序列化**：审计基线上全仓 **0 个** `JsonSerializerContext` / `[JsonSerializable]`，而 **19 处** `Serialize<T>` / `Deserialize<T>` / `SerializeToNode<T>` 调用点全部落在带 `[RequiresUnreferencedCode]` + `[RequiresDynamicCode]` 的重载上（本会话用反射读运行时 `System.Text.Json` 程序集确认过注解）。工作区已开始补源生成上下文，见开头「审计基线与并行改动」。
3. **反射面很小**：真正需要 `GetMethod` / `GetField` / `GetConstructor` 的只有 3 个文件、7 处成员查找（外加 3 处 `Invoke`/`SetValue` 调用），其中 1 处在产品代码（`TerminalHostPtyConnection`），另 2 处是探针与 Spike 场景。
4. **XAML 层已具备 AOT 条件**：13 个 `.axaml`、95 处 `x:DataType`、0 处 `x:CompileBindings="False"`，且 `AvaloniaUseCompiledBindingsByDefault=true`。

分级计数：**P0 = 4 项，P1 = 12 项，P2 = 9 项**。

工具链前置已满足：SDK `10.0.300`；MSVC `link.exe` 存在于 `D:\Program Files\Microsoft Visual Studio\2022\Community\VC\Tools\MSVC\14.38.33130\bin\Hostx64\x64\`（另有 14.43 / 14.44）。NativeAOT 的本地链接器依赖不缺。

---

## 1. 审计范围与工程规模

| 项目 | TFM | OutputType | `.cs` 文件 | 代码行 | 直接 PackageReference |
|---|---|---:|---:|---:|---:|
| `desktop\Coax.Desktop` | `net10.0` | `WinExe` | 124 | 65,964 | 6 |
| `desktop\Coax.Acp` | `net10.0` | Library | 17 | 4,360 | 0 |
| `desktop\Coax.MockAgent` | `net10.0` | `Exe` | 1 | 1,243 | 0 |
| `desktop\Coax.Spike` | `net10.0` | `Exe` | 24 | 6,367 | 0 |
| `server\ChatACP.WorkerServer.Core` | `net9.0` | Library | 69 | 20,033 | 2 |
| `server\ChatACP.WorkerServer.Tests` | `net9.0` | Library（测试） | 30 | 6,834 | 3 |

解决方案成员（本会话读取）：

- `desktop\Coax.slnx`：`Coax.Acp`、`Coax.Desktop`、`Coax.Spike`、`Coax.MockAgent`、`../server/ChatACP.WorkerServer.Core`
- `server\ChatACP.WorkerServer.slnx`：`ChatACP.WorkerServer.Core`、`ChatACP.WorkerServer.Tests`

公共属性（两个 `Directory.Build.props`）：`RollForward=Major`、`LangVersion=latest`、`Nullable=enable`、`ImplicitUsings=enable`、`TreatWarningsAsErrors=false`、`GenerateDocumentationFile=false`、`InvariantGlobalization=false`。

仓库内**没有** `Directory.Packages.props`、`NuGet.config`、`Directory.Build.targets`、`global.json`（本会话核实）。

---

## 2. 直接 PackageReference 全量清单与 NativeAOT 状态

「程序集实测」列来自本会话对 `.nuget\packages` 下 DLL 的字节扫描，检测 `IsTrimmable` / `IsAotCompatible` 标记字符串；这是包作者声明的兼容性信号，不是编译器结论。

| 项目 | 直接包 | 版本 | 程序集实测 | AOT 结论 |
|---|---|---|---|---|
| Coax.Desktop | `Avalonia` | 12.1.4 | `Avalonia.Base` / `Avalonia.Controls`：`IsTrimmable=True`、`IsAotCompatible=True` | 可用 |
| Coax.Desktop | `Avalonia.Desktop` | 12.1.4 | `Avalonia.Desktop` / `Avalonia.Win32`：`True` / `True` | 可用；**元包会把 X11/FreeDesktop/Native 一起带进闭包**（见 P1-6） |
| Coax.Desktop | `Avalonia.Themes.Fluent` | 12.1.4 | `True` / `True` | 可用 |
| Coax.Desktop | `Avalonia.Fonts.Inter` | 12.1.4 | `False` / `False`（纯字体资源） | 无代码，不影响 |
| Coax.Desktop | `CommunityToolkit.Mvvm` | 8.4.2 | `False` / `False`，带 `RequiresUnreferencedCode` + `RequiresDynamicCode` | 只用到源生成部分，见 P1-9 |
| Coax.Desktop | `Iciclecreek.Avalonia.Terminal` | 4.1.4 | `True` / `True` | 可用；其内部触发 Porta.Pty 的反射（P1-2） |
| Coax.Acp | （无直接包） | — | — | 由 `Core` 与桌面侧带入 |
| Coax.MockAgent | （无直接包） | — | — | 纯 BCL |
| Coax.Spike | （无直接包） | — | — | 项目引用 Coax.Acp + Coax.Desktop |
| WorkerServer.Core | `System.IO.Hashing` | 8.0.0 | `True` / `False` | 可用（纯托管 xxHash） |
| WorkerServer.Core | `ZstdSharp.Port` | 0.8.6 | `ZstdSharp.dll`：`False` / `False`（纯 C# 移植） | 可用；无 `RequiresUnreferencedCode` 标记 |
| WorkerServer.Tests | `Microsoft.NET.Test.Sdk` | 17.11.1 | — | 测试工程**不参与** AOT 发布（P0-3） |
| WorkerServer.Tests | `xunit` | 2.9.2 | — | 同上 |
| WorkerServer.Tests | `xunit.runner.visualstudio` | 2.8.2 | — | 同上 |

### 2.1 影响闭包的传递依赖（`desktop\Coax.Desktop\packages.lock.json` + `artifacts\win-x64` 实测）

| 传递包 | 版本 | 程序集实测 | 说明 |
|---|---|---|---|
| `SkiaSharp` | 3.119.4 | `IsTrimmable=True`、`IsAotCompatible=False` | 渲染后端；AOT 下预计出现未标注的裁剪告警 |
| `SkiaSharp.HarfBuzz` | 3.119.4 | — | 文本整形桥 |
| `HarfBuzzSharp` | 8.3.1.5 | `True` / `False` | 同上 |
| `MicroCom.Runtime` | 0.11.6 | `False` / `False` | 仅 macOS 后端使用，但仍在 `win-x64` 输出目录里 |
| `Avalonia.MicroCom` | 12.1.4 | `True` / `False` | 同上 |
| `Tmds.DBus.Protocol` | 0.94.1 | `False` / `False` | Linux 后端依赖，`win-x64` 输出目录里**实际存在**（0.22 MiB） |
| `Avalonia.X11` / `Avalonia.FreeDesktop` / `Avalonia.FreeDesktop.AtSpi` / `Avalonia.Native` | 12.1.4 | `True` / `False` | Windows 包内不需要，但被元包拉入 |
| `Porta.Pty` | 2.2.4 | `True` / `True` | ConPTY 封装 |
| `XTerm.NET` | 3.0.3 | `True` / `True` | 终端控件 |
| `Microsoft.Windows.Console.ConPTY` | 1.24.260710001 | 原生 DLL | 经 `Content Include="conpty\**\*"` 随包复制 |
| `NeoSmart.Unicode`（`Unicode.net`）/ `Wcwidth` | 2.0.0 / 4.0.1 | `False` / `False` | 终端宽度计算，纯托管 |
| `Avalonia.BuildServices` / `Avalonia.Remote.Protocol` | 11.3.2 / 12.1.4 | — | 构建期 / devtools 用，不进入运行期热路径 |

`win-x64` 发布目录实测 233 个文件、112.2 MiB，其中 `libSkiaSharp.dll` 11.09 MiB、`libHarfBuzzSharp.dll` 1.73 MiB，且**存在** `Avalonia.X11.dll`、`Avalonia.FreeDesktop.dll`、`Avalonia.Native.dll`、`Tmds.DBus.Protocol.dll`。这四份 DLL 是 AOT 编译面的实际来源。

---

## 3. P0（阻断 AOT 发布，或 AOT 下必然运行期失败）

### P0-1 全解决方案没有任何 AOT / 裁剪接线

**文件:行**

- `desktop\Directory.Build.props:3-12`
- `server\Directory.Build.props:3-12`
- `desktop\Coax.Desktop\Coax.Desktop.csproj:3-14`
- `desktop\Coax.Acp\Coax.Acp.csproj:3-6`
- `desktop\Coax.MockAgent\Coax.MockAgent.csproj:3-7`
- `desktop\Coax.Spike\Coax.Spike.csproj:3-7`
- `server\ChatACP.WorkerServer.Core\ChatACP.WorkerServer.Core.csproj:3-5`
- `server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj:3-5`

全仓 `grep`（`*.cs` / `*.csproj` / `*.props` / `*.ps1`）对 `PublishAot`、`IsAotCompatible`、`EnableTrimAnalyzer`、`EnableAotAnalyzer`、`TrimMode`、`RequiresUnreferencedCode`、`DynamicDependency`、`UnconditionalSuppressMessage`、`SuppressTrimAnalysisWarnings` 的结果是 **0 命中**。

**为什么影响 AOT**
`PublishAot` 只通过命令行传入时，编译期没有 trim/AOT 分析器，告警会在发布阶段一次性涌出且**默认按程序集折叠成一条**（single-warn），无法满足「0 warning，且无法消除的逐条给出文件:行」这一验收口径。同时没有 `IsAotCompatible=true` 的库工程不会在 `dotnet build` 阶段暴露自身问题。

**建议方案（不改产品逻辑）**

1. 在两个 `Directory.Build.props` 各加一段统一开关，默认关闭、AOT 变体打开：
   ```xml
   <PropertyGroup Condition="'$(CoaxAot)' == 'true'">
     <PublishAot>true</PublishAot>
     <IsAotCompatible>true</IsAotCompatible>
     <EnableAotAnalyzer>true</EnableAotAnalyzer>
     <EnableTrimAnalyzer>true</EnableTrimAnalyzer>
     <EnableSingleFileAnalyzer>true</EnableSingleFileAnalyzer>
     <TrimmerSingleWarn>false</TrimmerSingleWarn>
     <IlcGenerateStackTraceData>false</IlcGenerateStackTraceData>
   </PropertyGroup>
   ```
2. 库工程（`Coax.Acp`、`ChatACP.WorkerServer.Core`）设 `IsAotCompatible=true`，让分析器在 `build.ps1 -Dev` 就能报。
3. `TrimmerSingleWarn=false` 是拿到逐条告警的前提，必须显式设。

**验证命令**

```powershell
# 逐条告警（不做全局抑制）
dotnet build desktop\Coax.slnx -c Release -p:CoaxAot=true 2>&1 | Tee-Object artifacts\aot-build.log
Select-String artifacts\aot-build.log -Pattern 'IL2026|IL3050|IL2104|IL3053' | Measure-Object
```

---

### P0-2 `System.Text.Json` 全部为反射式序列化，零源生成

**文件:行（19 处产品调用点，基线 `c51c3a7`）**

| 位置 | 形态 |
|---|---|
| `desktop\Coax.Desktop\Program.cs:283` | `JsonSerializer.Serialize(new ForwardRequest(cwd, file))` |
| `desktop\Coax.Desktop\Program.cs:340` | `JsonSerializer.Deserialize<ForwardRequest>(line)` |
| `desktop\Coax.Desktop\Services\LayoutStore.cs:143` | `Deserialize<LayoutState>(..., Json)` |
| `desktop\Coax.Desktop\Services\LayoutStore.cs:162` | `Serialize(Normalize(state), Json)` |
| `desktop\Coax.Desktop\Services\TerminalRestoreStore.cs:73` | `Deserialize<TerminalRestoreState>` |
| `desktop\Coax.Desktop\Services\TerminalRestoreStore.cs:122` | `Deserialize<TerminalRestoreState>` |
| `desktop\Coax.Desktop\Services\TerminalRestoreStore.cs:132` | `Serialize(state, Json)` |
| `desktop\Coax.Desktop\Services\TerminalRestoreStore.cs:167` | `Deserialize<TerminalRestoreState>` |
| `desktop\Coax.Desktop\Services\TerminalRestoreStore.cs:203` | `Serialize(state, Json)` |
| `desktop\Coax.Desktop\Controls\JsonTree.cs:215` | `JsonSerializer.Serialize(string)`（笔误成本低，但同样命中注解） |
| `desktop\Coax.Acp\TranscriptRecorder.cs:61` | `Serialize(TranscriptEntry)` |
| `desktop\Coax.Acp\TranscriptRecorder.cs:118` | `Serialize(new { ... })`（匿名类型） |
| `server\...\Workers\NotifyInbox.cs:245` | `Serialize(WorkerCompletionNotice)` |
| `server\...\Config\ServerConfig.cs:162` | `SerializeToNode(new { ... })` |
| `server\...\Workers\WorkerService.Api.J.cs:74` | `SerializeToNode(earlier, JsonOpts)` |
| `server\...\Workers\WorkerService.Tool.cs:117` | `SerializeToNode(w, JsonOpts)` |
| `server\...\Workers\WorkerService.Tool.cs:127` | `SerializeToNode(d, JsonOpts)` |
| `server\...\Workers\WorkerService.Tool.cs:171` | `SerializeToNode(s, JsonOpts)` |
| `server\...\Acp\GrokSessionDisk.cs:216` | `Deserialize<SummaryJson>(raw)` |

测试工程同类调用（不参与 AOT 发布，仅需在 IL 下继续通过）：`server\...\Tests\Acp\GrokSessionDiskTests.cs:43,101`、`DshSessionDiskTests.cs:42,43,44,52,53,54,81,100`。

**为什么阻断**
本会话用反射读取本机 `System.Text.Json`（9.0.0.0），确认所有反射式重载的注解：

```
Serialize<TValue>(TValue, JsonSerializerOptions)          -> RequiresUnreferencedCode | RequiresDynamicCode
Deserialize<TValue>(String, JsonSerializerOptions)        -> RequiresUnreferencedCode | RequiresDynamicCode
SerializeToNode<TValue>(TValue, JsonSerializerOptions)    -> RequiresUnreferencedCode | RequiresDynamicCode
Serialize<TValue>(TValue, JsonTypeInfo<TValue>)           -> （无注解）
```

NativeAOT 下 `PublishAot=true` 会强制 `PublishTrimmed=true`（`Microsoft.NET.Publish.targets:23` 实测），成员元数据不再保证保留；反射式路径在运行期拿不到属性会抛 `NotSupportedException` 或产出空对象。这同时打断验收 1（0 告警）与验收 5（无回归）。

**建议方案：按 DTO 建一个 `JsonSerializerContext`，不改调用语义**

1. 桌面侧新增 `Services/CoaxJsonContext.cs`：
   ```csharp
   [JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
   [JsonSerializable(typeof(ForwardRequest))]
   [JsonSerializable(typeof(LayoutState))]
   [JsonSerializable(typeof(TerminalRestoreState))]
   [JsonSerializable(typeof(TranscriptEntry))]
   internal sealed partial class CoaxJsonContext : JsonSerializerContext { }
   ```
   注意 `LayoutStore.Json`（`LayoutStore.cs:108`）当前带 `PropertyNameCaseInsensitive` 与 `WhenWritingNull`，源生成选项要逐项对齐，否则读写不兼容既有 `layout.json`。
2. 服务端新增 `Workers/ServerJsonContext.cs`，覆盖 `SummaryJson`、`WorkerSummary`、`WorkerDutyPreset`、`WorkerCompletionNotice`，并用 `JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)` 对齐 `WorkerService.cs:182` 的 `JsonSerializerDefaults.Web`。
3. 调用点改成 `JsonSerializer.Serialize(value, CoaxJsonContext.Default.ForwardRequest)` 或 `JsonSerializer.Serialize(value, typeof(T), context)`。
4. **匿名类型必须替换**：`TranscriptRecorder.cs:118`、`ServerConfig.cs:162` 改成具名 record（源生成不支持匿名类型）。
5. `JsonTree.cs:215` 只序列化一个字符串：改用 `JsonEncodedText.Encode(value)` 或手写转义，去掉 STJ 依赖。
6. `JsonNode` / `JsonObject` / `JsonDocument` 路径（`McpHost.cs:223`、`WorkspaceLauncher.cs:217`、`AgentsConfig.cs:63`、`WorkflowEngine.cs:881` 等）**已经是 AOT 安全**，不需要改。

**验证命令**

```powershell
# 1) 静态：确认再无反射式重载
Select-String -Path desktop\**\*.cs,server\**\*.cs -Pattern 'JsonSerializer\.(Serialize|Deserialize|SerializeToNode)\s*[(<]' |
  Where-Object { $_.Line -notmatch 'JsonTypeInfo|Context\.Default|\.Default\.' }

# 2) 动态：AOT 产物逐路径触发（见 P0-4 的发布命令后）
artifacts\win-x64-aot\Coax.Desktop.exe --mock
# 观测：启动即读写 layout.json / terminal-restore.json；退出后从 --shot 的 err.txt 应为 0 字节
```

---

### P0-3 发布矩阵未定义：`slnx` 级 AOT 发布会把库 / 测试 / Spike 一并卷进去

**文件:行**

- `desktop\Coax.slnx:1-7`（含 3 个可执行 / 可发布项 + 2 个库）
- `server\ChatACP.WorkerServer.slnx:1-4`（含 xunit 测试工程）
- `desktop\publish.ps1:45-68`（当前只支持一个发布目标 `Coax.Desktop.csproj`，`-p:PublishReadyToRun` 与 AOT 互斥）

**为什么影响**
`dotnet publish -p:PublishAot=true` 作用在解决方案上时会对每个项目执行发布。`ChatACP.WorkerServer.Tests` 依赖 `Microsoft.NET.Test.Sdk`，AOT 化既无意义也会失败；`Coax.Acp` 与 `Core` 是库，发布只产出空壳。缺少矩阵会导致「`dotnet publish` 成功」这条验收无法用一条命令复现、也无法与 IL 包逐项对照。

**建议方案**
在文档与脚本里固定矩阵，AOT 脚本按矩阵逐项发布：

| 目标 | 项目 | AOT 形态 | 备注 |
|---|---|---|---|
| A1 | `desktop\Coax.Desktop` | 必须 | 主交付物，`WinExe` |
| A2 | `desktop\Coax.MockAgent` | 必须 | `--mock` 辅助进程，随包 |
| A3 | `desktop\Coax.Spike` | 建议 | 24 个场景回归入口 |
| A4 | `desktop\Coax.Acp` | 否 | 由 A1 带入 |
| A5 | `server\ChatACP.WorkerServer.Core` | 否 | 由 A1/A2 带入 |
| A6 | `server\ChatACP.WorkerServer.Tests` | 否 | 仅在 IL 下 `dotnet test` |

同时 `publish.ps1` 需要新分支：AOT 形态下 `PublishReadyToRun` 必须为 `false`（R2R 与 ILC 互斥），`PublishSingleFile` 与 AOT 组合要显式声明，`-p:DebugType=none` 之外再加 `-p:StripSymbols=true`。

**验证命令**

```powershell
# 逐项发布，任一非 0 即失败
$targets = @('desktop\Coax.Desktop\Coax.Desktop.csproj','desktop\Coax.MockAgent\Coax.MockAgent.csproj','desktop\Coax.Spike\Coax.Spike.csproj')
foreach ($t in $targets) {
  dotnet publish $t -c Release -r win-x64 --self-contained true -p:PublishAot=true `
    -p:PublishReadyToRun=false -p:TrimmerSingleWarn=false -p:StripSymbols=true `
    -o "artifacts\aot\$(Split-Path (Split-Path $t) -Leaf)"
  if ($LASTEXITCODE -ne 0) { "FAILED $t"; break }
}
```

---

### P0-4 `BuiltInComInteropSupport=true` 与 NativeAOT 的 COM 模型冲突

**文件:行**：`desktop\Coax.Desktop\Coax.Desktop.csproj:7`

```xml
<BuiltInComInteropSupport>true</BuiltInComInteropSupport>
```

**为什么影响**
本机 SDK 实测：该属性会写入运行期开关 `System.Runtime.InteropServices.BuiltInComInterop.IsSupported`（`C:\Program Files\dotnet\sdk\10.0.300\Sdks\Microsoft.NET.Sdk\targets\Microsoft.NET.Sdk.targets:663-666`）。这个开关控制的是**内置 COM 互操作**（RCW / `[ComImport]` / `Marshal.GetObjectForIUnknown`），NativeAOT 不支持该模型。

本会话对 `Avalonia.Win32.dll`（12.1.4）做字节扫描：`ComImport=False`、`GetTypedObjectForIUnknown=False`、`GetObjectForIUnknown=False`、`ComWrappers=False`，同时存在 `UnmanagedCallersOnly=True`、`OleInitialize=True`、`IDataObject=True`。说明 Avalonia 12 的 Win32 后端用自建 vtable 回调实现 OLE，**理论上不需要**这个开关（推测，未在 AOT 产物上验证）。

**建议方案**

1. AOT 变体下去掉 `BuiltInComInteropSupport`（或改条件属性 `Condition="'$(CoaxAot)' != 'true'"`）。
2. 优先验证三处 OLE 路径：剪贴板（`HtmlClipboard.cs:51-69` 是裸 Win32，不受影响）、拖放、`IDataObject` 相关自动化。
3. 若确有内置 COM 需求，改用 `[GeneratedComInterface]` / `ComWrappers` 源生成路径自写包装；不要保留全局开关。

**验证命令**

```powershell
# 发布后确认特性开关未写进产物（NativeAOT 产物无 runtimeconfig，改为看编译是否报错）
dotnet publish desktop\Coax.Desktop\Coax.Desktop.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishAot=true -p:BuiltInComInteropSupport=false -p:TrimmerSingleWarn=false -o artifacts\probe-com
Select-String artifacts\probe-com\*.log -Pattern 'BuiltInComInterop|IL3051|error' -ErrorAction SilentlyContinue

# 运行期：拖放 + 复制为 HTML
artifacts\probe-com\Coax.Desktop.exe --mock
# 观测：标题栏拖动、会话流「复制为 HTML」不抛异常；err.txt 0 字节
```

---

## 4. P1（AOT 下需要处理或必须逐条核对的项）

### P1-1 `Assembly.GetEntryAssembly()?.Location` 依赖磁盘路径

**文件:行**：`desktop\Coax.Desktop\Services\WorkspaceLauncher.cs:385`

```csharp
if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
{
    var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location;
    if (string.IsNullOrEmpty(entry)) { error = "取不到入口程序集"; return false; }
    start.ArgumentList.Add(entry);
}
```

**为什么影响**
`Assembly.Location` 在单文件 / AOT 下不可用（返回空串或抛 `NotSupportedException`，具体行为未在 AOT 产物实测）。该分支只在宿主进程名是 `dotnet`（开发期 `dotnet run`）时触发，AOT 产物的进程名是 `Coax.Desktop.exe`，因此**这条路径在 AOT 下是死代码**——但 ILC 仍会保留并报告注解告警，且「切换工作区」失败会返回 `取不到入口程序集`。

**建议方案**
把入口定位改为 `Environment.ProcessPath` + `AppContext.BaseDirectory`；`dotnet` 分支用 `AppContext.GetData("APP_CONTEXT_DEPS_FILES")` 或 `Environment.GetCommandLineArgs()[0]` 兜底。彻底方案：AOT 下不允许该分支，显式写 `if (!RuntimeFeature.IsDynamicCodeSupported) { error = "AOT 形态不支持从 dotnet 宿主重启"; return false; }`。

**验证命令**

```powershell
Select-String -Path desktop\**\*.cs -Pattern 'Assembly\.(GetEntryAssembly|GetExecutingAssembly)\(\)\?\.Location|\.Location'
dotnet publish ... -p:PublishAot=true 2>&1 | Select-String 'IL30'
```

---

### P1-2 反射构造 `PtyExitedEventArgs`（产品代码，第三方 internal 构造器）

**文件:行**：`desktop\Coax.Desktop\Services\TerminalHostPtyConnection.cs:70-79`

```csharp
var args = ExitedArgsCtor?.Invoke(new object[] { code }) as PtyExitedEventArgs;
...
private static readonly ConstructorInfo? ExitedArgsCtor =
    typeof(PtyExitedEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
        binder: null, types: new[] { typeof(int) }, modifiers: null);
```

**为什么影响**
`Porta.Pty` 把该构造器设为 internal，`GetConstructor(NonPublic)` 在裁剪后不保证保留；`ConstructorInfo.Invoke` 走反射调用，AOT 下需要元数据。当前实现「拿不到就只更新 ExitCode」，即不会崩，但 `ProcessExited` 事件不再触发 → 终端页签「进程已退出」状态不会刷新，属功能回归。

**建议方案（按优先级）**
1. **首选**：给该类型加静态 `DynamicDependency`，这是官方支持且可审计的保根方式：
   ```csharp
   [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(PtyExitedEventArgs))]
   static TerminalHostPtyConnection() { }
   ```
2. 次选：不构造第三方事件参数，改为在 Coax 侧定义 `Action<int>` 退出回调，把 `IPtyConnection.ProcessExited` 的 `PtyExitedEventArgs` 只在兼容层转换（需要改 `TerminalPanel.axaml.cs:161` 的订阅点）。
3. 不建议全局 `UnconditionalSuppressMessage`：删除反射后告警自然消失。

**验证命令**

```powershell
dotnet publish desktop\Coax.Desktop\Coax.Desktop.csproj -p:PublishAot=true -p:TrimmerSingleWarn=false ... 2>&1 |
  Select-String 'TerminalHostPtyConnection|IL2075'
# 运行期：开一个终端 → 输入 exit → 观察页签状态与 `[exit]` 诊断行
```

---

### P1-3 探针反射读私有字段（产品程序集内，仅取证用）

**文件:行**：`desktop\Coax.Desktop\Views\MainWindow.TermTuiProbe.cs:216-228`

```csharp
var field = typeof(TerminalPanel).GetField("_cellH", BindingFlags.Instance | BindingFlags.NonPublic);
var field = typeof(Controls.TerminalRowView).GetField("_lineH", BindingFlags.Instance | BindingFlags.NonPublic);
```

**为什么影响**
`--shot` 取证（`run.ps1 -Shot`）依赖这两个值算网格几何。裁剪后字段名不保证保留 → 探针输出 `0`，取证断言失效，直接影响验收 5 的「GUI 冒烟」在 AOT 形态下无法复现。

**建议方案**
把 `_cellH` / `_lineH` 提成 `internal` 只读属性（`Coax.Desktop` 已对 `Coax.Spike` 开 `InternalsVisibleTo`），探针直接读属性；或加 `[DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicFields, typeof(TerminalPanel))]`。前者零反射，推荐。

**验证命令**

```powershell
pwsh -File run.ps1 -Shot $env:TEMP\coax-aot-shot -ShotExit -Wait
# 判据：exit=0、36 张 PNG、err.txt 0 字节；与 IL 形态同位置截图逐像素对照
```

---

### P1-4 Spike 场景反射调用私有方法/字段

**文件:行**：`desktop\Coax.Spike\R3Scenario.cs:359-361, 394-397, 406, 419`

```csharp
var method = typeof(GrokSession).GetMethod("DoReconnectLeaderAsync", BindingFlags.Instance | BindingFlags.NonPublic);
var ctsField = typeof(GrokSession).GetField("_reconnectCts", ...);
reconnectField.SetValue(session, gate.Task);
lostField.SetValue(session, true);
```

**为什么影响**
R3 断线重连场景在 AOT 化的 `Coax.Spike` 里会因取不到成员而静默跳过或抛 `NullReferenceException`，导致场景 0 通过。

**建议方案**
与 P1-3 同：把这些入口改成 `internal` 方法/属性并给 `Coax.Spike` 开放（`Coax.Acp` 需加 `InternalsVisibleTo("Coax.Spike")`，`Coax.Desktop.csproj:47-49` 已有同类条目可参照）。备选 `DynamicDependency`。

**验证命令**

```powershell
artifacts\aot\Coax.Spike\Coax.Spike.exe all
# 逐场景看 PASS/FAIL 行；与 IL 形态同命令输出逐行比对
```

---

### P1-5 `RegexOptions.Compiled`（30 处）与运行期构造的正则（4 处）

**文件:行（静态 `Compiled` 模式，节选全量命中）**

- `desktop\Coax.Desktop\Controls\MarkdownBlock.cs:42`、`Controls\CodeText.cs:53`
- `desktop\Coax.Desktop\ViewModels\FileViewerViewModel.cs:754-759`
- `desktop\Coax.Desktop\Services\TerminalLinks.cs:25,30`、`Services\TerminalEntryNaming.cs:44-50`
- `desktop\Coax.Desktop\Services\HostToolBridge.cs:376,381`（**运行期构造**，且带 `Compiled`）
- `server\...\Workers\ToolDetailSections.cs:23-30`
- `server\...\Text\AnsiText.cs:16,20,24,31,34`、`Acp\EnvSanitize.cs:42,225`

**运行期构造的正则（无 `Compiled`）**

- `desktop\Coax.Desktop\ViewModels\TerminalViewModel.cs:1813`（`new Regex(pattern, options, 250ms)`）
- `server\...\Workers\ConfirmPolicy.cs:187,192`（配置里的 glob 转正则）
- `server\...\Acp\AgentType.cs:49`（`new Regex(@"\s")`）

**为什么影响**
`RegexOptions.Compiled` 的实现依赖 `DynamicMethod` / 动态代码生成。本会话读取本机运行时（.NET 9.0.10）确认 `Regex` 的构造器本身**没有** `RequiresDynamicCode` 注解，所以 ILC 不会报错——风险在运行期语义：AOT 下无法生成动态方法，`Compiled` 退化或抛异常（未验证）。同时 4 处运行期模式无法预编译，AOT 下只能解释执行，逐字搜索/链接检测的吞吐会下降。

**建议方案**
1. 26 处固定模式改 `[GeneratedRegex]`（源生成，AOT 首选的唯一正解）：
   ```csharp
   [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
   private static partial Regex AnsiRe();
   ```
2. `HostToolBridge.cs:376,381` 保留运行期构造，但**去掉 `RegexOptions.Compiled`**（用户在搜索框输入的模式无法预生成）。
3. `ConfirmPolicy.cs:187,192` 属配置驱动，去掉 `Compiled`；如需吞吐可加小型模式缓存（已有 `_regex` 字段）。
4. `AgentType.cs:49` 改用 `char.IsWhiteSpace` 或 `[GeneratedRegex(@"\s")]`。

**验证命令**

```powershell
# 迁移前后计数应为 0
Select-String -Path desktop\**\*.cs,server\**\*.cs -Pattern 'RegexOptions\.Compiled' | Measure-Object
# AOT 产物内触发：会话流 ANSI 清洗、终端链接识别、MCP 搜索正则
artifacts\aot\Coax.Desktop\Coax.Desktop.exe --mock
# 观测：无 NotSupportedException；用 IL 形态做同场景耗时对照（见 §7）
```

---

### P1-6 `Avalonia.Desktop` 元包把三个非 Windows 后端拉进 `win-x64` 闭包

**文件:行**：`desktop\Coax.Desktop\Coax.Desktop.csproj:36`

**为什么影响**
本会话实测 `artifacts\win-x64` 里同时存在 `Avalonia.X11.dll`(0.39 MiB)、`Avalonia.FreeDesktop.dll`(0.24 MiB)、`Avalonia.Native.dll`(0.34 MiB)、`Tmds.DBus.Protocol.dll`(0.22 MiB)。ILC 会把这四份纳入编译，而 `Tmds.DBus.Protocol` 与 `Avalonia.Native` 都**没有** `IsTrimmable` / `IsAotCompatible` 标记，是会持续产出无法消除告警的来源，也白占 AOT 产物体积。

**建议方案**
1. 用 `Avalonia.Win32` + `Avalonia.Skia` 替换 `Avalonia.Desktop`（COAX 已是 Windows-only：`http.sys`、`user32`、ConPTY）。这样 `UsePlatformDetect()` 只解析 Win32 后端。
2. 若必须保留跨平台，用 `TrimmerRootAssembly` 反向排除 + `IlcTrimMetadata`，但那样告警只能靠抑制，不满足验收 1 的「可审计抑制」精神。
3. 无论哪种，都要同步 `packages.lock.json`（`RestorePackagesWithLockFile=true`，`Coax.Desktop.csproj:10`），升包必须显式改锁文件。

**验证命令**

```powershell
# 发布后不应再看到这四个程序集
Get-ChildItem artifacts\aot\Coax.Desktop -Filter *.dll | Where-Object { $_.Name -match 'X11|FreeDesktop|Avalonia.Native|Tmds' }
# 期望：空
Select-String artifacts\aot-desktop.log -Pattern 'Tmds|Avalonia\.Native' | Measure-Object
```

---

### P1-7 `SkiaSharp` / `HarfBuzzSharp` / `MicroCom.Runtime` 未声明 `IsAotCompatible`

**文件:行**：`desktop\Coax.Desktop\packages.lock.json`（`SkiaSharp 3.119.4`、`SkiaSharp.HarfBuzz 3.119.4`、`HarfBuzzSharp 8.3.1.5`、`MicroCom.Runtime 0.11.6`）

**为什么影响**
这四者都没有 `IsAotCompatible` 标记（`SkiaSharp`/`HarfBuzzSharp` 只有 `IsTrimmable`）。它们自身主要是 P/Invoke，AOT 通常可用，但包内若存在反射式类型扫描（字体族枚举、序列化 attr），ILC 会报 IL2xxx 且无法从 Coax 侧消除。

**建议方案**
1. 先按 P1-6 收敛闭包，把 `MicroCom.Runtime`（macOS）排除。
2. `SkiaSharp` / `HarfBuzzSharp` 保持现状，AOT 发布后逐条核对告警：若告警落在 `SKTypeface` 字体枚举，改为显式传字体文件路径（`WithInterFont()` 已固定 Inter，见 `Program.cs:423-428`）。
3. 不允许对整包加 `NoWarn`；只对确认无影响的单个 IL 编号 + 单文件抑制，并在本文档追加「抑制理由」条目。

**验证命令**

```powershell
dotnet publish desktop\Coax.Desktop\Coax.Desktop.csproj -p:PublishAot=true -p:TrimmerSingleWarn=false ... 2>&1 |
  Tee-Object artifacts\aot-desktop.log
Select-String artifacts\aot-desktop.log -Pattern 'SkiaSharp|HarfBuzzSharp|MicroCom' -Context 0,1
```

---

### P1-8 `HttpListener`（http.sys）MCP host 与 host tool bridge

**文件:行**

- `desktop\Coax.Desktop\Services\McpHost.cs:29`（字段）、`75`（`new HttpListener()`）、`83`（`AppDomain.CurrentDomain.ProcessExit`）、`178-192`（接受循环）、`529/538/547/563`（请求判定与 JSON/SSE 回复）、`582`（`TcpListener` 探口）
- `desktop\Coax.Desktop\Services\HostToolBridge.cs:45,131,139,177-191,249,258,264,759`
- 客户端：`Views\MainWindow.axaml.cs:7811`（`new McpHost(...)`）、`Services\WorkspaceRuntime.cs:133,168`、`ViewModels\MainWindowViewModel.cs:510`

**为什么影响**
`HttpListener` 在 Windows 上走 `httpapi.dll`（http.sys）P/Invoke，与 NativeAOT 本身不冲突（未验证）。真正的风险有三点：① `HttpListener` 依赖 `Uri`/`AuthenticationSchemes` 的模板路径，裁剪后行为需实测；② `AppDomain.CurrentDomain.ProcessExit` 在 AOT 下可注册，但若静态构造/`Console.CancelKeyPress` 顺序变化，`McpHost.Close()`（`McpHost.cs:161` 注释说明句柄只由 `Close()` 释放）可能漏执行，留下 http.sys 前缀占用；③ `TcpListener` 探空闲端口在 AOT 下无差异。

**建议方案**
1. 先原样保留，AOT 产物实测 `~/.chatacp/mcp.coax.json` 生成、`/mcp` 四次握手、SSE 回复。
2. 把清理从 `ProcessExit` 改为 `try/finally` + `IHostApplicationLifetime` 等价物（Coax 侧自写 `AppLifetime`），保证 AOT 与异常路径都能 `_listener.Close()`。
3. 若 `HttpListener` 在 AOT 下受限，替代方案是自写 `TcpListener` + 最小 HTTP/1.1 解析（仓库已有 `TcpListener` 用法与 SSE 手写回复，改造成本可控），不引入 ASP.NET Core（会显著增大 AOT 体积）。

**验证命令**

```powershell
artifacts\aot\Coax.Desktop\Coax.Desktop.exe --mock
# 另开窗外：
curl.exe -s http://127.0.0.1:<port>/<prefix>mcp -H "Authorization: Bearer <token>" -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","id":1,"method":"initialize"}'
# 判据：返回 JSON-RPC 结果；退出应用后 Get-NetTCPConnection -LocalPort <port> 为空
```

---

### P1-9 `CommunityToolkit.Mvvm` 只用到源生成部分，需以 IL2104 逐条确认

**文件:行**：`desktop\Coax.Desktop\Coax.Desktop.csproj:39`；使用面 `ViewModels\*.cs`（`[ObservableProperty]` 371 处、`[RelayCommand]` 229 处，全部在 `Coax.Desktop`）

**为什么影响**
`CommunityToolkit.Mvvm.dll` 实测 `IsTrimmable=False` 且带 `RequiresUnreferencedCode` / `RequiresDynamicCode`。但本会话确认仓库**没有**使用 `Ioc.Default`、`IMessenger` / `WeakReferenceMessenger`、`ObservableValidator`、`ObservableRecipient`（0 命中）。`[ObservableProperty]` / `[RelayCommand]` 生成的是普通属性与 `RelayCommand` 实例，AOT 安全。

**建议方案**
1. 保持包不变；AOT 发布后检查是否有 IL2104（"Assembly 'CommunityToolkit.Mvvm' produced trim warnings"）。若有，加 `TrimmerRootAssembly` 不需要，改为按告警指向的具体成员决定。
2. 明确禁止后续引入 `Ioc` / `Messenger`（可在 `docs/design` 里写成约束），避免把 AOT 风险带回来。

**验证命令**

```powershell
Select-String artifacts\aot-desktop.log -Pattern 'IL2104|CommunityToolkit'
Select-String -Path desktop\**\*.cs -Pattern 'Ioc\.Default|WeakReferenceMessenger|ObservableValidator' | Measure-Object  # 期望 0
```

---

### P1-10 发布脚本没有 AOT 分支，体积闸门与 PDB 规则需按 AOT 重定

**文件:行**：`desktop\publish.ps1:45-68`（`-p:PublishReadyToRun`）、`71`（删除 `*.pdb`）、`83-88`（200 MiB 闸门）、`92-96`（写形态标记 `il`/`r2r`）；`build.ps1:34-48`（参数集）、`5-12`（用法注释）；`run.ps1:17-20`（按形态标记重发）

**为什么影响**
验收 3 要求「新增 NativeAOT 专用 Build 与 Run 脚本，保留现有 IL 脚本」。当前形态标记只有 `il` / `r2r`，`run.ps1` 依据标记判断是否重发；不做扩展会出现「AOT 产物被 IL 标记覆盖」的混乱。`PublishReadyToRun=true` 与 `PublishAot=true` 同时出现会直接报错。

**建议方案**
1. 新增 `build-aot.ps1` / `run-aot.ps1`（或给现有脚本加 `-Aot`），`publish.ps1` 增加 `-Aot` 分支，强制 `PublishReadyToRun=false`、`PublishSingleFile=false`、`StripSymbols=true`。
2. 形态标记扩为 `il` / `r2r` / `aot`，产物目录分 `artifacts\win-x64` 与 `artifacts\win-x64-aot`，避免互相覆盖。
3. 200 MiB 闸门对 AOT 单独给阈值（AOT 单文件通常显著小于复合 R2R 包，需实测后定，不预设）。
4. AOT 形态下 PDB 规则改为 `StripSymbols=true` + `IlcGenerateStackTraceData=false`，仍保留「目录不得有 `*.pdb`」判据。

**验证命令**

```powershell
pwsh -File build-aot.ps1          # 期望 exit 0，打印 FORM aot / SIZE
pwsh -File run-aot.ps1 -Shot $env:TEMP\coax-aot-shot -ShotExit -Wait
pwsh -File build.ps1              # IL 形态仍可用，互不覆盖
```

---

### P1-11 `InvariantGlobalization=false` 带来 ICU 依赖

**文件:行**：`desktop\Directory.Build.props:11`、`server\Directory.Build.props:12`

**为什么影响**
AOT 自包含发布默认不带 ICU。Windows 10 1903+ 由系统提供 ICU，`win-x64` 本机可用；但若目标机缺少系统 ICU，`CultureInfo`/`string.Compare(..., ignoreCase)` 会退化或抛异常。终端宽度计算（`Wcwidth`）与正则 `CultureInvariant` 已显式固定，但 UI 排序、日期格式化仍走当前区域。

**建议方案**
1. 保持 `InvariantGlobalization=false`（功能优先），在 AOT 发布说明里写清「依赖系统 ICU」。
2. 若要绝对自包含，`InvariantGlobalization=true` 并逐项核对日期/数字格式与中文排序；这会改变 UI 文本，属于产品决策，需单独确认。

**验证命令**

```powershell
artifacts\aot\Coax.Desktop\Coax.Desktop.exe --mock
# 观测：日期/时间显示、会话列表排序、终端宽度；与 IL 形态同位置截图对照
```

---

### P1-12 TFM 混用：`Core` 为 `net9.0`，桌面为 `net10.0`

**文件:行**：`server\Directory.Build.props:3`（`net9.0`）、`desktop\Directory.Build.props:3`（`net10.0`）、`desktop\Coax.Acp\Coax.Acp.csproj:10`（跨 TFM 项目引用）

**为什么影响**
AOT 编译需要单一闭包的参考程序集。`net9.0` 的 Core 参与 `net10.0` 的 ILC 编译可以工作，但会引入版本不一致的 BCL 参考，可能出现 `IL3053` 或元数据解析告警，且分析器对 `net9.0` 库的裁剪判定与主程序不一致。

**建议方案**
1. AOT 前置把 `server\Directory.Build.props` 的 `TargetFramework` 提到 `net10.0`（本机已装 10.0.300 SDK 与 10.0.8 运行时）。若必须保留 net9 兼容，用多目标 `net9.0;net10.0` 并在 AOT 发布时选 `net10.0`。
2. `RollForward=Major`（两个 props 第 5 行）对 AOT 产物无意义（原生 exe 不含运行时选择逻辑），保留无害，但要在注释里说明。

**验证命令**

```powershell
dotnet build server\ChatACP.WorkerServer.Core\ChatACP.WorkerServer.Core.csproj -c Release -p:CoaxAot=true
dotnet publish desktop\Coax.Desktop\Coax.Desktop.csproj -p:PublishAot=true ... 2>&1 | Select-String 'IL3053|NETSDK'
```

---

## 5. P2（不影响阻断，但影响 0 告警目标与可维护性）

### P2-1 `Program.cs` 反射读程序集特性

**文件:行**：`desktop\Coax.Desktop\Program.cs:385-390`

```csharp
var name = typeof(Program).Assembly
    .GetCustomAttributes(typeof(TargetFrameworkAttribute), false)
    .OfType<TargetFrameworkAttribute>().FirstOrDefault()?.FrameworkName;
```

**影响**：用于定位 `bin\Release\net10.0` 子目录（开发期）。AOT 下程序集特性可能被裁剪；该值仅在 dev 分支使用。
**方案**：改为编译期常量（`#if` 或 MSBuild 生成的 `ThisAssembly` 风格常量），或直接用 `AppContext.BaseDirectory`。**验证**：`Select-String artifacts\aot-desktop.log -Pattern 'IL2075|GetCustomAttributes'` 应为空。

### P2-2 进程启动与工作目录（150 处，全部显式 `UseShellExecute`）

**文件:行（主要站点）**：`server\...\Acp\AgentSpawn.cs:397-409`（`WorkingDirectory` + `UseShellExecute=false`）、`:556`（`Environment.ProcessPath`）；`desktop\...\Services\WorkspaceLauncher.cs:366-408`；`Services\McpHost.cs` 无进程；`Services\BrowserCdp.cs:136-161`；`Services\VpnService.cs:279-287`；`Services\TaskRunner.cs:164-170`；`Services\SourceControlService.cs:124-135`

**影响**：`Process.Start` 在 AOT 下完全可用；风险只在 `UseShellExecute=true` 依赖 `explorer.exe` 关联与 `AppContext.BaseDirectory` 相对路径解析。
**方案**：逐处补 `WorkingDirectory` 显式化（已有 150 处命中里大多数已设），AOT 形态下禁止依赖 `Assembly.Location` 推导工作目录。**验证**：`--mock` 起 agent、开终端、开浏览器调试端口三路径各跑一次，比对 IL 形态的 `err.txt`。

### P2-3 ConPTY 原生二进制与单文件形态

**文件:行**：`desktop\Coax.Desktop\Coax.Desktop.csproj:24-30`（`Content Include="conpty\**\*"` + `CopyToPublishDirectory`）、`Services\ConPtyApi.cs:94,111-117,156-157`（`NativeLibrary.Load` + `GetDelegateForFunctionPointer`）、`desktop\publish.ps1:56-58`（单文件 `IncludeNativeLibrariesForSelfExtract`）

**影响**：AOT 形态建议用目录形态发布（单文件与 AOT 组合会把原生库解压到临时目录，首次启动变慢，且与 `conpty` 目录语义冲突）。
**方案**：AOT 脚本固定 `PublishSingleFile=false`，`conpty\` 目录随包复制。**验证**：`Test-Path artifacts\aot\Coax.Desktop\conpty\win-x64\conpty.dll` 为 True，且终端能起 ConPTY（诊断无 kernel32 回退告警）。

### P2-4 测试工程内的反射式 JSON

**文件:行**：`server\...\Tests\Acp\GrokSessionDiskTests.cs:43,101`、`DshSessionDiskTests.cs:42-44,52-54,81,100`
**影响**：测试在 IL 下运行，不参与 AOT 发布，无阻断。若将来给测试加 `IsAotCompatible` 会立刻报 IL2026。
**方案**：暂不改；若统一到共享 `JsonSerializerContext`（P0-2 的 `ServerJsonContext` 已覆盖 `SummaryJson`），测试顺带复用即可。**验证**：`dotnet test server\ChatACP.WorkerServer.slnx` 全绿。

### P2-5 P/Invoke 面清点（desktop 37 处 / core 13 处）

**文件:行**：`Services\TerminalHost.cs:657-681`（9 处 `kernel32`）、`Services\HtmlClipboard.cs:51-69`（7 处）、`Services\RecycleBin.cs:11`、`Services\MotionPolicy.cs:59`、`Views\MainWindow.axaml.cs:72-87,444-445,5986`、`Services\ConPtyApi.cs:66-72`；`server\...\Acp\AgentSpawn.cs:646-698`（12 处）
**影响**：`DllImport` 在 AOT 下完全支持（`Marshal` 结构体封送也在支持范围）。`Marshal.GetDelegateForFunctionPointer<T>` 要求委托类型静态可达，`ConPtyApi` 的 `CreateFn`/`ResizeFn`/`CloseFn` 都是静态泛型实参，满足。
**方案**：可迁移到 `[LibraryImport]`（源生成，去掉运行时封送），属优化项，非 AOT 必需。**验证**：`Select-String artifacts\aot-desktop.log -Pattern 'IL3050|Marshal'` 应为空。

### P2-6 XAML 与编译绑定（已达标，仅需回归）

**文件:行**：13 个 `.axaml`（`App.axaml`、`MainWindow.axaml`、`CoaxControls.axaml`、`CoaxIcons.axaml`、`MainWindowStyles.axaml` + 8 个页面）；`desktop\Coax.Desktop\Coax.Desktop.csproj:8`（`AvaloniaUseCompiledBindingsByDefault=true`）；强转语法 `App.axaml:227,232,237,267`（`$parent[Window]`）、`SourceControlPanel.axaml:48,81,96`（`$parent[UserControl]`）
**影响**：实测 95 处 `x:DataType`、62 处 `$parent[...]`、**0 处** `x:CompileBindings="False"`，且无 `AvaloniaRuntimeXamlLoader` / `AvaloniaXamlLoader.Parse`（运行时编译）→ AOT 友好。`AvaloniaXamlLoader.Load`（`App.axaml.cs:15`、`MainWindow.axaml.cs:5515`、`VpnPanel.axaml.cs:10`）走生成代码路径。
**方案**：不需要改；验收时做一次全页签遍历确认绑定无静默失效。**验证**：`run.ps1 -Shot` 36 张截图与 IL 形态逐像素对照。

### P2-7 日志与诊断

**文件:行**：`desktop\Coax.Desktop\Program.cs:423-428`（`BuildAvaloniaApp()` 里 `.LogToTrace()`）
**影响**：无第三方日志包（全仓无 Serilog/NLog/Log4Net），`Trace` 在 AOT 下通过 `EventSource` 工作，无阻断。
**方案**：保持；不引入需要反射扫描调用方的日志库。**验证**：`--shot` 下 `err.txt` 为 0 字节即视为无未处理异常。

### P2-8 `dynamic` / `XmlSerializer` / `DataContractSerializer` / `BinaryFormatter`：全仓 0 命中

**文件:行**：不适用（扫描为 0）
**影响**：无。`System.Private.Xml.dll`（约 3.0 MiB）仅作传递依赖存在，AOT 裁剪会按可达性移除。
**方案**：无需处理；把这条写进审计结论，避免后续误加。**验证**：`Select-String -Path desktop\**\*.cs,server\**\*.cs -Pattern '\bdynamic\b|XmlSerializer|DataContractSerializer|BinaryFormatter'` 为空。

### P2-9 `Avalonia.BuildServices` / `Avalonia.Remote.Protocol`

**文件:行**：`desktop\Coax.Desktop\packages.lock.json`（传递依赖）
**影响**：构建期与 devtools 使用，不进入 AOT 运行期热路径；`Avalonia.BuildServices.dll` 无 trim/AOT 标记但不会被 ILC 编译进主程序集（未被引用）。
**方案**：无需处理；AOT 发布后如出现在输出目录可忽略或按 `ExcludeAssets` 收敛。**验证**：`Get-ChildItem artifacts\aot\Coax.Desktop -Filter 'Avalonia.BuildServices*'`。

---

## 6. 用户点名的高风险点 × 命中矩阵

| 扫描项 | 命中 | 位置 | 结论 |
|---|---|---|---|
| 反射 / `Activator` / `Assembly.Load` | `Activator`、`Assembly.Load*`、`Type.GetType`、`MakeGenericType` **0 命中**；`GetField/GetMethod/GetConstructor` 共 7 处 | `TerminalHostPtyConnection.cs:76-79`、`MainWindow.TermTuiProbe.cs:217,225`、`R3Scenario.cs:359-419` | P1-2 / P1-3 / P1-4 |
| `dynamic` | 0 | — | 无 |
| `System.Text.Json` 无源生成 | 19 处产品调用点 + 10 处测试 | 见 P0-2 表 | P0-2 |
| `XmlSerializer` / `DataContractSerializer` | 0（`System.Xml`/`XDocument` 亦 0） | — | 无 |
| 动态 `Regex` | 30 处 `RegexOptions.Compiled`（2 处运行期模式）；4 处运行期构造 | 见 P1-5 | P1-5 |
| Avalonia XAML 与编译绑定 | 13 个 `.axaml`，95 `x:DataType`，0 运行期 XAML 编译 | 见 P2-6 | 已达标 |
| `CommunityToolkit.Mvvm` 源生成 | 371 `[ObservableProperty]` + 229 `[RelayCommand]`，无 `Ioc`/`Messenger`/`Validator` | `ViewModels\*.cs` | P1-9 |
| http.sys 与 `McpHost` | `McpHost.cs` 17 处 + `HostToolBridge.cs` 11 处 `HttpListener`/`TcpListener` | 见 P1-8 | P1-8 |
| 进程启动与工作目录 | 150 处 `Process.Start`/`ProcessStartInfo` | 见 P2-2 | P2-2 |
| 单文件 / 裁剪 | 无 `PublishTrimmed` / `TrimMode` 配置；单文件分支在 `publish.ps1:55-59` | P0-1 / P1-10 / P2-3 | P0-1、P1-10 |
| 第三方日志 / 序列化 / JSON 包 | 无日志包；JSON 仅 STJ + `ZstdSharp` + `System.IO.Hashing` | §2 | 可用 |

---

## 7. 验收所需的四维对比测量口径（供后续 AOT 脚本实现，本文不实施）

| 维度 | 口径 | 采样命令 |
|---|---|---|
| 包体大小 | `artifacts\win-x64`（IL）vs `artifacts\win-x64-aot` 的目录总字节；（若做单文件）单 exe 字节 | `(Get-ChildItem <dir> -Recurse -File \| Measure-Object Length -Sum).Sum / 1MB` |
| 运行内存 | 冷启动后空闲 60 s 的 `PrivateWorkingSet64`；与打开 3 个终端 / 1 个会话后再空闲 60 s 两组 | `(Get-Process Coax.Desktop).PrivateMemorySize64`、`WorkingSet64`，各取 5 次中位数 |
| 启动时间 | 进程 start → 主窗口可见（`Process.Start` 时间戳到 `--shot` 首帧时间），5 次中位数 | `Measure-Command { pwsh -File run.ps1 -NoBuild -Wait }`（`-Wait` 返回即退出，需配合首帧日志） |
| 运行效率 | 固定脚本的同场景耗时：拼装 1 万条会话行、ANSI 清洗 10 MiB、终端 1 万行滚动、单实例转发 100 次 | 复用 `Coax.Spike` 场景 + 现有诊断计时输出，IL / AOT 各跑 3 次取中位数 |

四组数据必须用同一份 `TestSpace`、同一台机器、同一 `-Configuration Release`，并记录 commit hash。

---

## 8. 建议落地顺序（不在本次执行）

1. **阶段 0（不碰业务代码）**：P0-1 接线 + P0-3 发布矩阵 + P1-10 脚本分支；先让 `dotnet publish -p:PublishAot=true` 能产出包，收集全量告警基线。
2. **阶段 1（阻断项）**：P0-2 JSON 源生成（19 处）、P0-4 COM 开关；此阶段结束应达成「0 IL2026 / IL3050」。
3. **阶段 2（反射面）**：P1-2 `DynamicDependency`、P1-3/P1-4 改 `internal` 访问器、P1-5 `[GeneratedRegex]`。
4. **阶段 3（闭包收敛）**：P1-6 换成 `Avalonia.Win32`、P1-7 逐条核对 Skia 告警、P1-12 TFM 对齐。
5. **阶段 4（验收）**：P1-8 运行时实测、P2 全项回归、四维对比数据、GUI 冒烟（`run.ps1 -Shot` 36 张图逐像素对照）。

任何阶段若必须保留抑制项，本文档追加一条：`文件:行` / 告警编号 / 根因 / 为什么无法消除 / 运行时影响评估 / 复测命令。

---

## 9. 未验证清单（需 AOT 产物实测才能定论）

1. `HttpListener`（http.sys）在 NativeAOT 下是否完整可用（P1-8）。
2. `RegexOptions.Compiled` 在 ILC 产物里的实际行为（退化解释执行 / 抛 `NotSupportedException`）（P1-5）。
3. `Assembly.Location` 在 NativeAOT 下是返回空串还是抛异常（P1-1）；该分支实际为开发期死代码。
4. 移除 `BuiltInComInteropSupport` 后 Avalonia 拖放 / `IDataObject` 是否正常（P0-4）。
5. `Avalonia.Desktop` → `Avalonia.Win32` 替换后 `UsePlatformDetect()` 是否仍能解析 Skia 渲染模式（P1-6）。
6. `SkiaSharp` / `HarfBuzzSharp` 在 AOT 下产生的具体 IL 编号与成员（P1-7）。
7. AOT 产物体积、内存、启动时间、运行效率的实际数值（§7 口径）。

---

## 附录 A：本次审计使用的可复现命令

```powershell
# 1) 直接包清单
Select-String -Path desktop\**\*.csproj,server\**\*.csproj -Pattern '<PackageReference'

# 2) 反射 / 动态 / XML 序列化面
Select-String -Path desktop\**\*.cs,server\**\*.cs -Pattern 'Activator\.|Assembly\.Load|MakeGenericType|Type\.GetType|\bdynamic\b|XmlSerializer|DataContractSerializer|BinaryFormatter'
Select-String -Path desktop\**\*.cs,server\**\*.cs -Pattern 'GetMethod\(|GetField\(|GetConstructor\(|SetValue\(session'

# 3) System.Text.Json 反射式重载
Select-String -Path desktop\**\*.cs,server\**\*.cs -Pattern 'JsonSerializer\.'
Select-String -Path desktop\**\*.cs,server\**\*.cs -Pattern 'JsonSerializerContext|JsonSerializable|JsonSourceGenerationOptions'  # 期望 0

# 4) AOT 接线是否已存在
Select-String -Path desktop\**\*.cs,server\**\*.cs,desktop\**\*.csproj,server\**\*.csproj,desktop\**\*.props,server\**\*.props,*.ps1 `
  -Pattern 'PublishAot|IsAotCompatible|EnableTrimAnalyzer|EnableAotAnalyzer|TrimMode|RequiresUnreferencedCode|DynamicDependency|UnconditionalSuppressMessage'  # 期望 0

# 5) 程序集 trim/AOT 标记（字节扫描）
$pkg = "$env:USERPROFILE\.nuget\packages"
Get-ChildItem $pkg -Recurse -Filter *.dll |
  Where-Object { $_.FullName -match 'avalonia|skiasharp|harfbuzz|microcom|porta\.pty|xterm|zstdsharp|system\.io\.hashing|communitytoolkit\.mvvm|iciclecreek' } |
  ForEach-Object {
    $t = [System.Text.Encoding]::Latin1.GetString([System.IO.File]::ReadAllBytes($_.FullName))
    [pscustomobject]@{ Asm=$_.Name; Trim=$t.Contains('IsTrimmable'); Aot=$t.Contains('IsAotCompatible') }
  } | Sort-Object Asm -Unique | Format-Table -AutoSize

# 6) 包形态与闭包核对
Get-ChildItem artifacts\win-x64 -File | Where-Object { $_.Name -match 'X11|FreeDesktop|Avalonia.Native|Tmds' }
Get-Content artifacts\.publish-form-win-x64.txt

# 7) XAML 编译绑定覆盖率
$ax = Get-ChildItem desktop\Coax.Desktop -Recurse -Filter *.axaml
($ax | Select-String 'x:DataType' -AllMatches | ForEach-Object { $_.Matches.Count } | Measure-Object -Sum).Sum
($ax | Select-String '\$parent\[' -AllMatches | ForEach-Object { $_.Matches.Count } | Measure-Object -Sum).Sum
($ax | Select-String 'x:CompileBindings="False"' -AllMatches | ForEach-Object { $_.Matches.Count } | Measure-Object -Sum).Sum  # 期望 0
```
