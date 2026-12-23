# RenderDoc / GPU 性能取证脚本

本目录收纳 COAX 桌面端渲染与 GPU 性能取证用的脚本（离线解析、抓帧、PerfProbe 复测、进程采样、像素差对比）。
产物 / 工作目录与仓库根均由脚本位置推导（本目录为 `scripts/renderdoc`，沿 `Split-Path $PSScriptRoot -Parent` 到 `scripts` 再上一层即仓库根）；RenderDoc 安装默认路径为 `D:\SDK\renderdoc\x64\Release\`，可用 `-RenderDocCmd` 覆盖；下文示例中的盘符与路径按本机环境替换。

## 依赖

- **RenderDoc v1.48**：`renderdoccmd.exe` 用于启动注入与抓帧，`qrenderdoc.exe --python` 用于离线解析 `.rdc`。
  默认安装在 `D:\SDK\renderdoc\x64\Release\`，可用 `run-capture.ps1 -RenderDocCmd` 指定其他路径。
- **Python 3**：`rdc_*.py` 运行在 qrenderdoc 的 Python 环境；`show_*.py` / `compare_caps.py` / `summarize_perf.py` 使用系统 Python 3。
- **Pillow**：仅 `pngdiff.py` 需要（`pip install pillow`）。

## qrenderdoc `--python` 的坑

- 脚本必须在最后调用 `os._exit(0)`：只让脚本自然结束，qrenderdoc 可能不会退出或卡在清理阶段。
  本目录的 `rdc_summarize.py` / `rdc_passes.py` / `rdc_rt_stats.py` / `rdc_counters.py` / `rdc_last_rt.py` 全部通过 `finish()` /
  末行 `os._exit(0)` 结束；新增脚本请沿用这一约定。
- RenderDoc 的 GPU 计时计数器的 `CounterValue` 必须读 `.d`（double），不要读 `.u64` 或 `.f`；
  `rdc_counters.py` 里 `EventGPUDuration` 已按 `r.value.d` 读取。
- 离线解析需要实际回放抓帧，最好用桌面会话运行；qrenderdoc 会读取环境变量里的输入与输出路径。

## 离线解析（qrenderdoc --python）

| 脚本 | 作用 | 输入 / 输出环境变量 |
|---|---|---|
| `rdc_summarize.py` | 帧统计、draw 列表、pass 分组、纹理 / buffer 估算、debug 消息 | 读 `COAX_RDC_PATH`；写 `COAX_RDC_REPORT`（默认 `%TEMP%\coax-renderdoc\rdc-summary.json`） |
| `rdc_passes.py` | 按 RT / depth 资源 ID 聚合 pass（同名离屏目标按 ID 区分），附 SRV、视口、三角形数与 shader 数 | 读 `COAX_RDC_PATH`；写 `COAX_RDC_REPORT`（默认 `...\rdc-passes.json`） |
| `rdc_rt_stats.py` | 离屏阴影层 / `ConvolveGaussian` 目标的像素 alpha / RGB 统计 | 读 `COAX_RDC_PATH`；写 `COAX_RDC_REPORT`（默认 `...\rdc-rt-stats.json`） |
| `rdc_counters.py` | `EventGPUDuration` 计数器耗时排行（读 `.d`） | 读 `COAX_RDC_PATH`；写 `COAX_RDC_REPORT`（默认 `...\rdc-counters.json`） |
| `rdc_last_rt.py` | 导出最后一帧 draw 的输出 RT 原始像素（`.raw`）+ 元数据（`.json`） | 读 `COAX_RDC_PATH` 与 `COAX_RDC_OUT`（输出前缀，默认 `...\last-rt`） |

`COAX_RDC_PATH` 未设置时默认指向 `artifacts/renderdoc/coax-gpu-newchat.rdc`（`rdc_counters.py` 为 `coax-gpu-frame6.rdc`）。
`COAX_RDC_OUT_DIR` 可覆盖默认的 `%TEMP%\coax-renderdoc` 报告目录。

示例：

```powershell
cd D:\SDK\COAX
$env:COAX_RDC_PATH = 'D:\SDK\COAX\artifacts\renderdoc\coax-gpu-base2.rdc'
$env:COAX_RDC_REPORT = "$env:TEMP\coax-renderdoc\rdc-summary.json"
& 'D:\SDK\renderdoc\x64\Release\qrenderdoc.exe' --python scripts\renderdoc\rdc_summarize.py
python scripts\renderdoc\show_summary.py
```

## 报告查看

| 脚本 | 用法 |
|---|---|
| `show_summary.py` | `python show_summary.py [summary.json]`（默认 `COAX_RDC_REPORT` 或 `%TEMP%\coax-renderdoc\rdc-summary.json`） |
| `show_passes.py` | `python show_passes.py [passes.json]`（默认 `...\rdc-passes.json`） |
| `show_counters.py` | `python show_counters.py [counters.json] [topN]`（默认 `...\rdc-counters.json`） |
| `compare_caps.py` | `python compare_caps.py [目录] [label1,label2,...]`；读取目录下 `rdc-<label>-summary.json` 与 `rdc-<label>-passes.json`，缺省目录 `%TEMP%\coax-renderdoc`、标签 `base,noblur,noart` |

## 抓帧（run-capture.ps1）

`RenderDocCapture` 只绑定已注入进程的 `renderdoc.dll`（用 `GetModuleHandleW("renderdoc.dll")` 读取 API，不自行 `LoadLibrary`），
因此进程必须由 `renderdoccmd capture -w <exe>` 或等价 shim 启动；同时设置 `COAX_RENDERDOC_DIR` 指向触发目录。

```powershell
pwsh -File scripts\renderdoc\run-capture.ps1 -Label newchat
pwsh -File scripts\renderdoc\run-capture.ps1 -Label base2 -Render software -AtSec 8 -Trigger 'multi 3'
```

- 参数：`-Label`（必填）、`-RenderDocCmd`、`-BinDir`（默认 `artifacts\probe\bin`）、`-OutDir`（默认 `artifacts\renderdoc`）、
  `-WorkDir`（默认 `%TEMP%\coax-renderdoc\rdc-<Label>`）、`-HomeDir`（隔离 `CHATACP_HOME` 种子，默认
  `artifacts\verify\dev2-merge\perf-scenes\home`）、`-FixtureCwd`（默认 `.tmp\perf-fixture`）、`-Render`（默认 `angle`）、
  `-Compose`（默认 `redirection`）、`-EnvSpec`（`KEY=VALUE;...` 追加 / 覆盖环境变量）、`-Trigger`、`-AtSec`、`-ExitAfter`。
- 流程：复制 `HomeDir` 到工作目录 `home` → 设置 `COAX_RENDERDOC_DIR` / `CHATACP_HOME` / `COAX_RENDER` / `COAX_COMPOSE` →
  `renderdoccmd capture -d <repo> -c <prefix> -w <exe> --mock --cwd <fixture> --autorun "列出当前目录文件" --exit-after N` →
  等 `AtSec` 后写 `trigger` 文件 → 等待退出 → 把生成的 `.rdc` 拷回 `artifacts\renderdoc\coax-gpu-<Label>.rdc` 并打印 `status.txt`。

### trigger 文件协议

触发器每拍轮询 `COAX_RENDERDOC_DIR` 下的 `trigger` 文件；发现后先重命名为 `trigger.processing`，读取成功再删除，
因此写入请用原子方式（脚本用 `Set-Content -NoNewline` 一次写完）。内容规则（首尾空白会 trim，大小写不敏感）：

| 内容 | 行为 |
|---|---|
| 空 / `1` / `trigger` | 单帧捕获（`TriggerCapture`），状态标签 `trigger` |
| `multi N` | 连续捕获 N 帧（1..60 夹紧；API 低于 1.0.1 时退回单帧），状态标签 `multi N` |
| `start` | 开始手动帧捕获（`StartFrameCapture`）；已在捕获中时写 `ignored start` |
| `end` | 结束手动帧捕获（`EndFrameCapture`）；未处于 start 状态时不动作 |
| `discard` | 丢弃进行中的手动帧捕获（`DiscardFrameCapture`，需要 RenderDoc 1.4.0+ 且处于 start 状态） |
| 其他 | 写 `status.txt: error unknown command <cmd>` |

`status.txt` 记录 `unattached` / `getapi-failed` / `trigger <label> at=<time> captures=<n>` / `saved <path> at=<time>` 等行。

## 性能复测与采样

| 脚本 | 作用 |
|---|---|
| `run-perf.ps1` | 用 `COAX_PROBE_PERF=1 COAX_PROBE_FAST=0` 跑一次 `72-perf-scenes` PerfProbe；参数 `-Label`（必填）、`-Render`、`-EnvSpec`、`-TimeoutSec`、`-BinDir`、`-OutRoot`、`-HomeDir`、`-FixtureCwd`、`-SampleScript`；输出 `scene=` / `.extra` / `.diag` / `.steps` 行与 `sample.csv` 汇总 |
| `sample-proc.ps1` | 500 ms 采样 Coax.Desktop 的 CPU、WS、Private、线程数、GPU 3D / 总利用率、专用 / 共享 / 提交显存（GPU 计数器来自 CIM `Win32_PerfFormattedData_GPUPerformanceCounters_*`）；参数 `-Name`、`-Seconds`、`-Out`、`-StopWhenExited` |
| `summarize_perf.py` | `python summarize_perf.py --root <目录>` 扫描子目录的 `72-perf-scenes.txt`，汇总各场景 `actMs / paintMs / f50 / f95 / fmax / gt40 / gt100 / gc2 / allocMB / gcpauseMs`；`--dirs` 指定顺序，`--scenes` 指定场景 |
| `pngdiff.py` | `python pngdiff.py <a.png> <b.png>` 输出尺寸、MAE、最大差、`>2` / `>8` 像素数与 bbox，以及上下分区 MAE（需 Pillow） |

环境变量说明：`run-perf.ps1` / `run-capture.ps1` 会先清理 `COAX_AB_NO_ART`、`COAX_AB_NO_BLUR`、`COAX_PROBE_PERF` 等取证开关，
再应用 `-EnvSpec`（如 `COAX_MEM_DIAG=1;COAX_GPU_CACHE_MB=64`）；`COAX_RENDER` 与 `COAX_COMPOSE` 由 `-Render` / `-Compose` 设置。
`run-perf.ps1` 默认 `HomeDir` 为 `artifacts\verify\dev2-merge\perf-scenes\home`（不存在时用空 `CHATACP_HOME` 并打印提示），
`BinDir` 默认 `artifacts\probe\bin`，产物目录默认 `%TEMP%\coax-renderdoc\perf\<Label>`。

示例：

```powershell
pwsh -File scripts\renderdoc\run-perf.ps1 -Label r18-angle -Render angle -TimeoutSec 300
python scripts\renderdoc\summarize_perf.py --root "$env:TEMP\coax-renderdoc\perf" --dirs r18-angle
python scripts\renderdoc\pngdiff.py `
  "$env:TEMP\coax-renderdoc\perf\baseline\00-main.png" `
  "$env:TEMP\coax-renderdoc\perf\r18-angle\00-main.png"
```
