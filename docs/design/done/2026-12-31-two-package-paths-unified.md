状态：已完成（2026-12-31 归档，本机 linux-x64 实测；Windows win-x64 整链待补验）

# 两条发布路径统一：IL 目录共享运行时 + AOT 全部目录形态

## 1. 背景与约束

用户定下的两条发布约束：

1. IL 路径统一使用 IL、`PublishSingleFile=false`、self-contained，并要求各 exe 复用同一份运行时文件；
2. AOT 路径统一全部使用 NativeAOT、`PublishSingleFile=false`、self-contained；
3. 经 GitHub CLI 推送，rebase 保持线性历史。

改动前：IL 链路（`desktop/publish.ps1`）主包与 MockAgent / AcpHost / AgentHost 已是目录形态并递归合并进主包，
但邮箱服务仍是 `PublishSingleFile=true` + `EnableCompressionInSingleFile=true`（独占一份运行时）；
AOT 链路（`desktop/publish-aot.ps1`）里 Desktop / MockAgent / Spike 的 `dotnet publish` 参数没有显式
`-p:PublishSingleFile=false`，邮箱服务合并只遍历根层文件。

## 2. 改动

| 文件 | 改动 |
|---|---|
| `desktop/publish.ps1` | 删除 `-SingleFile`、`-Compress` 开关与单文件分支；主包发布固定带 `-p:PublishSingleFile=false`；邮箱服务改目录形态发布（`-p:PublishSingleFile=false`）并像 MockAgent / AcpHost / AgentHost 一样递归合并进主包根目录（同名文件跳过）；`--selftest` 临时目录改用 GUID 唯一路径并在结束后清理；`FORM` 固定输出 `folder`；结构/清单校验不再传 `-SingleFile` |
| `desktop/publish-aot.ps1` | Desktop / MockAgent / Spike 三个发布命令补 `-p:PublishSingleFile=false`；邮箱服务合并改递归并跳过已存在文件；邮箱服务自检临时目录改 GUID 唯一路径；头注释产物说明同步 |
| `scripts/build/package-integrity.ps1` | 删除 `Get-CoaxBuildFingerprint` / `Test-CoaxPackageStructure` / `Test-CoaxPackageIntegrity` 的 `-SingleFile`、`-Compress` 参数与单文件分支（结构校验恒查 `Coax.Desktop.exe/.dll/.deps.json/.runtimeconfig.json` 与编译 XAML）；`-RequireMailService` 从只查 `Coax.MailService.exe` 扩为四件：`Coax.MailService.exe` / `Coax.MailService.dll` / `Coax.MailService.deps.json` / `Coax.MailService.runtimeconfig.json` |
| `build.ps1` | 删除 `-SingleFile`、`-Compress` 参数、指纹字段与透传；变体名固定 `pkg-$Configuration-folder-il-stage`；`PUBLISH` 日志改 `(folder il)` |
| `run.ps1` | `-NoStage` 指纹构造去掉 `singleFile` / `compress` 字段与参数 |
| `README.md` | 删除 `-SingleFile` / `-Compress` 用法与单文件形态说明；写明 IL 路径目录形态共享运行时、AOT 路径统一 NativeAOT 目录形态 |

## 3. 实测（本机 linux-x64，dotnet 11.0.101）

| 项 | 结果 |
|---|---|
| PowerShell 语法解析（`build.ps1`、`run.ps1`、`desktop/publish.ps1`、`desktop/publish-aot.ps1`、`scripts/build/package-integrity.ps1`、`desktop/build-aot.ps1`、`desktop/run-aot.ps1`、`scripts/agent/probe.ps1`） | 全部 `SYNTAX-OK`（pwsh 7.5.13） |
| IL 目录形态发布 `Coax.MailService`（`-p:PublishSingleFile=false`） | 203 个文件 / 87,164,915 B；其中 196 个与 `Coax.AcpHost` 目录同名（共享运行时文件，合并时被跳过），新增 7 个：`Coax.MailService`、`Coax.MailService.dll`、`Coax.MailService.deps.json`、`Coax.MailService.runtimeconfig.json`、`MailKit.dll`、`MimeKit.Core.dll`、`System.Security.Cryptography.ProtectedData.dll` |
| IL 共享运行时的 `Coax.MailService --selftest`（与 AcpHost 目录合并后的目录里跑） | `PASS` 6 项（version-negotiate / tools-list / tools-contain-read-write / plaintext-before-migrate / decrypt-roundtrip / masked-listing），4 项因 Linux 无 Windows DPAPI 失败（平台差异） |
| AOT 目录形态发布 `Coax.MailService`（`-p:PublishAot=true -p:PublishSingleFile=false`，其余与 `publish-aot.ps1` 同参） | 输出目录仅 `Coax.MailService` 单个文件，10,636,000 B（10.1 MiB） |
| `Test-CoaxPackageStructure -RequireMailService` | 四件齐全时通过；删掉 `Coax.MailService.dll` 与 `Coax.MailService.deps.json` 后报 `必需文件缺失：Coax.MailService.dll;必需文件缺失：Coax.MailService.deps.json` |

未验证：Windows win-x64 上 `build.ps1` / `run.ps1` / `publish-aot.ps1` 整链（本机无 Windows 运行环境）；
`publish.ps1` 的 `--selftest` 在本机 Linux 下 DPAPI 相关 4 项失败，Windows 侧应 10/10。
