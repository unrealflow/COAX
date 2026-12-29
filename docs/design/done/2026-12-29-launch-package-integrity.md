# 启动前发布物完整性校验（2026-12-29）

## 症状与根因

- `pwsh -File run.ps1 -Live` 启动后立刻以 `-532462766` 退出。
- 事件日志与 `%LOCALAPPDATA%\Coax\crashes\crash-20261229-111156-128836.json`：
  `Avalonia.Markup.Xaml.XamlLoadException: No precompiled XAML found for Coax.Desktop.App`。
- `artifacts\win-x64-stage\Coax.Desktop.dll` 与最终目录的 DLL 都是 10:37:56 的 6,344,192 字节版本：
  有 `!AvaloniaResources`（含 `/App.axaml`、`/Views/MainWindow.axaml`），但元数据里没有任何 `XamlClosure_*`
  嵌套类型；同一源码在 22:28 编出的开发 DLL（7,175,680 字节）有 26 个，可正常存活。
- 10:37 的发布在死机时没有写完后处理步骤；之后 MSBuild 增量判断和 `build.ps1` 的时间戳/stamp 跳过逻辑
  继续把这份半成品当作最新，`run.ps1` 只比较 exe/dll 时间戳，于是复制并启动坏 DLL。

## 改动

- 新增 `scripts\build\package-integrity.ps1`：共享源文件收集与 SHA256 指纹、`Test-CoaxCompiledXaml`、
  `Test-CoaxPackageStructure`、清单读写与 `Test-CoaxPackageIntegrity`、`Reset-CoaxDesktopRidCache`。
- `desktop\publish.ps1`：发布结束后检查必需文件（Desktop / AcpHost / SuperAgent / MockAgent 及运行时文件）
  与目录形态下 `Coax.Desktop.dll` 的 `XamlClosure_*`（要求覆盖 `Coax.Desktop.App` 和
  `Coax.Desktop.Views.MainWindow`）；在包根写 `.coax-package.json`（schema、runtime、源码指纹与参数、
  逐文件 size/SHA256）。失败打印 `PACKAGE-INVALID` 并退出 1，不写形态标记。
- `build.ps1`：指纹改由共享助手计算（额外覆盖 `scripts\build\*.ps1`）；只有 stamp 一致、产物齐全且
  stage 清单/逐文件哈希/结构/当前指纹全部通过才跳过。stage 无效或 `-Force` 时清理
  `desktop\Coax.Desktop\bin|obj\<cfg>\net10.0\win-x64` 后重编；发布后再独立校验一次，成功才写 stamp。
  移除了人为对齐 exe 时间戳的做法。
- `run.ps1`：包模式按清单校验 stage 与最终目录（文件哈希、无清单外文件、结构、编译 XAML、按清单参数重算
  当前源码指纹）；stage 无效或源码过期时调用 `build.ps1`，最终目录无效或清单哈希与 stage 不一致时解锁并复制，
  复制后再校验。`-NoBuild` 仍校验最终目录，失败以 `LAUNCH-INVALID` 退出 2，不启动；`-NoStage` 直发也带指纹。

## 实测（2026-12-29）

| 项目 | 结果 |
|---|---|
| 坏 DLL（`.tmp\broken-xaml-20261229\Coax.Desktop.dll`） | 报缺少 `Coax.Desktop.App`、`Coax.Desktop.Views.MainWindow` 的编译 XAML |
| 好开发 DLL | 通过 XAML 检查 |
| 临时包正常清单 | `Ok/Structural/Manifest/Fresh` 全 True；改 `ExpectedFingerprint` 报源码指纹不符 |
| 临时包被篡改 `Coax.Desktop.deps.json` | 报文件大小不符（并触发哈希校验失败） |
| 临时包换成坏 DLL | 报结构失败与清单文件大小/哈希不符 |
| `run.ps1 -Live -NoBuild`（修复前坏包） | 输出 `LAUNCH-INVALID`，退出码 2，未启动 |
| 首次 `run.ps1 -Live` | 识别 `STAGE-INVALID` → `CLEAN-REBUILD reason=stage-invalid` → 删除 RID 缓存 → 发布 273 文件、128.4 MiB、0 PDB → `STAGE-VALID` → `STAGE-COPY` → `LAUNCH-VALID` → `STARTED` |
| 首次启动进程 | 7 秒后存活，崩溃目录未新增 JSON；stage 与最终 DLL SHA256 一致（`E2D17BBF…32E8`，7,174,656 字节） |
| 校验通过后的 `run.ps1 -Live -NoBuild` | `LAUNCH-VALID` → `STARTED pid=20844`，6 秒后存活、无新崩溃 |
| `run.ps1 -Dev -NoBuild` | mock 开发产物启动，5 秒后存活 |
| 修改脚本文档后再次 `run.ps1 -Live` | 报 `STAGE-INVALID 源码已变化` → 增量重编（无 `CLEAN-REBUILD`）→ 新指纹 `7759e68af0bb` → 复制并启动，7 秒后存活、无新崩溃 |
| 最后再次 `build.ps1` | `SKIP unchanged ... stamp=7759e68af0bb`，`PACKAGE-OK files=273 ... validated` |

验证用实例已停止；当前 stage 与最终目录均为源码指纹 `7759e68af0bb` 的有效包。
