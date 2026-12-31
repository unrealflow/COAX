状态：已完成（2026-12-31 归档，Windows 实跑待补验）

# Coax.MailService 切 NativeAOT 与多程序共享运行时调研

## 1. 结论

- MailKit 5.2.0 / MimeKit.Core 5.2.0 支持 NativeAOT，无需更换邮件框架。
- `Coax.MailService` 改为 NativeAOT 发布的唯一阻塞是 9 处 `JsonArray.Add<T>(T)` 泛型调用触发的
  IL2026 / IL3050（`System.Text.Json.Nodes.JsonArray` 的泛型 `Add<T>` 带
  `RequiresUnreferencedCode` / `RequiresDynamicCode`）。改为非泛型 `Add(JsonNode?)` 重载后 0 error、0 IL 告警。
- linux-x64 实测：AOT 单文件 10,636,000 B（约 10.1 MiB），对比原 IL 单文件压缩 41,242,432 B（约 39.3 MiB）、
  IL 单文件不压缩 80,462,008 B（约 76.7 MiB）。
- NativeAOT 下各 exe 均内嵌一份自己的运行时，**不存在官方可共享运行时的部署形态**（见 §5）。

## 2. 改动

- `desktop/Coax.MailService/MailTools.cs`：8 处 `JsonArray.Add(...)` 显式转为 `(JsonNode)`，
  走非泛型 `Add(JsonNode?)` 重载（165、197、279、326、379、432、459、529 行）。
- `desktop/Coax.MailService/McpStdioServer.cs`：1 处（第 160 行）同上。
- `desktop/publish-aot.ps1`：邮箱服务发布段改为与 AcpHost / AgentHost 相同的 NativeAOT 参数
  （`PublishAot=true`、`TrimMode=full`、`PublishSingleFile=false`、独立 `NuGetLockFilePath` 等），
  产物按目录合并到主包根目录；头部说明与段注释同步。
- `desktop/build-aot.ps1`、`desktop/publish.ps1`：更新关于邮箱服务发布形态的过时注释。
- `docs/design/done/2026-12-29-mail-service-packaging.md`：标注形态变化，指向本文。

## 3. 本机实测（linux-x64，dotnet 11.0.101）

发布命令（与 `publish-aot.ps1` 同参数）：

```
dotnet publish desktop/Coax.MailService/Coax.MailService.csproj -c Release -r linux-x64 \
  --self-contained true -p:PublishAot=true -p:PublishTrimmed=true -p:TrimMode=full \
  -p:JsonSerializerIsReflectionEnabledByDefault=false -p:EnableTrimAnalyzer=true \
  -p:EnableAotAnalyzer=true -p:DebugType=none -p:StripSymbols=true \
  -p:GenerateDocumentationFile=false -o /tmp/mail-aot
```

| 项 | 结果 |
|---|---|
| 编译 | 退出码 0，0 error、0 warning（无 IL2026 / IL3050） |
| 产物 | 单个可执行文件 `Coax.MailService`，10,636,000 B（约 10.1 MiB） |
| `--selftest` | 6 PASS / 4 FAIL（`migrate-ok`、`jsonc-no-secret`、`jsonc-no-credential-keys`、`secrets-file` 都因 Linux 无 Windows DPAPI 失败，属平台差异，不是 AOT 回归） |
| stdio MCP `initialize` / `tools/list` | 正常，19 个 `mail_*` 工具全部列出 |
| `mail_status` | 正常返回结构化状态 |
| 本地假 IMAP 服务器 + `mail_test` / `mail_read` / `mail_poll` | `mail_test` 返回 `connected; 1 messages in INBOX`；`mail_read` 经 MimeKit 解析出 `subject=hello-aot`、正文与附件为空；`mail_poll` 正常 |
| 对照：其他 exe 的同一套 linux-x64 AOT 参数 | `Coax.AcpHost` 7,779,616 B；`Coax.AgentHost` 16,243,520 B + `libSkiaSharp.so` 11,170,296 B；`Coax.MockAgent` 6,529,888 B（均 0 IL 告警） |

未验证：Windows（win-x64）上的 `publish-aot.ps1` 整链与 `--selftest` 10/10；本机无 pwsh / Windows 运行环境。

## 4. 为什么仍保留 IL 单文件给 `publish.ps1`（2026-12-31 后续：已改为目录形态，见 `2026-12-31-two-package-paths-unified.md`）

`desktop/publish.ps1` 是 IL 基线链路，桌面与伴随 exe 都是多文件 IL 共享主包 BCL；邮箱服务在该链路保持
自包含单文件 + 压缩即可。`publish-aot.ps1` 的包（`run-aot.ps1` 消费）现在邮箱服务也是原生 AOT exe。

## 5. 多程序共享运行时调研

- NativeAOT 没有可部署的共享运行时 / 共享框架：`dotnet/runtime#75964`（Share GC.dll for NativeAOT
  executables）官方回复「shipped bits 不支持」，2026-05-28 仍有官方评论在讨论该方向（milestone 为
  Future）；`dotnet/runtime#53834`（多个 exe 作为一组 self-contained 部署）官方答复「不支持，最接近的
  是发布多个框架依赖应用并设置 `DOTNET_ROOT`」；`dotnet/runtime#128553`（NativeAOT fat executable
  shims）仍为 open PR。
- 结论：在当前 .NET 11 上，「多个 NativeAOT exe 共享同一份运行时」没有受支持形态。体积优化只能落到
  减少 exe 数量或改用框架依赖 IL（需目标机安装 .NET 运行时或随包放 `DOTNET_ROOT` 共享框架目录）。
