# 文件浏览器「复制路径」失效收口（2026-12-15）

## 缺陷

用户记录：「文件游览器的目录中右键文件复制路径似乎无效」。
`ac0f6eb` 已把文件树 `RequestClipboardText` 接到 `UiDefaults.CopyPaste`，但接线是
`_ = SetTextAsync(text)` 的一次性 fire-and-forget：

- 失败没有任何可见反馈（menu 点了、剪贴板没变）；
- Windows 的 `OpenClipboard` 被其它进程占用的瞬时失败（`CLIPBRD_E_CANT_OPEN`）没有重试；
- 窗口未挂载时 `SetTextAsync` 静默 return，同样无提示。

本机复核时系统剪贴板正处于这个状态：`Get-Clipboard` / `Set-Clipboard` 在进程外连续失败
（`Requested Clipboard operation did not succeed.`），与用户「似乎无效」的观感同源。

## 改动

- `Services/Ui/IClipboardService.cs`：新增 `Task<bool> TrySetTextAsync(string)`。
- `Services/Ui/AvaloniaClipboardService.cs`：实现带结果的上写——窗口 / 剪贴板不可用时返回
  false；`CLIPBRD_E_CANT_OPEN` 按 6 拍 × 120 ms 重试，全部失败才返回 false。
- `Services/Ui/InMemoryClipboardService.cs`：测试实现返回 true。
- `ViewModels/FileTreeViewModel.cs`：`CopyPathOf` 走 `Path.GetFullPath`，复制绝对路径
  （Windows 反斜杠；非法路径字符退回枚举原串）。
- `ViewModels/MainWindowViewModel.Probes.cs`：`WireFileTree` 的复制族改走
  `CopyFileTreeTextAsync`；成功 toast「已复制路径」，失败 toast
  「复制路径失败：剪贴板被其它程序占用或不可用，请重试」+ Inspector 日志。
  相对路径共用同一事件，行为不变。

## 取证（2026-12-15）

```pwsh
pwsh -File scripts/agent/probe.ps1 shot ui-surface -Full -Dir artifacts\probe\ui-copy-path
```

`probe.json` total=23 passed=23 failed=0；`71-ui.probe.txt`：

```
[UI] right-click target=file:D:\SDK\COAX menuItems=8 clicked=True ok=True
[UI] copy-path root expected='D:\SDK\COAX\.gitattributes' clip='D:\SDK\COAX\.gitattributes' ok=True
[UI] copy-path nested expected='D:\SDK\COAX\.git\COMMIT_EDITMSG' clip='D:\SDK\COAX\.git\COMMIT_EDITMSG' ok=True
[UI] copy-path feedback row='D:\SDK\COAX\.git\COMMIT_EDITMSG' toast=True ok=True
```

- 探针用 `InMemoryClipboardService` 替换 `UiDefaults.CopyPaste`，验证「右键菜单 → 事件 →
  绝对路径写入」整条链路；根级文件与子目录文件走同一处理器，结果一致。
- 失败提示用 `ProbeFailingClipboard`（`TrySetTextAsync` 恒 false）触发，断言 toast 出现。
- 本会话 OS 剪贴板被系统级占用（进程外 `Get-Clipboard` 也失败），因此探针不依赖真实
  OS 剪贴板；生产实现仍是 `AvaloniaClipboardService` 的真写 + 重试。
- 构建：`pwsh -File build.ps1 -Dev -Fast` 通过（0 warning / 0 error）。

## 遗留

- 文件查看器页签菜单的「复制路径 / 相对路径 / 文件名」仍是一次性
  `_clipboard.SetTextAsync`，无失败反馈；本项约束为不动其它菜单项，未改。
