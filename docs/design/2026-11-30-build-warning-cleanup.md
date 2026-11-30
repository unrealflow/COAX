# build.ps1 构建告警清零（2026-11-30）

## 结论

`build.ps1 -Dev -Force` 与 server 方案重建均为 0 warning / 0 error；server 测试 384 passed。
本次没有新增任何 `NoWarn` / `SuppressMessage` 抑制，全部按根因修掉。

## 处理分类

| 告警 | 位置 | 处理 |
|---|---|---|
| CS0414 `_ownsHttp` 赋值不用 | `Core/Bridge/HostBridgeClient.cs` | 类没有 `Dispose`，字段是死状态，删字段与两处赋值 |
| CS8604 事件 `add/remove` 的 `value` 可空 | `Core/Config/AgentsConfig.cs` | 访问器内 `value is not null` 收窄，空订阅按 field-like 事件语义忽略 |
| CS0108 `WorkerUiEntry.Sessions` 隐藏基类同名字段 | `Core/Model/WorkersModel.cs` | 加 `new` 并注释「基类可空、快照条目始终有实例」 |
| CS8602 `value` 可空解引用 | `Core/Workers/ToolDetailSections.cs` | 末尾分支前补 `value is null` 返回 null |
| CS0169 `WorkerService._idCounter` | `Core/Workers/WorkerService.cs` | 删除未使用字段 |
| CS8669 生成文件缺 nullable 上下文 | `Core/Workers/WorkerService.Run.G.cs` | 该文件是手写移植、按 `*.G.cs` 被当作生成代码；文件头补 `#nullable enable` |
| CS8604 `RunHost(…, input)` 可空 | `Core/Workflow/WorkflowEngine.cs` | 传 `input ?? ""`（同段 argsMap 已是这个语义） |
| CS8603/CS8604 委托返回与懒初始化 | `WorkspaceRuntime.cs`、`SessionRuntime.cs` | `McpServersForRole(role) ?? []`；懒工厂里 `LocalId!`（构造后才赋值，首次触达时已就绪） |
| CS8602 `_byId` 可空 | `WciIndex.Modules.cs` | 与同文件既有写法一致，加 `!` |
| CS0414 `_storeDirty` / CS0649 `Slot.AutoContinues` | `WciIndex.Modules.cs`、`WorkerPool.cs` | 均为无人读取的死状态，删除字段与赋值 |
| CS8601/CS8602/CS8604/CS8625 会话投影与模型切换 | `MainWindowViewModel.cs` | 空会话 id 兜底 `""`；ticker 改 `?.Stop()`；模型名先落 `Name ?? ModelId` 局部变量；`LoadIntoAgentAsync` 的 title 改可空并 `?? ""` |
| CS8604 `Json.StrOf/BoolOf(JsonObject? …)` | `Coax.Acp/GrokModels.cs` | 四个 `*Of` 辅助函数参数改可空、入参为 null 返回 null；消除调用点警告 |
| CS0618 `Bitmap.Save(string, int?)` | `MainWindow.axaml.cs` ×4、`MainWindow.SourceControlProbe.cs` | 换 Avalonia 12 的 `Save(path, PngBitmapEncoderOptions.Default)` |
| CS0618 / AVLN5001 `TextBox.Watermark` | `MainWindow.axaml.cs`、`FileTreePanel.axaml` | 改 `PlaceholderText` |
| CS8625 探针 `Run(..., null)` | `MainWindow.axaml.cs` | 本地函数 `path` 参数改 `string?`（`ConfirmPolicy.Explain` 本就接受可空） |
| CS8602 `b.Text` 可空 | `MainWindow.axaml.cs` | `b.Text?.Contains(...) == true` |
| CS4014 未 await 的 ConPTY 写入 | `Coax.Spike` 四个场景 ×12 | 全部补 `await`，与其余场景写法一致 |
| xUnit1031 阻塞 `.Result/.GetAwaiter().GetResult()` | `ChatACP.WorkerServer.Tests` 10 处 | 测试方法改 `async Task` 并 `await` |
| xUnit2013 / xUnit2029 断言形式 | 同上 | `Assert.Single` / `Assert.Empty` / `Assert.DoesNotContain` |
| CS0067 夹具事件永不触发 | `WorkflowTestFakes.cs` | 显式空访问器 `{ add { } remove { } }` |
| CS0649 夹具回调字段 | `WorkflowTestFakes.cs` | 字段改 `{ get; set; }` 属性 |

## 验证

```
pwsh -File build.ps1 -Dev -Force        -> Build succeeded. 0 Warning(s) 0 Error(s)
dotnet build server\...\slnx -c Release -> 0 Warning(s) 0 Error(s)
dotnet build desktop\Coax.Spike -c Release -> 0 Warning(s) 0 Error(s)
dotnet test server\ChatACP.WorkerServer.Tests -c Release --no-build
    -> Passed! Failed: 0, Passed: 384, Total: 384
```

已记录的 `CasConflict_ExternalWriter_RetriesAndLands` 时序抖动本轮未复现；与本次改动无关。
