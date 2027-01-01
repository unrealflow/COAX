# compact 记录转 memory 改为本地合并（2027-01-01）

用户要求：compact 记录转 memory 不保留兼容、不浪费 token。

## 改动

- `Services/CompactionDigest.cs`：删除全部 LLM 合并（`wci.llm` 配置读取、`/chat/completions` 调用、提示词、预算切批、失败退避与单轮 30 min 超时）。`CompactionDigestRunner` 改为本地合并：`compactions.md` 超过 10 条时用 `CompactionLogFormat.Merge` 把条目原样并入 `store.md`，按条目文本去重；文档超过 80,000 字符时丢弃最旧条目（只剩最后一条仍超上限时按字符截断）；随后按已消费字节截断日志，保留合并期间新追加的尾条目。日志锁等待 2 s，抢不到锁跳过本轮。
- `Services/CompactionMemoryLog.cs`：去重标记改自有前缀 `<!-- coax-compaction: id -->`（不再沿用 `chatacp-compaction`）；日志头文案改为 captured by Coax；不再调用旧目录迁移。
- `Services/WorkspaceStore.cs`：删除 `WorkspaceMemory.EnsureMigrated` 与旧 `.vscode/.wci/memory` 复制迁移；记忆目录只认 `.wci/memory`。
- `Services/MemorySearch.cs`、`Services/MemoryStore.cs`：删除 `EnsureMigrated` 调用与旧目录注释。
- `ViewModels/MainWindowViewModel.Session.cs`：`RunCompactionDigestAsync` 改无参构造 `CompactionDigestRunner(m => ...)`；跳过原因去掉 `disabled` / `llm_unconfigured`，`too_few_entries` / `empty_log` 不记日志。
- `CompactionLogFormat.SplitEntries`：条目可从自有 marker 行或 `## Context compacted` 起；marker 行归入本条条目，不再被当文件头丢掉。

`wci.llm` 配置仍被 `OrchestratorPlanner.ResolveLlmConfig` 与设置页读取（编排规划回退），本轮未动。

## 验证

- `pwsh -File build.ps1 -Dev -Fast -NoKill`：0 warning / 0 error。
- 临时控制台探针（引用 `Coax.Desktop.csproj`，跑完已删）：
  - 10 条日志：`ran=False reason=too_few_entries`，未生成 `store.md`；
  - 11 条日志：`ran=True entries=11 chars=2372`，`store.md` 11 条、含 `<!-- coax-compaction: cp-0 -->` 与文件头，`compactions.md` 截空；
  - 相同日志重复喂入：`store.md` 文本完全不变（去重幂等）；
  - 12 条 × 20,000 字符条目：`ran=True chars=60433 entries=3`，最旧 `cp-11` 已丢、最新 `cp-22` 保留，`60,433 <= 80,000`；
  - 只有旧 `.vscode/.wci/memory/store.md` 时 `MemorySearch.Search` 返回 `no_memory_dir`，且不再创建 `.wci/memory`。
- `pwsh -File scripts/agent/probe.ps1 shot compaction`（fast）：FAIL，唯一失败项 `compact.assert.fixture :: fail source-missing for cwd=D:\SDK\COAX`（本机无该 Grok 样本会话），本轮未取得压缩卡探针证据。

## 未验证 / 边界

- 真实宿主触发压缩后 `compactions.md` 写入与 `store.md` 合并的端到端目视未验证（依赖真实 Grok 压缩事件或 `compaction` 探针夹具）。
- 旧 LLM 自由格式的 `store.md` 不解析为条目，合并时按新文件头重建（不保留旧格式兼容）。
