状态：已完成（2026-12-29 归档）；2026-12-31 跟进：`publish-aot.ps1` 的邮箱服务已改 NativeAOT 原生发布，见 `docs/design/done/2026-12-31-mail-service-nativeaot.md`；同日两条发布路径统一为目录形态、SingleFile 关闭、self-contained（IL 共享主包运行时），本文中的「自包含单文件 + 压缩」已被取代，见 `docs/design/done/2026-12-31-two-package-paths-unified.md`

# 发布链路带上邮箱服务：run.ps1 / run-aot.ps1 一并产出 Coax.MailService.exe

## 1. 问题

邮箱读写全在独立的 `Coax.MailService` 进程里（桌面不做进程内回退），`MailServiceClient` 只按
「桌面 exe 同目录」或开发布局 `..\..\..\..\Coax.MailService\bin\<cfg>\net10.0` 解析。

`build.ps1 -Dev` 会编这个子进程，但两条发布链路都没有它：

- `desktop\publish.ps1`（`run.ps1` 默认消费的 IL 包）只合并 MockAgent / AcpHost / SuperAgent；
- `desktop\publish-aot.ps1`（`run-aot.ps1` 消费的 AOT 包）同样只有三个伴随 exe。

结果是默认 `run.ps1` / `run-aot.ps1` 启动后，桌面包目录里找不到 `Coax.MailService.exe`，邮箱面板整页不可用。

## 2. 改动

- `desktop\publish.ps1` / `desktop\publish-aot.ps1`：都增加邮箱服务发布并合并到包根目录。
  形态为**自包含单文件 + 压缩**（约 36.8 MiB），发布后当场跑 `--selftest`（10 项，不联网），
  失败即判坏包。选择 IL 而非 NativeAOT：MailKit 未做 AOT 校验，且 `desktop\Directory.Build.props`
  开了 `EnableAotAnalyzer` + `TreatWarningsAsErrors`，trim 告警会直接把发布判失败。
- `scripts\build\package-integrity.ps1`：`Test-CoaxPackageStructure` / `Test-CoaxPackageIntegrity`
  新增 `-RequireMailService`，缺 `Coax.MailService.exe` 或文件为空即判包无效。
- `build.ps1`：stage 预检与发布后复核都要求邮箱服务；包模式额外打印 `OUT ...\Coax.MailService.exe`。
- `run.ps1`：`Test-PackageDir` 要求邮箱服务（缺了会触发重编 / 从 stage 复制）；
  `-Dev` 模式把 `desktop\Coax.MailService\bin\<cfg>\net10.0\Coax.MailService.exe` 纳入
  「缺了要编」与时间基线（影子 `-OutDir` 不参与）。
- `desktop\build-aot.ps1`：`$required` / stage 必需件 / 清理进程名单都加入 `Coax.MailService`。
- `desktop\run-aot.ps1`：缺邮箱服务时先触发重发，重发后仍缺即 `MISSING-MAILSERVICE` 退出 2。

## 3. 取证

| 项 | 结果 |
|---|---|
| `build.ps1`（IL 包） | `SIZE 165.3 MiB / 275 files / PDB 0`（加邮箱服务前 128.5 MiB），`PACKAGE-OK`，`MAILSERVICE-MERGE added=1` |
| 邮箱服务自检 | `SELFTEST PASS`（version-negotiate / tools-list / 读写工具 / 明文迁移 / jsonc 无密钥 / DPAPI 加解密 / 掩码列举，共 10 项） |
| `publish-aot.ps1 -SkipSpike` | `SIZE 127.7 MiB / 17 files / PDB 0`，包里 `Coax.MailService.exe` 38,567,601 B |
| stage 完整性 | `ok=True structural=True manifest=True fresh=True`，清单含 1 条 MailService |
| 旧启动目录（无邮箱服务） | `ok=False`：`必需文件缺失：Coax.MailService.exe` |
| `run.ps1 -NoBuild` 端到端 | 启动目录 275 文件 `LAUNCH-VALID`，桌面从包目录拉起 `Coax.MailService.exe` 子进程（pid 82000，路径 `artifacts\win-x64\Coax.MailService.exe`） |

## 4. 观察与边界

- `publish-aot.ps1` 不带 `-SkipSpike` 时在 Spike 发布阶段被 `Coax.Spike\R3Scenario.cs` 的
  IL2075（反射取非公开成员）拦下，这是既有代码与既有分析器配置，和邮箱服务无关；
  `run-aot.ps1` 本身恒以 `-SkipSpike` 调用，不受影响。
- 探针影子目录（`artifacts\probe\bin`、`-Dev -OutDir`）不额外复制邮箱服务，仍是既有行为。
- 包体上限未改：IL 默认 200 MiB（现 165.3），AOT 默认 160 MiB（现 127.7）。
