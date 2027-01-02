#if COAX_PROBE
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.MasterWorker;
using Coax.Desktop.Services.Notifications;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 主从工作区（Master-Worker Workspace）真实宿主探针（<c>COAX_PROBE_MASTER_WORKER=1</c>）：
/// 侧栏转换 → Master/Worker 槽位与目录 → 身份注入（可见消息原文）→ chatacp-master MCP 工具 →
/// Worker 完成通知（Master 会话流 / toast / 飞书 webhook）→ 取消 / 失败 → 历史恢复与清理。
/// 报告写 <c>91-master-worker.probe.txt</c>，断言行走 <c>[名].assert.&lt;项&gt; pass/fail</c>。
/// </summary>
public partial class MainWindow
{
    private const string MasterWorkerProbeFile = "91-master-worker.probe.txt";
    private const string MasterWorkerProbeTrigger = "COAX_PROBE_MASTER_WORKER";
    private const string MasterWorkerProbeOut = "COAX_PROBE_MASTER_WORKER_OUT";
    private const string MasterWorkerProbeExit = "COAX_PROBE_MASTER_WORKER_EXIT";

    internal static void MasterWorkerProbeWire()
    {
        if (Environment.GetEnvironmentVariable(MasterWorkerProbeTrigger) != "1" ||
            Program.ShotDirectory is { Length: > 0 })
            return;
        try
        {
            Dispatcher.UIThread.Post(() => _ = MasterWorkerProbeBootstrapAsync(), DispatcherPriority.Background);
        }
        catch (Exception)
        {
            // 非 Avalonia 宿主：探针不接。
        }
    }

    private static async Task MasterWorkerProbeBootstrapAsync()
    {
        var dir = MasterWorkerProbeResolveOutDir();
        Directory.CreateDirectory(dir);
        Console.WriteLine("[master-worker-probe] out=" + dir);
        try
        {
            for (var i = 0; i < 900; i++)
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                        { MainWindow: MainWindow window } &&
                    window._vm is { } vm && !string.IsNullOrWhiteSpace(vm.Cwd))
                {
                    try
                    {
                        await window.RunMasterWorkerProbeAsync(dir);
                    }
                    catch (Exception ex)
                    {
                        WriteMasterWorkerProbeReport(dir,
                            "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                            (ex.StackTrace ?? "") + "\n");
                    }
                    finally
                    {
                        var exit = Program.ShotExit ||
                                   Environment.GetEnvironmentVariable(MasterWorkerProbeExit) == "1";
                        if (exit) Dispatcher.UIThread.Post(window.Close);
                    }
                    return;
                }
                await Task.Delay(100);
            }
            WriteMasterWorkerProbeReport(dir, "[FATAL] 90 s 内没有等到 MainWindow 的 VM\n");
        }
        catch (Exception ex)
        {
            WriteMasterWorkerProbeReport(dir, "[FATAL] bootstrap " + ex.GetType().Name + ": " + ex.Message + "\n");
        }
    }

    private static string MasterWorkerProbeResolveOutDir()
    {
        var dir = Environment.GetEnvironmentVariable(MasterWorkerProbeOut);
        if (string.IsNullOrWhiteSpace(dir)) dir = Program.ShotDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Path.GetTempPath(), "coax-mw-out-" + Guid.NewGuid().ToString("N")[..8]);
        return Path.GetFullPath(dir);
    }

    private static void WriteMasterWorkerProbeReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, MasterWorkerProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响退出。
        }
    }

    private async Task RunMasterWorkerProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        void Add(string text) => lines.Add(text);
        void Check(string id, bool ok, string detail)
        {
            if (ok) passed++;
            else failed++;
            Add($"[{id}].assert.{id[(id.IndexOf('/') + 1)..]} {(ok ? "pass" : "fail")} {detail}");
        }
        void Save() => WriteMasterWorkerProbeReport(
            dir, string.Join("\n", lines) + $"\n[MW99] RESULT: {(failed == 0 ? "PASS" : "FAIL")} pass={passed} fail={failed}\n");

        var vm = _vm;
        for (var i = 0; i < 200 && (vm is null || string.IsNullOrWhiteSpace(vm.Cwd)); i++)
        {
            await Task.Delay(100);
            vm = _vm;
        }
        if (vm is null)
        {
            Add("[FATAL] vm=<null>");
            failed++;
            Save();
            return;
        }

        var original = vm.Cwd;
        var originalWorkerWaitImmediate = vm.WorkerWaitImmediate;
        var tag = Guid.NewGuid().ToString("N")[..8];
        // 前缀避开旧版 probe.ps1 的全局清理规则（^coax-mw-<8hex>$）：多个工作树并行跑探针时
        // 旧脚本退出会顺带删掉其他进程仍在使用的 coax-mw-* 临时工作区。
        var probeWs = Path.Combine(Path.GetTempPath(), "coax-mwp-" + tag);
        var worktrees = Path.Combine(probeWs, ".vscode", ".wci", "worktrees");
        var dev0 = Path.Combine(worktrees, "dev0");
        var dev1 = Path.Combine(worktrees, "dev1");
        var displayName = Path.GetFileName(probeWs.TrimEnd('\\', '/'));
        var masterLocal = "";
        var workerLocal = "";
        var autoDev0Local = "";
        var autoDev1Local = "";
        var reopenedLocal = "";
        var normalLocal = "";
        var extraLocal = "";
        var dev2Local = "";
        var seededSummaryDirs = new List<string>();
        var fullEvidence = Environment.GetEnvironmentVariable("COAX_PROBE_FAST") != "1";
        async Task EvidenceAsync(string suffix)
        {
            if (!fullEvidence) return;
            await Task.Delay(250);
            await ShotAsync(dir, "91-master-worker-" + suffix);
            await DumpTreeAsync(dir, "91-master-worker-" + suffix);
        }
        void CopyEvidenceFile(string source, string name)
        {
            try
            {
                if (File.Exists(source))
                    File.Copy(source, Path.Combine(dir, name), overwrite: true);
            }
            catch (Exception)
            {
                // 证据副本失败不影响断言。
            }
        }
        MwFeishuServer? feishu = null;
        ToastWatcher? toastWatch = null;
        ElicitationAutoResponder? elicitation = null;
        var workerSessionId = "";
        var reopenedSessionId = "";
        var masterSessionId = "";

        Add("# Coax 主从工作区（Master-Worker）真实宿主探针");
        Add($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId}");
        Add($"startCwd={original} probeWorkspace={probeWs} outDir={dir}");
        Save();

        try
        {
            Directory.CreateDirectory(probeWs);
            // 探针写保护下只放行本探针的临时工作区；真实工作区保持只读，不写主从状态。
            MasterWorkerStore.AllowProbeWorkspace(probeWs);

            // MW0：未登记的临时工作区模拟真实仓库，主从存储的清理 / 分配 / 状态更新都不得改写它。
            var guardWs = Path.Combine(Path.GetTempPath(), "coax-mw-guard-" + tag);
            Directory.CreateDirectory(guardWs);
            var guardConfigPath = MasterWorkerStore.ConfigPath(guardWs);
            Directory.CreateDirectory(Path.GetDirectoryName(guardConfigPath)!);
            const string guardSeed =
                "{\"enabled\":true,\"masterContextCount\":0,\"slots\":[{\"name\":\"master\",\"role\":\"master\",\"directory\":\".\",\"sessionLocalId\":\"real-local\",\"sessionAgentId\":\"real-agent\",\"firstPromptInjected\":true,\"state\":\"listening\",\"lastError\":\"\",\"lastSummary\":\"\",\"updatedAt\":1}],\"masterHistoryIds\":[]}";
            File.WriteAllText(guardConfigPath, guardSeed);
            var guardProtected = MasterWorkerStore.IsProbeProtected(guardWs);
            var guardReserved = MasterWorkerStore.ReserveNewSlot(guardWs);
            var guardEnabledAfter = MasterWorkerStore.SetEnabled(guardWs, false).Enabled;
            MasterWorkerStore.ReconcileBindings(guardWs, new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal));
            MasterWorkerStore.UpdateMasterContextCount(guardWs, 9);
            MasterWorkerStore.UpdateSlotState(guardWs, "master", "running");
            var guardAfter = File.ReadAllText(guardConfigPath);
            Check("MW0/probe-workspace-guard",
                guardProtected && guardReserved is null && guardEnabledAfter &&
                guardAfter == guardSeed &&
                MasterWorkerStore.IsProbeProtected(original) &&
                !MasterWorkerStore.IsProbeProtected(probeWs),
                $"protected={guardProtected} reserved={(guardReserved is null ? "null" : guardReserved.Name)} " +
                $"enabledAfter={guardEnabledAfter} unchanged={guardAfter == guardSeed} " +
                $"originalProtected={MasterWorkerStore.IsProbeProtected(original)} " +
                $"probeAllowed={!MasterWorkerStore.IsProbeProtected(probeWs)}");
            Save();
            try { Directory.Delete(guardWs, true); }
            catch (Exception) { /* 临时目录清理失败不影响断言 */ }

            await OpenWorkspaceInProcessAsync(probeWs, null);
            var entered = await MwWaitAsync(() =>
                _vm is { } v && string.Equals(v.Cwd, probeWs, StringComparison.OrdinalIgnoreCase) &&
                v.ProbeWorkspaceAt(probeWs) is not null, 20000);
            if (!entered) throw new InvalidOperationException("临时工作区未就绪：" + probeWs);

            // ── MW1：侧栏右键命令把普通工作区转为主从工作区 ──
            WorkspaceRow? FindRow(MainWindowViewModel v) =>
                v.Workspaces.FirstOrDefault(w => string.Equals(w.Path, probeWs, StringComparison.OrdinalIgnoreCase));
            var rowBefore = FindRow(vm);
            var wasMwBefore = rowBefore?.IsMasterWorker ?? true;
            var menuBefore = rowBefore?.MasterWorkerMenuText ?? "<none>";
            await Dispatcher.UIThread.InvokeAsync(() =>
                vm.ToggleMasterWorkerCommand.Execute(FindRow(vm)));
            await Task.Delay(150);
            var rowAfter = FindRow(vm);
            var cfgAfterToggle = MasterWorkerStore.Load(probeWs);
            var cfgTextAfterToggle = File.Exists(MasterWorkerStore.ConfigPath(probeWs))
                ? File.ReadAllText(MasterWorkerStore.ConfigPath(probeWs))
                : "";
            var masterSlotAfterToggle = cfgAfterToggle.Slots.FirstOrDefault(s => s.Name == "master");
            Check("MW1/convert",
                !wasMwBefore && menuBefore == "Convert to Master-Worker workspace" &&
                rowAfter is { IsMasterWorker: true } &&
                rowAfter.MasterWorkerMenuText == "Leave Master-Worker mode" &&
                cfgAfterToggle.Enabled && masterSlotAfterToggle is { Role: "master" } &&
                (cfgTextAfterToggle.Contains("\"enabled\":true", StringComparison.Ordinal) ||
                 cfgTextAfterToggle.Contains("\"enabled\": true", StringComparison.Ordinal)),
                $"wasMw={wasMwBefore} before='{menuBefore}' after='{rowAfter?.MasterWorkerMenuText}' " +
                $"enabled={cfgAfterToggle.Enabled} slots=[{string.Join(',', cfgAfterToggle.Slots.Select(s => s.Name))}] " +
                $"cfg='{Shorten(cfgTextAfterToggle, 160)}'");
            Save();
            CopyEvidenceFile(MasterWorkerStore.ConfigPath(probeWs), "91-master-worker-converted.master-worker.json");
            await EvidenceAsync("converted");

            // 模拟上次进程退出遗留的持久化槽位绑定：仍存活会话为 0 时不应阻挡新会话，
            // 新会话应从 Master → dev0 重新开始（不是继续旧占用后的 dev3/dev4）。
            var seededStale = MasterWorkerStore.Load(probeWs);
            seededStale.MasterContextCount = 3;
            foreach (var slot in seededStale.Slots)
            {
                slot.SessionLocalId = "stale-local-master";
                slot.SessionAgentId = "stale-agent-master";
                slot.FirstPromptInjected = true;
                slot.State = "listening";
                slot.LastSummary = "stale";
            }
            foreach (var index in new[] { 0, 1, 2 })
            {
                seededStale.Slots.Add(new MasterWorkerSlot
                {
                    Name = "dev" + index,
                    Role = "worker",
                    Directory = $"{MasterWorkerStore.DirName}/dev{index}",
                    SessionLocalId = "stale-local-" + index,
                    SessionAgentId = "stale-agent-" + index,
                    FirstPromptInjected = true,
                    State = "listening",
                    LastSummary = "stale",
                    UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                });
            }
            MasterWorkerStore.Save(probeWs, seededStale);
            var staleSeededConfig = MasterWorkerStore.Load(probeWs);
            var staleSeededSlots = staleSeededConfig.Slots
                .Where(s => s.SessionAgentId.StartsWith("stale-agent-", StringComparison.Ordinal)).ToList();

            // ── MW2：第一个新会话绑定工作区根目录成为 Master ──
            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(60000);
            masterLocal = vm.ProbeActiveLocalId;
            var masterInfo = vm.ProbeSessionSlotInfo(probeWs, masterLocal);
            var cfgAfterMaster = MasterWorkerStore.Load(probeWs);
            var masterSlot = cfgAfterMaster.Slots.FirstOrDefault(s => s.Name == "master");
            var masterId = vm.ProbeSessionIdOf(masterLocal);
            masterSessionId = masterId;
            var masterBadge = vm.ProbeSlotBadgeOf(masterLocal);
            var masterRuntime = vm.ProbeRuntimeOf(probeWs);
            var masterToken = masterRuntime?.Mcp.TokenFor(McpPolicy.MasterCaller) ?? "";
            var primaryToken = masterRuntime?.Mcp.TokenFor(McpPolicy.PrimaryCaller) ?? "";
            var masterServers = vm.ProbeMcpServersOf(probeWs, "master").ToList();
            var primaryServers = vm.ProbeMcpServersOf(probeWs, "primary").ToList();
            var masterServerEntry = masterServers.FirstOrDefault(s => s.Name == "chatacp-master");
            var masterHasServer = masterServerEntry.Name == "chatacp-master" &&
                                  masterServerEntry.Bearer == masterToken;
            var primaryHasMaster = primaryServers.Any(s => s.Name == "chatacp-master");
            var mcpState = vm.ProbeMcpStateOf(probeWs);
            Check("MW2/master-slot",
                masterLocal.Length > 0 &&
                masterInfo.Contains("role=master") && masterInfo.Contains("slot=master") &&
                masterInfo.Contains($"exec={probeWs}") && masterInfo.Contains($"sessionCwd={probeWs}") &&
                masterSlot is { Role: "master" } &&
                masterSlot.SessionLocalId == masterLocal && masterSlot.SessionAgentId == masterId &&
                masterBadge == "Master" && !primaryHasMaster && masterHasServer &&
                masterToken.Length > 0 && masterToken != primaryToken,
                $"local='{masterLocal}' badge='{masterBadge}' info='{masterInfo}' " +
                $"slot=({masterSlot?.SessionLocalId},{masterSlot?.SessionAgentId}) id='{masterId}' " +
                $"masterServers=[{string.Join(',', masterServers.Select(s => s.Name))}] " +
                $"masterBearer={masterHasServer} primary=[{string.Join(',', primaryServers.Select(s => s.Name))}] " +
                $"mcp=[{mcpState}] logs='{vm.ProbeLogsContaining("MCP", 4)}'");
            var resetWorkers = cfgAfterMaster.Slots.Where(s => s.Role == "worker").ToList();
            var resetMaster = cfgAfterMaster.Slots.FirstOrDefault(s => s.Name == "master");
            Check("MW1b/stale-binding-reset",
                staleSeededSlots.Count == 4 &&
                masterLocal.Length > 0 && masterBadge == "Master" &&
                masterInfo.Contains("role=master") && masterInfo.Contains("slot=master") &&
                resetMaster is { Role: "master" } && resetMaster.SessionLocalId == masterLocal &&
                resetMaster.SessionAgentId.Length > 0 && resetMaster.SessionAgentId != "stale-agent-master" &&
                !resetMaster.FirstPromptInjected &&
                resetWorkers.Count == 0 &&
                cfgAfterMaster.MasterContextCount == 3 &&
                cfgAfterMaster.Slots.All(s => !s.SessionAgentId.StartsWith("stale-agent-", StringComparison.Ordinal)),
                $"seeded={staleSeededSlots.Count} master='{masterLocal}' badge='{masterBadge}' " +
                $"masterSlot=({resetMaster?.SessionLocalId},{resetMaster?.SessionAgentId},first={resetMaster?.FirstPromptInjected}) " +
                $"workers=[{string.Join(",", resetWorkers.Select(s => $"{s.Name}:{s.SessionLocalId}/{s.SessionAgentId}/{s.State}"))}] " +
                $"ctx={cfgAfterMaster.MasterContextCount}");
            Save();

            // MCP 端点鉴权 / 工具清单 / 角色门控
            var (listStatus, listBody) = await vm.ProbeMcpCallAsync(probeWs, "/mcp/master", "master",
                new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list", ["params"] = new JsonObject(),
                }.ToJsonString());
            var listTools = (JsonNode.Parse(listBody ?? "{}")?["result"]?["tools"] as JsonArray ?? [])
                .Select(t => (string?)t?["name"] ?? "").Where(n => n.Length > 0).OrderBy(n => n).ToList();
            var expectedTools = new[] { "worker_cancel", "worker_create", "worker_delete", "worker_list", "worker_send", "worker_wait" }
                .OrderBy(n => n).ToList();
            var (gateStatus, gateBody) = await vm.ProbeMcpCallAsync(probeWs, "/mcp/master", "primary",
                new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/call",
                    ["params"] = new JsonObject
                    {
                        ["name"] = "worker_list", ["arguments"] = new JsonObject(),
                    },
                }.ToJsonString());
            var gateStructured = JsonNode.Parse(gateBody ?? "{}")?["result"]?["structuredContent"] as JsonObject;
            var gateError = (string?)gateStructured?["error"] ?? "";
            var (badStatus, _) = await vm.ProbeMcpCallWithTokenAsync(probeWs, "/mcp/master", "not-a-token",
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "tools/list" }.ToJsonString());
            Check("MW2/mcp-tools-gate",
                listStatus == 200 && listTools.SequenceEqual(expectedTools) &&
                gateStatus == 200 && gateError == "MASTER_ONLY" && badStatus == 401,
                $"listStatus={listStatus} tools=[{string.Join(',', listTools)}] gateStatus={gateStatus} " +
                $"gateError='{gateError}' badTokenStatus={badStatus}");
            Save();

            // MW2b：真实 loopback HTTP 中继（AcpHost → 管道 → 桌面）：agent 手上的 master bearer 必须能握手成功。
            var initHttp = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/master", masterToken,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize",
                    ["params"] = new JsonObject
                    {
                        ["protocolVersion"] = McpBridge.ProtocolVersion,
                        ["capabilities"] = new JsonObject(),
                        ["clientInfo"] = new JsonObject { ["name"] = "probe", ["version"] = "1.0" },
                    },
                }.ToJsonString());
            var initNode = JsonNode.Parse(initHttp.Body ?? "{}");
            var initServer = (string?)initNode?["result"]?["serverInfo"]?["name"] ?? "";
            var notifyHttp = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/master", masterToken,
                new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }.ToJsonString());
            var listHttp = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/master", masterToken,
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list", ["params"] = new JsonObject() }.ToJsonString());
            var listHttpTools = (JsonNode.Parse(listHttp.Body ?? "{}")?["result"]?["tools"] as JsonArray ?? [])
                .Select(t => (string?)t?["name"] ?? "").Where(n => n.Length > 0).OrderBy(n => n).ToList();
            var toolsHttpPrimary = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/tools", primaryToken,
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "tools/list", ["params"] = new JsonObject() }.ToJsonString());
            var toolsHttpMaster = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/tools", masterToken,
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 4, ["method"] = "tools/list", ["params"] = new JsonObject() }.ToJsonString());
            var workerToken = masterRuntime?.Mcp.TokenFor(McpPolicy.WorkerCaller) ?? "";
            var toolsHttpWorker = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/tools", workerToken,
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 5, ["method"] = "tools/list", ["params"] = new JsonObject() }.ToJsonString());
            var gateHttp = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/master", primaryToken,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 6, ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = "worker_list", ["arguments"] = new JsonObject() },
                }.ToJsonString());
            var gateHttpError = (string?)(JsonNode.Parse(gateHttp.Body ?? "{}")?["result"]?["structuredContent"] as JsonObject)?["error"] ?? "";
            var badHttp = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/master", "not-a-token",
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "tools/list" }.ToJsonString());
            var callHttp = await vm.ProbeMcpHttpAsync(probeWs, "/mcp/master", masterToken,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 8, ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = "worker_list", ["arguments"] = new JsonObject() },
                }.ToJsonString());
            var callHttpResult = JsonNode.Parse(callHttp.Body ?? "{}")?["result"] as JsonObject;
            var callHttpStructured = callHttpResult?["structuredContent"] as JsonObject;
            var callHttpOk = callHttp.Status == 200 &&
                             callHttpResult?["isError"] is JsonValue ce && ce.TryGetValue<bool>(out var cev) && !cev &&
                             callHttpStructured?["ok"] is JsonValue co && co.TryGetValue<bool>(out var cov) && cov;
            Check("MW2b/mcp-http-relay",
                masterToken.Length > 0 && initHttp.Status == 200 && initServer == "chatacp-master" &&
                notifyHttp.Status == 202 && listHttp.Status == 200 &&
                listHttpTools.SequenceEqual(expectedTools) &&
                toolsHttpPrimary.Status == 200 && toolsHttpMaster.Status == 200 &&
                workerToken.Length > 0 && toolsHttpWorker.Status == 200 &&
                gateHttp.Status == 200 && gateHttpError == "MASTER_ONLY" &&
                badHttp.Status == 401 && callHttpOk,
                $"init={initHttp.Status}/{initServer} notify={notifyHttp.Status} list={listHttp.Status} " +
                $"listTools=[{string.Join(',', listHttpTools)}] toolsHttp=primary:{toolsHttpPrimary.Status}/master:{toolsHttpMaster.Status}/worker:{toolsHttpWorker.Status} " +
                $"gate={gateHttp.Status}/'{gateHttpError}' bad={badHttp.Status} callHttp={callHttp.Status}/ok={callHttpOk} " +
                $"initBody='{Shorten(initHttp.Body ?? "", 100)}'");
            Save();

            // ── MW3：Master 首条用户消息注入（会话流显示 agent 实际收到的完整文本） ──
            elicitation = ElicitationAutoResponder.Start(vm, probeWs);
            var raw1 = "主从探针：首轮用户消息";
            var expected1 = "你作为Master管理.vscode/.wci/worktrees下共0个工作区\n优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。\n\n" + raw1;
            var dispatch1 = await vm.ProbeSendAsync(raw1);
            var masterRows1 = vm.ProbeRowsOf(probeWs, masterLocal);
            var userRows1 = masterRows1.Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var displayedHasInjected = vm.DisplayRows.OfType<UserRow>().Any(r => r.Text == expected1);
            var masterTitle1 = vm.ProbeSessionTitleOf(probeWs, masterLocal);
            var cfgAfterInjection1 = MasterWorkerStore.Load(probeWs);
            Check("MW3/master-inject-visible",
                dispatch1 == SendDispatchResult.Sent &&
                vm.ProbeSessionAgentText(probeWs, masterLocal) == expected1 &&
                userRows1.Count > 0 && userRows1[^1] == expected1 &&
                displayedHasInjected && cfgAfterInjection1.MasterContextCount == 0 &&
                masterTitle1.Contains("你作为Master管理", StringComparison.Ordinal),
                $"dispatch={dispatch1} agentTextEq={vm.ProbeSessionAgentText(probeWs, masterLocal) == expected1} " +
                $"lastUserEq={userRows1.LastOrDefault() == expected1} " +
                $"lastUser='{Shorten(userRows1.LastOrDefault() ?? "", 120)}' displayed={displayedHasInjected} " +
                $"title='{Shorten(masterTitle1, 80)}' contextCount={cfgAfterInjection1.MasterContextCount}");
            Save();
            await EvidenceAsync("master-injection");

            var linksConfigPath = Path.Combine(probeWs, ".vscode", ".wci", "worktree-links.json");
            var sharedMaster = Path.Combine(probeWs, "shared");
            var assetsCacheMaster = Path.Combine(probeWs, "assets", "cache");

            // ── MW3c：未配置 worktree-links.json：Master 可正常拉起（MW2/MW3），用户新建 Worker 失败并提示配置 ──
            var beforeUserFailSessions = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            var beforeUserFailSlots = MasterWorkerStore.Load(probeWs).Slots.Select(s => s.Name).ToList();
            var beforeUserFailToasts = vm.ProbeToastTexts().Count;
            await vm.ProbeNewSessionAsync();
            var userFailToastHit = await MwWaitAsync(() =>
            {
                var recent = vm.ProbeToastTexts().Skip(beforeUserFailToasts).ToList();
                return recent.Any(t => t.Contains(".vscode/.wci/worktree-links.json", StringComparison.Ordinal) &&
                                       t.Contains("directories", StringComparison.Ordinal) &&
                                       t.Contains("worktree", StringComparison.OrdinalIgnoreCase));
            }, 5000);
            var userFailToast = vm.ProbeToastTexts().Skip(beforeUserFailToasts)
                .FirstOrDefault(t => t.Contains("worktree-links.json", StringComparison.Ordinal)) ?? "";
            var afterUserFailSessions = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            var afterUserFailCfg = MasterWorkerStore.Load(probeWs);
            var afterUserFailSlots = afterUserFailCfg.Slots.Select(s => s.Name).ToList();
            var masterInfoAfterUserFail = vm.ProbeSessionSlotInfo(probeWs, masterLocal);
            Check("MW3c/missing-links-user-session",
                !File.Exists(linksConfigPath) &&
                beforeUserFailSessions == 1 && afterUserFailSessions == 1 &&
                userFailToastHit &&
                userFailToast.Contains(".vscode/.wci/worktree-links.json", StringComparison.Ordinal) &&
                userFailToast.Contains("directories", StringComparison.Ordinal) &&
                masterInfoAfterUserFail.Contains("role=master") && masterInfoAfterUserFail.Contains("slot=master") &&
                vm.ProbeActiveLocalId == masterLocal &&
                afterUserFailSlots.SequenceEqual(beforeUserFailSlots) &&
                !afterUserFailSlots.Contains("dev0") && !Directory.Exists(dev0),
                $"configExists={File.Exists(linksConfigPath)} sessions={beforeUserFailSessions}->{afterUserFailSessions} " +
                $"toastHit={userFailToastHit} toast='{Shorten(userFailToast, 180)}' " +
                $"active='{vm.ProbeActiveLocalId}' slots=[{string.Join(',', afterUserFailSlots)}] " +
                $"dev0Exists={Directory.Exists(dev0)} masterInfo='{Shorten(masterInfoAfterUserFail, 80)}'");
            Save();

            // ── MW3d：缺配置时 worker_create 返回要求配置的结构化错误，不泄漏槽位 / 目录 / 会话 ──
            var failCreate = await MwToolAsync(vm, probeWs, "worker_create", new JsonObject
            {
                ["title"] = "无配置 Worker",
            });
            var failCreateError = (string?)failCreate.Structured["error"] ?? "";
            var failCreateMessage = (string?)failCreate.Structured["message"] ?? "";
            var afterFailCreateCfg = MasterWorkerStore.Load(probeWs);
            var afterFailCreateSessions = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            Check("MW3d/missing-links-worker-create",
                failCreate.Structured["ok"]?.GetValue<bool>() == false &&
                failCreateError == WorktreeLinksResult.NotConfiguredError &&
                failCreateMessage.Contains(".vscode/.wci/worktree-links.json", StringComparison.Ordinal) &&
                failCreateMessage.Contains("directories", StringComparison.Ordinal) &&
                afterFailCreateCfg.Slots.Select(s => s.Name).SequenceEqual(beforeUserFailSlots) &&
                !afterFailCreateCfg.Slots.Any(s => s.Role == "worker") &&
                !Directory.Exists(dev0) && afterFailCreateSessions == 1,
                $"error='{failCreateError}' message='{Shorten(failCreateMessage, 180)}' " +
                $"slots=[{string.Join(',', afterFailCreateCfg.Slots.Select(s => s.Name))}] " +
                $"dev0Exists={Directory.Exists(dev0)} sessions={afterFailCreateSessions}");
            Save();

            // 配置好 worktree-links.json（含反斜杠路径；assets\cache 主工作区源目录缺失，按策略创建空目录）。
            Directory.CreateDirectory(sharedMaster);
            File.WriteAllText(Path.Combine(sharedMaster, "shared.txt"), "from-master");
            File.WriteAllText(linksConfigPath,
                "{\"directories\":[\"shared\",\"assets\\\\cache\"]}", new UTF8Encoding(false));

            // ── MW3b：普通「新建会话」自动路由到 .vscode/.wci/worktrees/dev0，并按配置建立复用目录 junction ──
            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(60000);
            autoDev0Local = vm.ProbeActiveLocalId;
            var autoDev0Info = autoDev0Local.Length > 0 ? vm.ProbeSessionSlotInfo(probeWs, autoDev0Local) : "<missing>";
            var autoDev0Badge = autoDev0Local.Length > 0 ? vm.ProbeSlotBadgeOf(autoDev0Local) : "";
            var autoDev0Slot = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var dev0Shared = Path.Combine(dev0, "shared");
            var dev0SharedTarget = MwJunctionTarget(dev0Shared);
            var dev0AssetsCache = Path.Combine(dev0, "assets", "cache");
            var dev0AssetsCacheTarget = MwJunctionTarget(dev0AssetsCache);
            var dev0ReadMaster = File.Exists(Path.Combine(dev0Shared, "shared.txt"))
                ? File.ReadAllText(Path.Combine(dev0Shared, "shared.txt")) : "";
            var dev0WriteMaster = false;
            try
            {
                File.WriteAllText(Path.Combine(dev0Shared, "from-worker.txt"), "written-through-link");
                dev0WriteMaster = File.Exists(Path.Combine(sharedMaster, "from-worker.txt")) &&
                                  File.ReadAllText(Path.Combine(sharedMaster, "from-worker.txt")) == "written-through-link";
            }
            catch (Exception)
            {
                // 读写失败由断言记录。
            }
            var assetsCacheCreatedEmpty = Directory.Exists(assetsCacheMaster) &&
                                          Directory.GetFileSystemEntries(assetsCacheMaster).Length == 0;
            var autoDev0Closed = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeCloseSession(autoDev0Local));
            var autoDev0Removed = await MwWaitAsync(() => vm.ProbeRowCount(autoDev0Local) < 0 &&
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.LocalId == autoDev0Local) == false, 15000);
            var dev0SlotReleased = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            vm.ProbeActivate(masterLocal);
            Check("MW3b/auto-route",
                autoDev0Local.Length > 0 && autoDev0Local != masterLocal &&
                autoDev0Info.Contains("role=worker") && autoDev0Info.Contains("slot=dev0") &&
                autoDev0Info.Contains($"exec={dev0}") && autoDev0Info.Contains($"sessionCwd={dev0}") &&
                autoDev0Badge == "dev0" &&
                autoDev0Slot is { Role: "worker" } && autoDev0Slot.SessionLocalId == autoDev0Local &&
                Directory.Exists(dev0) &&
                MwSamePath(dev0SharedTarget, sharedMaster) &&
                MwSamePath(dev0AssetsCacheTarget, assetsCacheMaster) && assetsCacheCreatedEmpty &&
                dev0ReadMaster == "from-master" && dev0WriteMaster &&
                autoDev0Closed && autoDev0Removed &&
                dev0SlotReleased is { Role: "worker" } &&
                dev0SlotReleased.SessionLocalId.Length == 0 &&
                vm.ProbeActiveLocalId == masterLocal,
                $"local='{autoDev0Local}' badge='{autoDev0Badge}' info='{autoDev0Info}' " +
                $"slot=(role={autoDev0Slot?.Role},local={autoDev0Slot?.SessionLocalId}) " +
                $"sharedTarget='{dev0SharedTarget}' assetsTarget='{dev0AssetsCacheTarget}' " +
                $"read='{dev0ReadMaster}' write={dev0WriteMaster} srcCreated={assetsCacheCreatedEmpty} " +
                $"closed={autoDev0Closed}/{autoDev0Removed} released=(local={dev0SlotReleased?.SessionLocalId}) " +
                $"active='{vm.ProbeActiveLocalId}'");
            Save();

            // ── MW4：chatacp-master worker_create 按配置建立 / 复用链接并后台建 Worker 会话 ──
            var create = await MwToolAsync(vm, probeWs, "worker_create", new JsonObject
            {
                ["title"] = "探针 Worker",
            });
            var workerName = (string?)create.Structured["worker"] ?? "";
            workerLocal = (string?)create.Structured["sessionLocalId"] ?? "";
            workerSessionId = (string?)create.Structured["sessionId"] ?? "";
            var createDirRel = (string?)create.Structured["directory"] ?? "";
            var dev0SharedAfterCreate = MwJunctionTarget(dev0Shared);
            var dev0AssetsAfterCreate = MwJunctionTarget(dev0AssetsCache);
            var workerInfo = workerLocal.Length > 0 ? vm.ProbeSessionSlotInfo(probeWs, workerLocal) : "<no-session>";
            var workerBadge = workerLocal.Length > 0 ? vm.ProbeSlotBadgeOf(workerLocal) : "";
            var workerTabStatus = workerLocal.Length > 0 ? vm.ProbeTabStatusOf(workerLocal) : "";
            var cfgAfterCreate = MasterWorkerStore.Load(probeWs);
            var dev0Slot = cfgAfterCreate.Slots.FirstOrDefault(s => s.Name == "dev0");
            var activeAfterCreate = vm.ProbeActiveLocalId;
            var workerList1 = await MwToolAsync(vm, probeWs, "worker_list", new JsonObject());
            var slotNames1 = (workerList1.Structured["workers"] as JsonArray ?? [])
                .Select(w => (string?)w?["name"] ?? "").ToList();
            var dev0ListEntry = (workerList1.Structured["workers"] as JsonArray ?? [])
                .OfType<JsonObject>().FirstOrDefault(w => (string?)w["name"] == "dev0");
            Check("MW4/worker-create",
                create.IsError == false && create.Structured["ok"]?.GetValue<bool>() == true &&
                workerName == "dev0" && workerLocal.Length > 0 && workerSessionId.Length > 0 &&
                createDirRel == ".vscode/.wci/worktrees/dev0" &&
                Directory.Exists(dev0) &&
                MwSamePath(dev0SharedAfterCreate, sharedMaster) &&
                MwSamePath(dev0AssetsAfterCreate, assetsCacheMaster) &&
                File.Exists(Path.Combine(dev0SharedAfterCreate, "from-worker.txt")) &&
                workerInfo.Contains("role=worker") && workerInfo.Contains("slot=dev0") &&
                workerInfo.Contains($"exec={dev0}") && workerInfo.Contains($"sessionCwd={dev0}") &&
                dev0Slot is { Role: "worker" } && dev0Slot.SessionLocalId == workerLocal &&
                dev0Slot.SessionAgentId == workerSessionId && dev0Slot.State == "listening" &&
                !dev0Slot.FirstPromptInjected &&
                activeAfterCreate == masterLocal && workerBadge == "dev0" &&
                workerTabStatus == "Listening" &&
                slotNames1.Contains("master") && slotNames1.Contains("dev0") &&
                dev0ListEntry is not null && (string?)dev0ListEntry["state"] == "listening" &&
                workerList1.Structured["count"]?.GetValue<int>() == 1,
                $"createOk={create.Structured["ok"]} worker='{workerName}' local='{workerLocal}' id='{workerSessionId}' " +
                $"dir='{createDirRel}' sharedTarget='{dev0SharedAfterCreate}' assetsTarget='{dev0AssetsAfterCreate}' " +
                $"info='{workerInfo}' slot=(state={dev0Slot?.State},first={dev0Slot?.FirstPromptInjected}) " +
                $"active='{activeAfterCreate}' badge='{workerBadge}' tab='{workerTabStatus}' " +
                $"slots=[{string.Join(',', slotNames1)}] count={workerList1.Structured["count"]}");
            Save();
            CopyEvidenceFile(MasterWorkerStore.ConfigPath(probeWs), "91-master-worker-slots.master-worker.json");
            await EvidenceAsync("slots");

            // ── MW4c：侧栏主从工作区视觉标记（紫色分组底 + 左强调条 + 实心 MW 徽章 + 槽位徽章 + 折叠 rail 高亮） ──
            var visualOn = await ProbeMwVisualAsync(probeWs, true);
            var railOn = await ProbeMwRailAsync(vm, probeWs, true, evidenceSuffix: "rail", evidenceDir: dir);
            Check("MW4c/visual-mw-mark", visualOn.Ok && railOn.Ok, visualOn.Detail + " | " + railOn.Detail);
            Save();

            // ── MW4b：再建普通会话自动占用 dev1；关闭释放槽位，空目录可 purge ──
            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(60000);
            autoDev1Local = vm.ProbeActiveLocalId;
            var autoDev1Info = autoDev1Local.Length > 0 ? vm.ProbeSessionSlotInfo(probeWs, autoDev1Local) : "<missing>";
            var autoDev1Badge = autoDev1Local.Length > 0 ? vm.ProbeSlotBadgeOf(autoDev1Local) : "";
            var autoDev1Slot = MasterWorkerStore.FindSlotByName(probeWs, "dev1");
            var dev1ExistedAuto = Directory.Exists(dev1);
            var dev1SharedTargetAuto = MwJunctionTarget(Path.Combine(dev1, "shared"));
            var dev1AssetsTargetAuto = MwJunctionTarget(Path.Combine(dev1, "assets", "cache"));
            var autoDev1Closed = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeCloseSession(autoDev1Local));
            var autoDev1Removed = await MwWaitAsync(() => vm.ProbeRowCount(autoDev1Local) < 0 &&
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.LocalId == autoDev1Local) == false, 15000);
            vm.ProbeActivate(masterLocal);
            var purgeAutoDev1 = await MwToolAsync(vm, probeWs, "worker_delete", new JsonObject
            {
                ["worker"] = "dev1", ["purge"] = true,
            });
            Check("MW4b/auto-route-dev1",
                autoDev1Local.Length > 0 && autoDev1Local != masterLocal &&
                autoDev1Local != workerLocal &&
                autoDev1Info.Contains("role=worker") && autoDev1Info.Contains("slot=dev1") &&
                autoDev1Info.Contains($"exec={dev1}") && autoDev1Info.Contains($"sessionCwd={dev1}") &&
                autoDev1Badge == "dev1" &&
                autoDev1Slot is { Role: "worker" } && autoDev1Slot.SessionLocalId == autoDev1Local &&
                dev1ExistedAuto &&
                MwSamePath(dev1SharedTargetAuto, sharedMaster) &&
                MwSamePath(dev1AssetsTargetAuto, assetsCacheMaster) &&
                autoDev1Closed && autoDev1Removed &&
                purgeAutoDev1.Structured["ok"]?.GetValue<bool>() == true &&
                purgeAutoDev1.Structured["directoryRemoved"]?.GetValue<bool>() == true &&
                !Directory.Exists(dev1) &&
                File.Exists(Path.Combine(sharedMaster, "shared.txt")) &&
                MasterWorkerStore.FindSlotByName(probeWs, "dev1") is null &&
                vm.ProbeActiveLocalId == masterLocal,
                $"local='{autoDev1Local}' badge='{autoDev1Badge}' info='{autoDev1Info}' " +
                $"slot=(role={autoDev1Slot?.Role},local={autoDev1Slot?.SessionLocalId}) " +
                $"sharedTarget='{dev1SharedTargetAuto}' assetsTarget='{dev1AssetsTargetAuto}' " +
                $"closed={autoDev1Closed}/{autoDev1Removed} purge='{Shorten(purgeAutoDev1.Structured.ToJsonString(), 100)}' " +
                $"dirGone={!Directory.Exists(dev1)} masterShared={File.Exists(Path.Combine(sharedMaster, "shared.txt"))} " +
                $"active='{vm.ProbeActiveLocalId}'");
            Save();

            // ── MW5：数量变化后 Master 重注入、数量不变不重复注入 ──
            var raw2 = "主从探针：dev0 已创建 [mock-stop:end_turn]";
            var expected2 = "你作为Master管理.vscode/.wci/worktrees下共1个工作区\n优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。\n\n" + raw2;
            var dispatch2 = await vm.ProbeSendAsync(raw2);
            var masterLast2 = vm.ProbeRowsOf(probeWs, masterLocal).Where(r => r.Kind == "user").Select(r => r.Text).LastOrDefault() ?? "";
            var cfgAfterMaster2 = MasterWorkerStore.Load(probeWs);
            var raw3 = "主从探针：数量未变时不重复注入 [mock-stop:end_turn]";
            var dispatch3 = await vm.ProbeSendAsync(raw3);
            var masterLast3 = vm.ProbeRowsOf(probeWs, masterLocal).Where(r => r.Kind == "user").Select(r => r.Text).LastOrDefault() ?? "";
            var cfgAfterMaster3 = MasterWorkerStore.Load(probeWs);
            Check("MW5/master-reinject",
                dispatch2 == SendDispatchResult.Sent &&
                vm.ProbeSessionAgentText(probeWs, masterLocal) == raw3 &&
                masterLast2 == expected2 && cfgAfterMaster2.MasterContextCount == 1 &&
                dispatch3 == SendDispatchResult.Sent && masterLast3 == raw3 &&
                cfgAfterMaster3.MasterContextCount == 1,
                $"last2='{Shorten(masterLast2, 80)}' count2={cfgAfterMaster2.MasterContextCount} " +
                $"agent3Eq={vm.ProbeSessionAgentText(probeWs, masterLocal) == raw3} " +
                $"last3='{Shorten(masterLast3, 80)}' count3={cfgAfterMaster3.MasterContextCount}");
            Save();

            // ── MW6：Worker 首条消息是斜杠命令时不注入、不消耗首次注入；随后普通消息才注入并完成通知 ──
            feishu = MwFeishuServer.Start();
            FeishuChannelStore.Upsert(new FeishuChannel("probe-mw", Webhook: feishu.Url, Enabled: true));
            toastWatch = ToastWatcher.Start(vm);
            var rawWorkerSlash = "/compact [mock-stop:end_turn]";
            var slashWorkerSend = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = rawWorkerSlash,
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            var workerSlashUsers = vm.ProbeRowsOf(probeWs, workerLocal)
                .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var workerSlashAgent = vm.ProbeSessionAgentText(probeWs, workerLocal);
            var dev0SlotAfterSlash = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var slashWait = await MwToolAsync(vm, probeWs, "worker_wait", new JsonObject
            {
                ["worker"] = "dev0", ["timeoutMs"] = 3000,
            });
            Check("MW6/worker-slash-first-no-inject",
                slashWorkerSend.IsError == false && slashWorkerSend.Structured["ok"]?.GetValue<bool>() == true &&
                slashWorkerSend.Structured["state"]?.GetValue<string>() == "listening" &&
                workerSlashUsers.Count == 1 && workerSlashUsers[0] == rawWorkerSlash &&
                workerSlashAgent == rawWorkerSlash &&
                dev0SlotAfterSlash is { Role: "worker", FirstPromptInjected: false } &&
                slashWait.Structured["ok"]?.GetValue<bool>() == true &&
                slashWait.Structured["status"]?.GetValue<string>() == "completed" &&
                !workerSlashUsers.Any(t => t.Contains("你是Worker在项目", StringComparison.Ordinal)),
                $"send='{Shorten(slashWorkerSend.Structured.ToJsonString(), 120)}' " +
                $"users={workerSlashUsers.Count} userEq={workerSlashUsers.FirstOrDefault() == rawWorkerSlash} " +
                $"agentEq={workerSlashAgent == rawWorkerSlash} first={dev0SlotAfterSlash?.FirstPromptInjected} " +
                $"wait='{Shorten(slashWait.Structured.ToJsonString(), 90)}'");
            Save();
            var masterNoticeCountBefore6 = vm.ProbeRowsOf(probeWs, masterLocal)
                .Count(r => r.Kind == "user" && r.Text.StartsWith("[Worker ", StringComparison.Ordinal));

            var rawWorker1 = "Worker 探针：在 dev0 里完成一轮真实输出";
            var expectedWorker1 = $"你是Worker在项目{displayName}的dev0工作区工作\n\n{rawWorker1}";
            var send1 = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = rawWorker1,
                ["wait"] = true,
                ["timeoutMs"] = 120000,
            });
            var workerRows1 = vm.ProbeRowsOf(probeWs, workerLocal);
            var workerUserRows1 = workerRows1.Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var workerAssistant1 = workerRows1.Where(r => r.Kind == "assistant").Select(r => r.Text).ToList();
            var cfgAfterWorker1 = MasterWorkerStore.Load(probeWs);
            var dev0SlotAfter1 = cfgAfterWorker1.Slots.FirstOrDefault(s => s.Name == "dev0");
            var dev0EntriesAfter1 = Directory.Exists(dev0) ? Directory.GetFileSystemEntries(dev0).Length : -1;
            var mockNotesInDev0 = File.Exists(Path.Combine(dev0, "mock-notes.md"));
            var workerSummary = (string?)send1.Structured["summary"] ?? "";
            // 等 Master 收到 Host 通知并回到空闲
            var notice1Prefix = "[Worker dev0 completed]";
            await MwWaitAsync(() =>
            {
                var rows = vm.ProbeRowsOf(probeWs, masterLocal);
                var noticeCount = rows.Count(r => r.Kind == "user" &&
                    r.Text.StartsWith("[Worker ", StringComparison.Ordinal));
                var status = vm.ProbeSessionStatusOf(probeWs, masterLocal);
                return noticeCount > masterNoticeCountBefore6 &&
                       status.EndsWith("|False|False", StringComparison.Ordinal);
            }, 60000);
            var masterNotices1 = vm.ProbeRowsOf(probeWs, masterLocal)
                .Where(r => r.Kind == "user" && r.Text.StartsWith("[Worker ", StringComparison.Ordinal))
                .Select(r => r.Text).ToList();
            var notice1 = masterNotices1.LastOrDefault() ?? "";
            var masterTurnSeq = vm.ProbeUserTurnSeq(probeWs, masterLocal);
            var toastHit1 = toastWatch.Snapshot().Any(t => t.StartsWith("Worker dev0 completed", StringComparison.Ordinal));
            var feishuBodies1 = await MwWaitFeishuBodiesAsync(feishu, "completed", 6000);
            var feishuBody1 = feishuBodies1.LastOrDefault() ?? "";
            var jsonl1 = File.Exists(Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.jsonl"))
                ? File.ReadAllText(Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.jsonl"))
                : "";
            var ackPath = Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.ack");
            var ack1 = File.Exists(ackPath) ? File.ReadAllText(ackPath).Trim() : "";
            var mw6UserEq = workerUserRows1.Count == 2 &&
                            workerUserRows1[0] == rawWorkerSlash &&
                            workerUserRows1[1] == expectedWorker1;
            var mw6AgentEq = vm.ProbeSessionAgentText(probeWs, workerLocal) == expectedWorker1;
            var mw6Feishu = feishuBody1.Contains("interactive", StringComparison.Ordinal) &&
                            feishuBody1.Contains("Coax Worker", StringComparison.Ordinal) &&
                            feishuBody1.Contains("dev0", StringComparison.Ordinal) &&
                            feishuBody1.Contains("completed", StringComparison.Ordinal);
            var mw6Notice = notice1.StartsWith(notice1Prefix, StringComparison.Ordinal) &&
                            notice1.Contains("状态: completed", StringComparison.Ordinal) &&
                            notice1.Contains("摘要: ", StringComparison.Ordinal) &&
                            notice1.Contains("变更证据: 不可用", StringComparison.Ordinal) &&
                            notice1.Contains("not a git repository", StringComparison.Ordinal) &&
                            notice1.Contains("验收提示: ", StringComparison.Ordinal) &&
                            notice1.Contains("确认后再合并到主工作区", StringComparison.Ordinal);
            var mw6JsonEvidence = jsonl1.Contains("\"evidence\":{", StringComparison.Ordinal) &&
                                  jsonl1.Contains("\"available\":false", StringComparison.Ordinal) &&
                                  jsonl1.Contains("\"acceptanceHint\":\"", StringComparison.Ordinal);
            Check("MW6/worker-send-notify",
                send1.IsError == false && send1.Structured["ok"]?.GetValue<bool>() == true &&
                send1.Structured["delivered"]?.GetValue<bool>() == true &&
                send1.Structured["queued"]?.GetValue<bool>() == false &&
                send1.Structured["timedOut"]?.GetValue<bool>() == false &&
                send1.Structured["state"]?.GetValue<string>() == "listening" && workerSummary.Length > 0 &&
                mw6UserEq && mw6AgentEq &&
                workerAssistant1.Any(t => t.Length > 0) &&
                dev0SlotAfter1 is { State: "listening", FirstPromptInjected: true } &&
                dev0SlotAfter1.LastSummary == workerSummary && dev0SlotAfter1.LastError == "" &&
                dev0EntriesAfter1 > 0 && mockNotesInDev0 &&
                mw6Notice && mw6JsonEvidence &&
                masterTurnSeq == 3 &&
                toastHit1 && mw6Feishu &&
                jsonl1.Contains("\"worker\":\"dev0\"", StringComparison.Ordinal) &&
                jsonl1.Contains("\"status\":\"completed\"", StringComparison.Ordinal) &&
                ack1 == "2",
                $"sendOk={send1.Structured["ok"]} delivered={send1.Structured["delivered"]} queued={send1.Structured["queued"]} " +
                $"timedOut={send1.Structured["timedOut"]} state={send1.Structured["state"]} summary='{Shorten(workerSummary, 60)}' " +
                $"userEq={mw6UserEq} agentEq={mw6AgentEq} expectedW='{Shorten(expectedWorker1, 100)}' " +
                $"workers='{Shorten(string.Join(" || ", workerUserRows1.Select(t => Shorten(t, 60))), 180)}' " +
                $"actualAgent='{Shorten(vm.ProbeSessionAgentText(probeWs, workerLocal), 100)}' " +
                $"assistant={workerAssistant1.Count} slot=({dev0SlotAfter1?.State},first={dev0SlotAfter1?.FirstPromptInjected},summaryEq={dev0SlotAfter1?.LastSummary == workerSummary},err='{dev0SlotAfter1?.LastError}') " +
                $"entries={dev0EntriesAfter1} notes={mockNotesInDev0} noticeOk={mw6Notice} jsonEvidence={mw6JsonEvidence} notice='{Shorten(notice1, 200)}' turnSeq={masterTurnSeq} " +
                $"toast={toastHit1} feishu={feishuBodies1.Count} feishuOk={mw6Feishu} feishuTail='{Shorten(feishuBody1.Length > 160 ? feishuBody1[^160..] : feishuBody1, 160)}' " +
                $"ack='{ack1}' jsonlOk={jsonl1.Contains("\"worker\":\"dev0\"", StringComparison.Ordinal) && jsonl1.Contains("\"status\":\"completed\"", StringComparison.Ordinal)}");
            Save();
            CopyEvidenceFile(Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.jsonl"),
                "91-master-worker-completed.notifications.jsonl");
            await EvidenceAsync("completed-notice");

            // ── MW6aa：dev* 数量变化后，Master 的斜杠命令不注入、不触发重注入判断，也不改写基线 ──
            var slashCountDir = Path.Combine(worktrees, "devslash");
            Directory.CreateDirectory(slashCountDir);
            var countWithSlashDir = MasterWorkerStore.CountDevDirectories(probeWs);
            var rawSlashAfterCount = "  /compact [mock-stop:end_turn]";
            var dispatchSlashCount = await vm.ProbeSendAsync(rawSlashAfterCount);
            await MwWaitAsync(() => vm.ProbeSessionStatusOf(probeWs, masterLocal)
                .EndsWith("|False|False", StringComparison.Ordinal), 10000);
            var cfgAfterSlashCount = MasterWorkerStore.Load(probeWs);
            var slashCountAgent = vm.ProbeSessionAgentText(probeWs, masterLocal);
            var slashCountLastUser = vm.ProbeRowsOf(probeWs, masterLocal)
                .Where(r => r.Kind == "user").Select(r => r.Text).LastOrDefault() ?? "";
            var rawReinject = "主从探针：slash 后数量变化正常重注入 [mock-stop:end_turn]";
            var expectedReinject =
                $"你作为Master管理.vscode/.wci/worktrees下共{countWithSlashDir}个工作区\n" +
                "优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n" +
                "不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。\n\n" +
                rawReinject;
            var dispatchReinject = await vm.ProbeSendAsync(rawReinject);
            await MwWaitAsync(() => vm.ProbeSessionStatusOf(probeWs, masterLocal)
                .EndsWith("|False|False", StringComparison.Ordinal), 10000);
            var cfgAfterReinject = MasterWorkerStore.Load(probeWs);
            var reinjectAgent = vm.ProbeSessionAgentText(probeWs, masterLocal);
            var reinjectLastUser = vm.ProbeRowsOf(probeWs, masterLocal)
                .Where(r => r.Kind == "user").Select(r => r.Text).LastOrDefault() ?? "";
            Check("MW6aa/master-slash-keeps-count",
                countWithSlashDir == 2 &&
                dispatchSlashCount == SendDispatchResult.Sent &&
                slashCountAgent == rawSlashAfterCount &&
                slashCountLastUser == rawSlashAfterCount &&
                cfgAfterSlashCount.MasterContextCount == 1 &&
                dispatchReinject == SendDispatchResult.Sent &&
                reinjectAgent == expectedReinject &&
                reinjectLastUser == expectedReinject &&
                cfgAfterReinject.MasterContextCount == countWithSlashDir,
                $"count={countWithSlashDir} slashDispatch={dispatchSlashCount} " +
                $"slashAgentEq={slashCountAgent == rawSlashAfterCount} slashUserEq={slashCountLastUser == rawSlashAfterCount} " +
                $"ctxAfterSlash={cfgAfterSlashCount.MasterContextCount} " +
                $"reinjectDispatch={dispatchReinject} reinjectAgentEq={reinjectAgent == expectedReinject} " +
                $"reinjectUserEq={reinjectLastUser == expectedReinject} ctxAfterReinject={cfgAfterReinject.MasterContextCount} " +
                $"actual='{Shorten(reinjectAgent, 120)}'");
            Save();
            try { Directory.Delete(slashCountDir, false); } catch (Exception) { /* 清理失败不影响断言 */ }
            MasterWorkerStore.UpdateMasterContextCount(probeWs, MasterWorkerStore.CountDevDirectories(probeWs));

            // ── MW6b：变更证据采集（git 可用 / 非 git 降级 / 文本与 JSON / 旧通知兼容） ──
            var evRepo = Path.Combine(Path.GetTempPath(), "coax-mw-evidence-" + tag);
            var evOk = true;
            var evGitErr = "";
            try
            {
                Directory.CreateDirectory(evRepo);
                var g1 = await MwGitAsync(evRepo, "init", "-q", "-b", "main");
                if (g1.ExitCode != 0) { evOk = false; evGitErr = g1.Error; }
                var g2 = await MwGitAsync(evRepo, "config", "user.email", "probe@coax.local");
                if (g2.ExitCode != 0) { evOk = false; evGitErr = g2.Error; }
                var g3 = await MwGitAsync(evRepo, "config", "user.name", "Coax Probe");
                if (g3.ExitCode != 0) { evOk = false; evGitErr = g3.Error; }
                File.WriteAllText(Path.Combine(evRepo, "a.txt"), "line1\nline2\n");
                var g4 = await MwGitAsync(evRepo, "add", "a.txt");
                if (g4.ExitCode != 0) { evOk = false; evGitErr = g4.Error; }
                var g5 = await MwGitAsync(evRepo, "commit", "-q", "-m", "initial evidence");
                if (g5.ExitCode != 0) { evOk = false; evGitErr = g5.Error; }
                File.WriteAllText(Path.Combine(evRepo, "a.txt"), "line1\nline2 changed\nline3\n");
                File.WriteAllText(Path.Combine(evRepo, "b.txt"), "new file\n");
            }
            catch (Exception ex)
            {
                evOk = false;
                evGitErr = ex.Message;
            }
            var evSw = Stopwatch.StartNew();
            var evidence = await WorkerEvidenceCollector.CaptureAsync(evRepo, "Evidence Probe", evRepo);
            evSw.Stop();
            var evNonGitSw = Stopwatch.StartNew();
            var evidenceNonGit = await WorkerEvidenceCollector.CaptureAsync(probeWs, displayName, dev0);
            evNonGitSw.Stop();
            var evidenceMissing = await WorkerEvidenceCollector.CaptureAsync(probeWs, displayName,
                Path.Combine(probeWs, "missing-dir"));
            var aEntry = evidence.Files.FirstOrDefault(f => f.Path == "a.txt");
            var bEntry = evidence.Files.FirstOrDefault(f => f.Path == "b.txt");
            var lastEntry = evidence.LastCommitFiles.FirstOrDefault();
            var evidenceNotice = new WorkerNotice
            {
                Seq = 90, Worker = "dev0", Status = "completed", Ok = true,
                Summary = "evidence summary", Evidence = evidence,
            };
            var evidenceJson = evidenceNotice.ToJson();
            var evidenceJsonText = evidenceJson.ToJsonString();
            var jsonRound = JsonNode.Parse(evidenceJsonText) is JsonObject roundObj
                ? WorkerNotice.FromJson(roundObj)
                : null;
            var evidenceText = MainWindowViewModel.ProbeBuildMasterNoticeText(evidenceNotice);
            var legacy = WorkerNotice.FromJson(new JsonObject
            {
                ["seq"] = 91,
                ["worker"] = "dev0",
                ["sessionLocalId"] = "legacy-local",
                ["sessionAgentId"] = "legacy-agent",
                ["status"] = "completed",
                ["success"] = true,
                ["summary"] = "legacy summary",
                ["finishedAt"] = 123,
            });
            var legacyText = legacy is null ? "" : MainWindowViewModel.ProbeBuildMasterNoticeText(legacy);
            MwForceDeleteTree(evRepo);
            var evRepoGone = !Directory.Exists(evRepo);
            Check("MW6b/evidence-and-legacy",
                evOk && evRepoGone && evidence.Available &&
                evidence.Workspace == "Evidence Probe" && evidence.Branch == "main" &&
                evidence.Head.Length >= 4 && evidence.LastCommit == $"{evidence.Head} initial evidence" &&
                evidence.Dirty && evidence.Files.Count == 2 &&
                aEntry is { Status: "M", Added: 2, Deleted: 1 } &&
                bEntry is { Status: "??", Added: 0, Deleted: 0 } &&
                evidence.Insertions == 2 && evidence.Deletions == 1 &&
                evidence.DiffStat == "2 files changed, 2 insertions(+), 1 deletion(-)" &&
                evidence.LastCommitFiles.Count == 1 && lastEntry is { Path: "a.txt", Added: 2, Deleted: 0 } &&
                evidence.LastCommitInsertions == 2 && evidence.LastCommitDeletions == 0 &&
                evidence.LastCommitDiffStat == "1 file changed, 2 insertions(+)" &&
                evidenceText.Contains("变更证据:\n", StringComparison.Ordinal) &&
                evidenceText.Contains("分支: main", StringComparison.Ordinal) &&
                evidenceText.Contains($"HEAD: {evidence.Head}", StringComparison.Ordinal) &&
                evidenceText.Contains("最近提交: ", StringComparison.Ordinal) &&
                evidenceText.Contains("未提交变更: 2 files changed, 2 insertions(+), 1 deletion(-)", StringComparison.Ordinal) &&
                evidenceText.Contains("M a.txt (+2 -1)", StringComparison.Ordinal) &&
                evidenceText.Contains("?? b.txt", StringComparison.Ordinal) &&
                evidenceText.Contains("最近提交变更: 1 file changed, 2 insertions(+)", StringComparison.Ordinal) &&
                evidenceText.Contains("- a.txt (+2 -0)", StringComparison.Ordinal) &&
                evidenceText.Contains("验收提示: ", StringComparison.Ordinal) &&
                evidenceText.Contains("确认后再合并到主工作区", StringComparison.Ordinal) &&
                evidenceJson["evidence"] is JsonObject &&
                evidenceJson["acceptanceHint"] is JsonValue &&
                jsonRound?.Evidence is { Available: true, Branch: "main" } roundEv &&
                roundEv.Files.Count == 2 && roundEv.LastCommitFiles.Count == 1 &&
                !evidenceNonGit.Available &&
                evidenceNonGit.Error.Contains("not a git repository", StringComparison.Ordinal) &&
                evNonGitSw.ElapsedMilliseconds < 1000 &&
                !evidenceMissing.Available &&
                evidenceMissing.Error.Contains("worker directory missing", StringComparison.Ordinal) &&
                legacy is not null && legacy.Evidence is null && legacy.Summary == "legacy summary" &&
                legacy.ToJson()["evidence"] is null &&
                legacyText.Contains("legacy summary", StringComparison.Ordinal) &&
                legacyText.Contains("验收提示: ", StringComparison.Ordinal) &&
                !legacyText.Contains("变更证据:", StringComparison.Ordinal) &&
                evidenceText.Contains("[Worker dev0 completed]", StringComparison.Ordinal) &&
                evSw.ElapsedMilliseconds < 5000,
                $"evOk={evOk}({Shorten(evGitErr, 60)}) gone={evRepoGone} available={evidence.Available} " +
                $"ws='{evidence.Workspace}' branch='{evidence.Branch}' head='{evidence.Head}' last='{evidence.LastCommit}' " +
                $"files={evidence.Files.Count} a=(status={aEntry?.Status},+{aEntry?.Added},-{aEntry?.Deleted}) " +
                $"b=(status={bEntry?.Status},+{bEntry?.Added},-{bEntry?.Deleted}) diff='{evidence.DiffStat}' " +
                $"commitFiles={evidence.LastCommitFiles.Count} commitDiff='{evidence.LastCommitDiffStat}' ms={evSw.ElapsedMilliseconds} " +
                $"nonGit=({evidenceNonGit.Available},'{evidenceNonGit.Error}',{evNonGitSw.ElapsedMilliseconds}ms) " +
                $"missing=({evidenceMissing.Available},'{evidenceMissing.Error}') " +
                $"legacy=(null={legacy is null},evNull={legacy?.Evidence is null},hint={legacyText.Contains("验收提示: ", StringComparison.Ordinal)}) " +
                $"textEvidence={evidenceText.Contains("变更证据: 可用", StringComparison.Ordinal) || evidenceText.Contains("证据:", StringComparison.Ordinal)}");
            Save();

            // ── MW7：第二条消息不再注入 Worker 身份；worker_wait 独立消费通知 ──
            var rawWorker2 = "Worker 探针：第二条消息 [mock-stop:end_turn]";
            var send2 = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = rawWorker2,
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            var workerUserRows2 = vm.ProbeRowsOf(probeWs, workerLocal).Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            await MwWaitAsync(() =>
            {
                var rows = vm.ProbeRowsOf(probeWs, masterLocal);
                var count = rows.Count(r => r.Kind == "user" && r.Text.StartsWith("[Worker ", StringComparison.Ordinal));
                var status = vm.ProbeSessionStatusOf(probeWs, masterLocal);
                return count >= 3 && status.EndsWith("|False|False", StringComparison.Ordinal);
            }, 60000);
            var waitImmediateDefault = vm.WorkerWaitImmediate;
            var wait1Start = Environment.TickCount64;
            var wait1 = await MwToolAsync(vm, probeWs, "worker_wait", new JsonObject
            {
                ["worker"] = "dev0", ["timeoutMs"] = 3000,
            });
            var wait1Ms = Environment.TickCount64 - wait1Start;
            var wait2Start = Environment.TickCount64;
            var wait2 = await MwToolAsync(vm, probeWs, "worker_wait", new JsonObject
            {
                ["worker"] = "dev0", ["timeoutMs"] = 3000,
            });
            var wait2Ms = Environment.TickCount64 - wait2Start;
            var wait3Start = Environment.TickCount64;
            var wait3 = await MwToolAsync(vm, probeWs, "worker_wait", new JsonObject
            {
                ["worker"] = "dev0", ["timeoutMs"] = 400,
            });
            var wait3Ms = Environment.TickCount64 - wait3Start;
            var seq1 = wait1.Structured["seq"] is JsonValue sv1 && sv1.TryGetValue<long>(out var s1v) ? s1v : -1;
            var seq2 = wait2.Structured["seq"] is JsonValue sv2 && sv2.TryGetValue<long>(out var s2v) ? s2v : -1;
            var cursorExists = File.Exists(Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "wait.cursor"));
            Check("MW7/worker-second-wait",
                waitImmediateDefault &&
                send2.IsError == false && send2.Structured["ok"]?.GetValue<bool>() == true &&
                send2.Structured["timedOut"]?.GetValue<bool>() == false &&
                workerUserRows2.Count == 3 && workerUserRows2[1] == expectedWorker1 &&
                workerUserRows2[2] == rawWorker2 &&
                vm.ProbeSessionAgentText(probeWs, workerLocal) == rawWorker2 &&
                wait1Ms < 500 && wait1.Structured["ok"]?.GetValue<bool>() == true &&
                wait1.Structured["worker"]?.GetValue<string>() == "dev0" &&
                wait1.Structured["status"]?.GetValue<string>() == "completed" &&
                wait2Ms < 500 && wait2.Structured["ok"]?.GetValue<bool>() == true &&
                wait2.Structured["status"]?.GetValue<string>() == "completed" &&
                seq2 > seq1 && seq1 > 0 &&
                wait3Ms < 500 &&
                wait3.Structured["ok"]?.GetValue<bool>() == false &&
                wait3.Structured["timeout"]?.GetValue<bool>() == true &&
                wait3.Structured["immediate"]?.GetValue<bool>() == true &&
                cursorExists,
                $"sendOk={send2.Structured["ok"]} timedOut={send2.Structured["timedOut"]} " +
                $"workerUsers={workerUserRows2.Count} secondEq={(workerUserRows2.Count > 2 && workerUserRows2[2] == rawWorker2)} " +
                $"agentEq={vm.ProbeSessionAgentText(probeWs, workerLocal) == rawWorker2} " +
                $"actualW2='{Shorten(workerUserRows2.LastOrDefault() ?? "", 100)}' " +
                $"wait1={(wait1Ms, wait1.Structured["ok"], wait1.Structured["worker"], wait1.Structured["status"])} " +
                $"wait2={(wait2Ms, wait2.Structured["ok"], wait2.Structured["status"])} " +
                $"seq1={seq1} seq2={seq2} wait3Ms={wait3Ms} wait3='{Shorten(wait3.Structured.ToJsonString(), 80)}' " +
                $"cursor={cursorExists} defaultImmediate={waitImmediateDefault}");
            Save();

            // ── MW7c：立即返回开关默认开启；OFF 恢复长轮询并写盘，再切回 ON ──
            var agentsConfigPath = Coax.AgentProtocol.SharedConfig.Agents.FilePath;
            bool? ReadWorkerWaitImmediateSetting()
            {
                try
                {
                    return JsonNode.Parse(File.ReadAllText(agentsConfigPath))?["masterWorker"]?["workerWaitImmediate"]
                        ?.GetValue<bool>();
                }
                catch (Exception)
                {
                    return null;
                }
            }
            async Task SetWorkerWaitImmediateAsync(bool enabled)
            {
                if (vm.WorkerWaitImmediate != enabled)
                    await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleWorkerWaitImmediateCommand.Execute(null));
                await Task.Delay(160);
            }
            await SetWorkerWaitImmediateAsync(false);
            var offState = vm.WorkerWaitImmediate;
            var offWritten = ReadWorkerWaitImmediateSetting();
            var pollStart = Environment.TickCount64;
            var poll = await MwToolAsync(vm, probeWs, "worker_wait", new JsonObject
            {
                ["worker"] = "dev0", ["timeoutMs"] = 300,
            });
            var pollMs = Environment.TickCount64 - pollStart;
            await SetWorkerWaitImmediateAsync(true);
            var onState = vm.WorkerWaitImmediate;
            var onWritten = ReadWorkerWaitImmediateSetting();
            var fastStart = Environment.TickCount64;
            var fast = await MwToolAsync(vm, probeWs, "worker_wait", new JsonObject
            {
                ["worker"] = "dev0", ["timeoutMs"] = 3000,
            });
            var fastMs = Environment.TickCount64 - fastStart;
            Check("MW7c/worker-wait-switch",
                waitImmediateDefault && !offState && offWritten == false &&
                pollMs >= 250 && poll.Structured["ok"]?.GetValue<bool>() == false &&
                poll.Structured["timeout"]?.GetValue<bool>() == true &&
                poll.Structured["immediate"] is null &&
                onState && onWritten == true &&
                fastMs < 500 && fast.Structured["ok"]?.GetValue<bool>() == false &&
                fast.Structured["timeout"]?.GetValue<bool>() == true &&
                fast.Structured["immediate"]?.GetValue<bool>() == true,
                $"default={waitImmediateDefault} off={(offState, offWritten)} pollMs={pollMs} " +
                $"poll='{Shorten(poll.Structured.ToJsonString(), 90)}' on={(onState, onWritten)} fastMs={fastMs} " +
                $"fast='{Shorten(fast.Structured.ToJsonString(), 90)}'");
            Save();

            // ── MW7b：Worker 忙碌时第二条消息入队；wait=true 等队列里的这条真正完成 ──
            var busyUsersBefore = vm.ProbeRowsOf(probeWs, workerLocal).Count(r => r.Kind == "user");
            var busyFirst = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "Worker 探针：忙碌第一轮 [mock-delay:900] [mock-stop:end_turn]",
                ["wait"] = false,
            });
            await Task.Delay(180);
            var busyMidStatus = vm.ProbeSessionStatusOf(probeWs, workerLocal);
            var queuedWait = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "Worker 探针：忙碌排队第二条 [mock-delay:650] [mock-stop:end_turn]",
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            var busyAfterWait = vm.ProbeSessionStatusOf(probeWs, workerLocal);
            var busyUsersAfter = vm.ProbeRowsOf(probeWs, workerLocal).Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var busySecondText = "Worker 探针：忙碌排队第二条 [mock-delay:650] [mock-stop:end_turn]";
            Check("MW7b/worker-busy-queue",
                busyFirst.IsError == false && busyFirst.Structured["ok"]?.GetValue<bool>() == true &&
                busyFirst.Structured["state"]?.GetValue<string>() == "running" &&
                busyMidStatus.Contains("|True|", StringComparison.Ordinal) &&
                queuedWait.IsError == false && queuedWait.Structured["ok"]?.GetValue<bool>() == true &&
                queuedWait.Structured["queued"]?.GetValue<bool>() == true &&
                queuedWait.Structured["timedOut"]?.GetValue<bool>() == false &&
                queuedWait.Structured["state"]?.GetValue<string>() == "listening" &&
                busyAfterWait.EndsWith("|False|False", StringComparison.Ordinal) &&
                busyUsersAfter.Count == busyUsersBefore + 2 &&
                busyUsersAfter[^1] == busySecondText &&
                MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0") >= seq2 + 2,
                $"first='{Shorten(busyFirst.Structured.ToJsonString(), 90)}' mid='{busyMidStatus}' " +
                $"queued='{Shorten(queuedWait.Structured.ToJsonString(), 130)}' after='{busyAfterWait}' " +
                $"users={busyUsersBefore}->{busyUsersAfter.Count} lastEq={busyUsersAfter.LastOrDefault() == busySecondText} " +
                $"latestSeq={MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0")}");
            Save();

            // ── MW8：worker_cancel 取消运行中的回合并通知 Master ──
            var cancelSend = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "Worker 探针：slow cancel 长任务",
                ["wait"] = false,
            });
            await Task.Delay(400);
            var busyBeforeCancel = vm.ProbeSessionStatusOf(probeWs, workerLocal);
            var cancelCall = await MwToolAsync(vm, probeWs, "worker_cancel", new JsonObject { ["worker"] = "dev0" });
            var cancelAgain = await MwToolAsync(vm, probeWs, "worker_cancel", new JsonObject { ["worker"] = "dev0" });
            await MwWaitAsync(() =>
            {
                var notices = vm.ProbeRowsOf(probeWs, masterLocal)
                    .Count(r => r.Kind == "user" && r.Text.StartsWith("[Worker dev0 cancelled]", StringComparison.Ordinal));
                var status = vm.ProbeSessionStatusOf(probeWs, masterLocal);
                return notices >= 1 && status.EndsWith("|False|False", StringComparison.Ordinal);
            }, 60000);
            await MwWaitAsync(() =>
            {
                var ws = vm.ProbeSessionStatusOf(probeWs, workerLocal);
                var slot = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
                return ws.EndsWith("|False|False", StringComparison.Ordinal) && slot?.State == "listening";
            }, 15000);
            var cancelledNotice = vm.ProbeRowsOf(probeWs, masterLocal)
                .Where(r => r.Kind == "user" && r.Text.StartsWith("[Worker dev0 cancelled]", StringComparison.Ordinal))
                .Select(r => r.Text).LastOrDefault() ?? "";
            var toastCancel = toastWatch.Snapshot().Any(t => t.StartsWith("Worker dev0 cancelled", StringComparison.Ordinal));
            var feishuBodiesCancel = await MwWaitFeishuBodiesAsync(feishu, "cancelled", 6000);
            var feishuCancel = feishuBodiesCancel.LastOrDefault() ?? "";
            Check("MW8/cancel",
                cancelSend.Structured["state"]?.GetValue<string>() == "running" &&
                busyBeforeCancel.Contains("|True|") &&
                cancelCall.Structured["ok"]?.GetValue<bool>() == true &&
                cancelCall.Structured["cancelled"]?.GetValue<bool>() == true &&
                cancelAgain.Structured["cancelled"]?.GetValue<bool>() == false &&
                cancelledNotice.Length > 0 &&
                cancelledNotice.Contains("状态: cancelled", StringComparison.Ordinal) &&
                MasterWorkerStore.FindSlotByName(probeWs, "dev0")?.State == "listening" &&
                toastCancel &&
                feishuBodiesCancel.Count >= 3 && feishuCancel.Contains("cancelled", StringComparison.Ordinal),
                $"sendState={cancelSend.Structured["state"]} busyBefore='{busyBeforeCancel}' " +
                $"cancel='{Shorten(cancelCall.Structured.ToJsonString(), 100)}' again='{Shorten(cancelAgain.Structured.ToJsonString(), 80)}' " +
                $"notice='{Shorten(cancelledNotice, 110)}' toast={toastCancel} feishuCount={feishuBodiesCancel.Count} " +
                $"feishuCancelHas={(feishuCancel.Contains("cancelled", StringComparison.Ordinal))}");
            Save();

            // ── MW9：Worker 失败回合同样通知（状态 failed / 槽位 error） ──
            var failSend = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "[mock-stop:error]",
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            await MwWaitAsync(() =>
            {
                var notices = vm.ProbeRowsOf(probeWs, masterLocal)
                    .Count(r => r.Kind == "user" && r.Text.StartsWith("[Worker dev0 failed]", StringComparison.Ordinal));
                var status = vm.ProbeSessionStatusOf(probeWs, masterLocal);
                return notices >= 1 && status.EndsWith("|False|False", StringComparison.Ordinal);
            }, 60000);
            var failedNotice = vm.ProbeRowsOf(probeWs, masterLocal)
                .Where(r => r.Kind == "user" && r.Text.StartsWith("[Worker dev0 failed]", StringComparison.Ordinal))
                .Select(r => r.Text).LastOrDefault() ?? "";
            var dev0SlotFail = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var listFail = await MwToolAsync(vm, probeWs, "worker_list", new JsonObject());
            var dev0FailEntry = (listFail.Structured["workers"] as JsonArray ?? [])
                .OfType<JsonObject>().FirstOrDefault(w => (string?)w["name"] == "dev0");
            var feishuBodiesFail = await MwWaitFeishuBodiesAsync(feishu, "failed", 6000);
            var feishuFail = feishuBodiesFail.LastOrDefault() ?? "";
            Check("MW9/failed",
                failSend.IsError == false &&
                failedNotice.Length > 0 && failedNotice.Contains("状态: failed", StringComparison.Ordinal) &&
                dev0SlotFail?.State == "error" &&
                dev0FailEntry is not null && (string?)dev0FailEntry["state"] == "error" &&
                toastWatch.Snapshot().Any(t => t.StartsWith("Worker dev0 failed", StringComparison.Ordinal)) &&
                feishuBodiesFail.Count >= 4 && feishuFail.Contains("failed", StringComparison.Ordinal),
                $"failSend='{Shorten(failSend.Structured.ToJsonString(), 120)}' notice='{Shorten(failedNotice, 110)}' " +
                $"slot={dev0SlotFail?.State} listState={dev0FailEntry?["state"]} feishuCount={feishuBodiesFail.Count} " +
                $"feishuHasFailed={feishuFail.Contains("failed", StringComparison.Ordinal)}");
            Save();

            // ── MW10：dev1 创建使数量 1→2 重注入；purge 删除空目录后 2→1 再重注入 ──
            var create1 = await MwToolAsync(vm, probeWs, "worker_create", new JsonObject { ["title"] = "探针 dev1" });
            var create1DirRel = (string?)create1.Structured["directory"] ?? "";
            var dev1SharedTarget10 = MwJunctionTarget(Path.Combine(dev1, "shared"));
            var dev1AssetsTarget10 = MwJunctionTarget(Path.Combine(dev1, "assets", "cache"));
            var raw4 = "主从探针：dev1 已创建 [mock-stop:end_turn]";
            var expected4 = "你作为Master管理.vscode/.wci/worktrees下共2个工作区\n优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。\n\n" + raw4;
            await vm.ProbeSendAsync(raw4);
            var masterLast4 = vm.ProbeRowsOf(probeWs, masterLocal).Where(r => r.Kind == "user").Select(r => r.Text).LastOrDefault() ?? "";
            var count4 = MasterWorkerStore.Load(probeWs).MasterContextCount;
            var deleteDev1 = await MwToolAsync(vm, probeWs, "worker_delete", new JsonObject
            {
                ["worker"] = "dev1", ["purge"] = true,
            });
            var raw5 = "主从探针：dev1 已删除 [mock-stop:end_turn]";
            var expected5 = "你作为Master管理.vscode/.wci/worktrees下共1个工作区\n优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。\n\n" + raw5;
            await vm.ProbeSendAsync(raw5);
            var masterLast5 = vm.ProbeRowsOf(probeWs, masterLocal).Where(r => r.Kind == "user").Select(r => r.Text).LastOrDefault() ?? "";
            var count5 = MasterWorkerStore.Load(probeWs).MasterContextCount;
            var namesAfterDelete1 = (await MwToolAsync(vm, probeWs, "worker_list", new JsonObject())).Structured["workers"] as JsonArray;
            Check("MW10/count-dynamic-purge",
                create1.Structured["worker"]?.GetValue<string>() == "dev1" &&
                create1DirRel == ".vscode/.wci/worktrees/dev1" &&
                MwSamePath(dev1SharedTarget10, sharedMaster) &&
                MwSamePath(dev1AssetsTarget10, assetsCacheMaster) &&
                masterLast4 == expected4 && count4 == 2 &&
                deleteDev1.Structured["ok"]?.GetValue<bool>() == true &&
                deleteDev1.Structured["directoryRemoved"]?.GetValue<bool>() == true &&
                !Directory.Exists(dev1) &&
                File.Exists(Path.Combine(sharedMaster, "shared.txt")) &&
                masterLast5 == expected5 && count5 == 1 &&
                (namesAfterDelete1?.Any(n => (string?)n?["name"] == "dev1") == false),
                $"create1='{Shorten(create1.Structured.ToJsonString(), 100)}' " +
                $"sharedTarget='{dev1SharedTarget10}' assetsTarget='{dev1AssetsTarget10}' " +
                $"last4='{Shorten(masterLast4, 80)}' count4={count4} delete1='{Shorten(deleteDev1.Structured.ToJsonString(), 100)}' " +
                $"last5='{Shorten(masterLast5, 80)}' count5={count5} dev1Gone={!Directory.Exists(dev1)} " +
                $"masterShared={File.Exists(Path.Combine(sharedMaster, "shared.txt"))}");
            Save();

            // ── MW11：Worker 会话可被发现（槽位目录），关闭标签后从历史重新打开回绑 dev0 ──
            var seeded = MwSeedSummary(dev0, workerSessionId, "探针 Worker 历史", seededSummaryDirs);
            var diskFound = SessionDiscovery.FindSession(workerSessionId, probeWs);
            var listFound = SessionDiscovery.ReadAll(probeWs).Any(s => s.SessionId == workerSessionId);
            var diskCwdOk = diskFound?.Cwd is { Length: > 0 } dcwd &&
                            GrokSessionDisk.SameSessionCwd(dcwd, dev0);
            var closed = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeCloseSession(workerLocal));
            var workerClosed = await MwWaitAsync(() => vm.ProbeRowCount(workerLocal) < 0 &&
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.LocalId == workerLocal) == false, 15000);
            var slotAfterClose = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            await Dispatcher.UIThread.InvokeAsync(() => { _ = vm.ProbeOpenSessionByIdAsync(workerSessionId); });
            reopenedLocal = await vm.ProbeWaitSessionByAgentIdAsync(probeWs, workerSessionId, 60000);
            var reopenedInfo = reopenedLocal.Length > 0 ? vm.ProbeSessionSlotInfo(probeWs, reopenedLocal) : "<missing>";
            var reopenedBadge = reopenedLocal.Length > 0 ? vm.ProbeSlotBadgeOf(reopenedLocal) : "";
            var slotAfterReopen = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var reopenedRuntime = vm.ProbeWorkspaceAt(probeWs)?.Sessions
                .FirstOrDefault(r => r.LocalId == reopenedLocal);
            reopenedSessionId = reopenedRuntime?.SessionId ?? "";
            Check("MW11/history-reopen",
                seeded != null && diskFound is not null && diskCwdOk && listFound &&
                closed && workerClosed &&
                slotAfterClose is { Role: "worker" } && slotAfterClose.SessionLocalId.Length == 0 &&
                Directory.Exists(dev0) &&
                reopenedLocal.Length > 0 && reopenedSessionId == workerSessionId &&
                reopenedInfo.Contains("role=worker") && reopenedInfo.Contains("slot=dev0") &&
                reopenedInfo.Contains($"exec={dev0}") && reopenedInfo.Contains($"sessionCwd={dev0}") &&
                reopenedBadge == "dev0" &&
                slotAfterReopen is { Role: "worker" } && slotAfterReopen.SessionLocalId == reopenedLocal &&
                slotAfterReopen.SessionAgentId == workerSessionId,
                $"seeded={seeded != null} found={diskFound is not null} cwdOk={diskCwdOk} listFound={listFound} " +
                $"closed={closed} workerClosed={workerClosed} slotAfterClose=({slotAfterClose?.Role},{slotAfterClose?.SessionLocalId}) " +
                $"reopened='{reopenedLocal}' id='{reopenedSessionId}' expect='{workerSessionId}' " +
                $"badge='{reopenedBadge}' info='{reopenedInfo}' " +
                $"slotAfterReopen=({slotAfterReopen?.SessionLocalId},{slotAfterReopen?.SessionAgentId})");
            Save();

            // ── MW12：非空目录拒绝 purge；默认删除释放槽位并保留目录 ──
            var purgeBusy = await MwToolAsync(vm, probeWs, "worker_delete", new JsonObject
            {
                ["worker"] = "dev0", ["purge"] = true,
            });
            var dev0StillExists = Directory.Exists(dev0);
            var slotStillThere = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var deleteDefault = await MwToolAsync(vm, probeWs, "worker_delete", new JsonObject
            {
                ["worker"] = "dev0", ["purge"] = false,
            });
            var workerDeleted = await MwWaitAsync(() =>
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.SessionId == workerSessionId) == false, 15000);
            var listAfterDelete = await MwToolAsync(vm, probeWs, "worker_list", new JsonObject());
            var namesAfterDelete = (listAfterDelete.Structured["workers"] as JsonArray ?? [])
                .Select(w => (string?)w?["name"] ?? "").ToList();
            Check("MW12/delete",
                purgeBusy.Structured["ok"]?.GetValue<bool>() == false &&
                purgeBusy.Structured["error"]?.GetValue<string>() == "PURGE_NOT_EMPTY" &&
                dev0StillExists && slotStillThere is not null &&
                deleteDefault.IsError == false &&
                deleteDefault.Structured["ok"]?.GetValue<bool>() == true &&
                deleteDefault.Structured["directoryRemoved"]?.GetValue<bool>() == false &&
                MasterWorkerStore.FindSlotByName(probeWs, "dev0") is null &&
                Directory.Exists(dev0) && workerDeleted &&
                namesAfterDelete.SequenceEqual(new[] { "master" }),
                $"purgeBusy='{Shorten(purgeBusy.Structured.ToJsonString(), 100)}' dirExists={dev0StillExists} " +
                $"slotStill={slotStillThere is not null} deleteDefault='{Shorten(deleteDefault.Structured.ToJsonString(), 100)}' " +
                $"dirKept={Directory.Exists(dev0)} workerDeleted={workerDeleted} names=[{string.Join(',', namesAfterDelete)}]");
            Save();

            // ── MW12b：默认删除后保留的孤儿 dev0 目录，被下一次自动路由复用 ──
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(masterLocal));
            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(60000);
            var orphanLocal = vm.ProbeActiveLocalId;
            var orphanInfo = orphanLocal.Length > 0 ? vm.ProbeSessionSlotInfo(probeWs, orphanLocal) : "<missing>";
            var orphanBadge = orphanLocal.Length > 0 ? vm.ProbeSlotBadgeOf(orphanLocal) : "";
            var orphanSlot = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var orphanDirExists = Directory.Exists(dev0);
            var orphanClosed = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeCloseSession(orphanLocal));
            var orphanRemoved = await MwWaitAsync(() => vm.ProbeRowCount(orphanLocal) < 0 &&
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.LocalId == orphanLocal) == false, 15000);
            var orphanSlotAfterClose = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            Check("MW12b/orphan-reuse",
                orphanLocal.Length > 0 && orphanLocal != masterLocal &&
                orphanInfo.Contains("role=worker") && orphanInfo.Contains("slot=dev0") &&
                orphanInfo.Contains($"exec={dev0}") && orphanInfo.Contains($"sessionCwd={dev0}") &&
                orphanBadge == "dev0" && orphanDirExists &&
                orphanSlot is { Role: "worker" } && orphanSlot.SessionLocalId == orphanLocal &&
                orphanClosed && orphanRemoved &&
                orphanSlotAfterClose is { Role: "worker" } &&
                orphanSlotAfterClose.SessionLocalId.Length == 0 && orphanSlotAfterClose.SessionAgentId.Length == 0,
                $"local='{orphanLocal}' badge='{orphanBadge}' info='{orphanInfo}' " +
                $"slot=(role={orphanSlot?.Role},local={orphanSlot?.SessionLocalId}) dir={orphanDirExists} " +
                $"closed={orphanClosed}/{orphanRemoved} after=(role={orphanSlotAfterClose?.Role},local='{orphanSlotAfterClose?.SessionLocalId}')");
            Save();

            // ── MW12c：关闭 Master 标签释放槽位，从历史重开按 masterHistoryIds 回到 Master 槽 ──
            vm.ProbeActivate(masterLocal);
            var masterCloseReq = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeCloseSession(masterLocal));
            var masterClosedOk = await MwWaitAsync(() => vm.ProbeRowCount(masterLocal) < 0 &&
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.LocalId == masterLocal) == false &&
                vm.ProbeActiveLocalId.Length == 0, 15000);
            var masterSlotAfterClose = MasterWorkerStore.FindSlotByName(probeWs, "master");
            await Dispatcher.UIThread.InvokeAsync(() => { _ = vm.ProbeOpenSessionByIdAsync(masterSessionId); });
            var reopenedMasterLocal = await vm.ProbeWaitSessionByAgentIdAsync(probeWs, masterSessionId, 60000);
            var reopenedMasterInfo = reopenedMasterLocal.Length > 0
                ? vm.ProbeSessionSlotInfo(probeWs, reopenedMasterLocal) : "<missing>";
            var reopenedMasterBadge = reopenedMasterLocal.Length > 0 ? vm.ProbeSlotBadgeOf(reopenedMasterLocal) : "";
            var masterSlotReopened = MasterWorkerStore.FindSlotByName(probeWs, "master");
            Check("MW12c/master-history-reopen",
                masterCloseReq && masterClosedOk &&
                masterSlotAfterClose is { Role: "master" } &&
                masterSlotAfterClose.SessionLocalId.Length == 0 && masterSlotAfterClose.SessionAgentId.Length == 0 &&
                reopenedMasterLocal.Length > 0 &&
                reopenedMasterInfo.Contains("role=master") && reopenedMasterInfo.Contains("slot=master") &&
                reopenedMasterInfo.Contains($"exec={probeWs}") && reopenedMasterInfo.Contains($"sessionCwd={probeWs}") &&
                reopenedMasterBadge == "Master" &&
                masterSlotReopened is { Role: "master" } &&
                masterSlotReopened.SessionLocalId == reopenedMasterLocal &&
                masterSlotReopened.SessionAgentId == masterSessionId &&
                MasterWorkerStore.Load(probeWs).MasterHistoryIds.Contains(masterSessionId, StringComparer.Ordinal),
                $"close={masterCloseReq}/{masterClosedOk} slotAfterClose=(role={masterSlotAfterClose?.Role},local='{masterSlotAfterClose?.SessionLocalId}') " +
                $"reopened='{reopenedMasterLocal}' badge='{reopenedMasterBadge}' info='{reopenedMasterInfo}' " +
                $"slotAfter=(role={masterSlotReopened?.Role},local='{masterSlotReopened?.SessionLocalId}',agent='{masterSlotReopened?.SessionAgentId}') " +
                $"history=[{string.Join(',', MasterWorkerStore.Load(probeWs).MasterHistoryIds)}]");
            Save();
            masterLocal = reopenedMasterLocal;

            // ── MW12d：Master 不存在时 Worker 完成通知留盘；模拟重启后新建 Master 自动补投 ──
            vm.ProbeActivate(masterLocal);
            var preRestartMasterClose = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeCloseSession(masterLocal));
            var preRestartMasterGone = await MwWaitAsync(() => vm.ProbeRowCount(masterLocal) < 0 &&
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.LocalId == masterLocal) == false &&
                vm.ProbeActiveLocalId.Length == 0, 15000);
            var noMasterNotice = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "Worker 探针：无 Master 时完成 [mock-stop:end_turn]",
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            var workerSlotRestart = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var noticeSeqBeforeReset = MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0");
            var noticeFileBeforeReset = Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.jsonl");
            var persistedBeforeReset = File.Exists(noticeFileBeforeReset) &&
                                       File.ReadAllText(noticeFileBeforeReset).Contains("\"worker\":\"dev0\"", StringComparison.Ordinal);
            MasterWorkerCoordinator.ResetForProbe(probeWs);
            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(60000);
            var restartMasterLocal = vm.ProbeActiveLocalId;
            var restartMasterInfo = restartMasterLocal.Length > 0
                ? vm.ProbeSessionSlotInfo(probeWs, restartMasterLocal) : "<missing>";
            var restartMasterBadge = restartMasterLocal.Length > 0 ? vm.ProbeSlotBadgeOf(restartMasterLocal) : "";
            await MwWaitAsync(() =>
            {
                var rows = vm.ProbeRowsOf(probeWs, restartMasterLocal);
                var hit = rows.Any(r => r.Kind == "user" &&
                    r.Text.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal));
                var status = vm.ProbeSessionStatusOf(probeWs, restartMasterLocal);
                return hit && status.EndsWith("|False|False", StringComparison.Ordinal);
            }, 60000);
            var restartNotice = vm.ProbeRowsOf(probeWs, restartMasterLocal)
                .Where(r => r.Kind == "user" && r.Text.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal))
                .Select(r => r.Text).LastOrDefault() ?? "";
            var ackPathRestart = Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.ack");
            var ackRestart = File.Exists(ackPathRestart) ? File.ReadAllText(ackPathRestart).Trim() : "";
            var restartWorkerSlot = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var restartMasterSlot = MasterWorkerStore.FindSlotByName(probeWs, "master");
            Check("MW12d/no-master-restart-redeliver",
                preRestartMasterClose && preRestartMasterGone &&
                noMasterNotice.IsError == false && noMasterNotice.Structured["ok"]?.GetValue<bool>() == true &&
                noMasterNotice.Structured["state"]?.GetValue<string>() == "listening" &&
                workerSlotRestart is { Role: "worker", State: "listening" } &&
                workerSlotRestart.SessionLocalId.Length > 0 &&
                noticeSeqBeforeReset >= 1 && persistedBeforeReset &&
                restartMasterLocal.Length > 0 && restartMasterLocal != masterSessionId &&
                restartMasterInfo.Contains("role=master") && restartMasterInfo.Contains("slot=master") &&
                restartMasterBadge == "Master" &&
                restartMasterSlot is { Role: "master" } && restartMasterSlot.SessionLocalId == restartMasterLocal &&
                restartNotice.Contains("状态: completed", StringComparison.Ordinal) &&
                ackRestart == noticeSeqBeforeReset.ToString() &&
                restartWorkerSlot is { State: "listening" },
                $"close={preRestartMasterClose}/{preRestartMasterGone} workerResurrect='{Shorten(noMasterNotice.Structured.ToJsonString(), 100)}' " +
                $"slot=({workerSlotRestart?.Role},{workerSlotRestart?.State},local='{workerSlotRestart?.SessionLocalId}') seq={noticeSeqBeforeReset} " +
                $"persisted={persistedBeforeReset} newMaster='{restartMasterLocal}' badge='{restartMasterBadge}' info='{Shorten(restartMasterInfo, 130)}' " +
                $"notice='{Shorten(restartNotice, 100)}' ack='{ackRestart}' workerState={restartWorkerSlot?.State}");
            Save();
            masterLocal = restartMasterLocal;
            workerLocal = restartWorkerSlot?.SessionLocalId ?? workerLocal;

            // ── MW12e：重启后新建的 Master 首条消息是斜杠命令时不注入、不消耗首次注入；下一条普通消息才注入 ──
            var rawRestartSlash = "  /compact [mock-stop:end_turn]";
            var ctxBeforeRestartSlash = MasterWorkerStore.Load(probeWs).MasterContextCount;
            var dispatchRestartSlash = await vm.ProbeSendAsync(rawRestartSlash);
            await MwWaitAsync(() => vm.ProbeSessionStatusOf(probeWs, restartMasterLocal)
                .EndsWith("|False|False", StringComparison.Ordinal), 10000);
            var restartSlashRows = vm.ProbeRowsOf(probeWs, restartMasterLocal);
            var restartSlashUsers = restartSlashRows.Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var cfgAfterRestartSlash = MasterWorkerStore.Load(probeWs);
            var restartSlotAfterSlash = cfgAfterRestartSlash.Slots.FirstOrDefault(s => s.Name == "master");
            var restartSlashAgent = vm.ProbeSessionAgentText(probeWs, restartMasterLocal);
            Check("MW12e/slash-first-no-inject",
                dispatchRestartSlash == SendDispatchResult.Sent &&
                restartSlashAgent == rawRestartSlash &&
                restartSlashUsers.Count >= 1 && restartSlashUsers[^1] == rawRestartSlash &&
                restartSlotAfterSlash is { Role: "master", FirstPromptInjected: false } &&
                cfgAfterRestartSlash.MasterContextCount == ctxBeforeRestartSlash &&
                !restartSlashUsers.Any(t => t.Contains("你作为Master管理", StringComparison.Ordinal)),
                $"dispatch={dispatchRestartSlash} agentEq={restartSlashAgent == rawRestartSlash} " +
                $"agent='{Shorten(restartSlashAgent, 100)}' lastUserEq={restartSlashUsers.LastOrDefault() == rawRestartSlash} " +
                $"firstInjected={restartSlotAfterSlash?.FirstPromptInjected} " +
                $"ctx={ctxBeforeRestartSlash}->{cfgAfterRestartSlash.MasterContextCount} users={restartSlashUsers.Count}");
            Save();

            // ── MW12e2：斜杠后普通首条用户消息必带工作区数量注入（不因前任 Master 注入过而跳过） ──
            var rawRestartMaster = "主从探针：重启后新 Master 首条消息 [mock-stop:end_turn]";
            var countForRestartMaster = MasterWorkerStore.CountDevDirectories(probeWs);
            var expectedRestartMaster = $"你作为Master管理.vscode/.wci/worktrees下共{countForRestartMaster}个工作区\n优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。\n\n" + rawRestartMaster;
            var dispatchRestartMaster = await vm.ProbeSendAsync(rawRestartMaster);
            var restartMasterRows = vm.ProbeRowsOf(probeWs, restartMasterLocal);
            var restartMasterUsers = restartMasterRows.Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var cfgAfterRestartMaster = MasterWorkerStore.Load(probeWs);
            var restartMasterSlotAfterSend = cfgAfterRestartMaster.Slots.FirstOrDefault(s => s.Name == "master");
            Check("MW12e/new-master-first-inject",
                countForRestartMaster >= 1 &&
                dispatchRestartMaster == SendDispatchResult.Sent &&
                vm.ProbeSessionAgentText(probeWs, restartMasterLocal) == expectedRestartMaster &&
                restartMasterUsers.Count >= 2 &&
                restartMasterUsers[^1] == expectedRestartMaster &&
                restartMasterSlotAfterSend is { FirstPromptInjected: true } &&
                cfgAfterRestartMaster.MasterContextCount == countForRestartMaster,
                $"count={countForRestartMaster} dispatch={dispatchRestartMaster} " +
                $"agentEq={vm.ProbeSessionAgentText(probeWs, restartMasterLocal) == expectedRestartMaster} " +
                $"users={restartMasterUsers.Count} lastEq={restartMasterUsers.LastOrDefault() == expectedRestartMaster} " +
                $"last='{Shorten(restartMasterUsers.LastOrDefault() ?? "", 120)}' " +
                $"firstInjected={restartMasterSlotAfterSend?.FirstPromptInjected} ctxCount={cfgAfterRestartMaster.MasterContextCount}");
            Save();

            // ── MW12f：Master 忙碌时 Worker 完成通知保留待投递（不提前 ack），慢回合结束后送达 ──
            var noticesBeforeBusy = vm.ProbeRowsOf(probeWs, restartMasterLocal)
                .Count(r => r.Kind == "user" && r.Text.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal));
            var ackPathBusy = Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.ack");
            var ackBeforeBusy = File.Exists(ackPathBusy) ? File.ReadAllText(ackPathBusy).Trim() : "";
            var slowMasterTurn = vm.ProbeSendAsync("主从探针：Master 忙碌回合 [mock-delay:2000] [mock-stop:end_turn]");
            var masterBusySeen = await MwWaitAsync(() =>
                vm.ProbeSessionStatusOf(probeWs, restartMasterLocal).Contains("|True|", StringComparison.Ordinal), 5000);
            var busyNoticeSend = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "Worker 探针：Master 忙碌时完成 [mock-stop:end_turn]",
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            // 通知已落盘但 Master 仍在慢回合里：尚未送达前 ack 不得推进，关闭/重启 Master 也不会丢。
            var masterStillBusyAtAckCheck = vm.ProbeSessionStatusOf(probeWs, restartMasterLocal)
                .Contains("|True|", StringComparison.Ordinal);
            var ackDuringBusy = File.Exists(ackPathBusy) ? File.ReadAllText(ackPathBusy).Trim() : "";
            await slowMasterTurn;
            var busyNoticeArrived = await MwWaitAsync(() =>
            {
                var rows = vm.ProbeRowsOf(probeWs, restartMasterLocal);
                var count = rows.Count(r => r.Kind == "user" &&
                    r.Text.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal));
                var status = vm.ProbeSessionStatusOf(probeWs, restartMasterLocal);
                return count > noticesBeforeBusy && status.EndsWith("|False|False", StringComparison.Ordinal);
            }, 30000);
            await MwWaitAsync(() =>
            {
                var ack = File.Exists(ackPathBusy) ? File.ReadAllText(ackPathBusy).Trim() : "";
                return ack != ackDuringBusy;
            }, 5000);
            var ackAfterBusy = File.Exists(ackPathBusy) ? File.ReadAllText(ackPathBusy).Trim() : "";
            var noticesAfterBusy = vm.ProbeRowsOf(probeWs, restartMasterLocal)
                .Count(r => r.Kind == "user" && r.Text.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal));
            Check("MW12f/master-busy-notice-pending",
                masterBusySeen && masterStillBusyAtAckCheck &&
                ackDuringBusy == ackBeforeBusy &&
                busyNoticeSend.IsError == false && busyNoticeSend.Structured["ok"]?.GetValue<bool>() == true &&
                busyNoticeSend.Structured["state"]?.GetValue<string>() == "listening" &&
                busyNoticeArrived && noticesAfterBusy == noticesBeforeBusy + 1 &&
                ackAfterBusy != ackBeforeBusy &&
                vm.ProbeSessionStatusOf(probeWs, restartMasterLocal).EndsWith("|False|False", StringComparison.Ordinal),
                $"busySeen={masterBusySeen}/{masterStillBusyAtAckCheck} ack={ackBeforeBusy}->{ackDuringBusy}->{ackAfterBusy} " +
                $"send='{Shorten(busyNoticeSend.Structured.ToJsonString(), 110)}' " +
                $"arrived={busyNoticeArrived} notices={noticesBeforeBusy}->{noticesAfterBusy} " +
                $"masterStatus='{vm.ProbeSessionStatusOf(probeWs, restartMasterLocal)}'");
            Save();

            // ── MW12i：Master 输入框已有未发送草稿时，Worker 完成通知注入保留草稿、送达 Master 且不污染输入历史 ──
            var draftNoticeText = "主从探针：Master 未发送草稿-" + tag;
            var draftBefore = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.ProbeActivate(restartMasterLocal);
                vm.InputText = draftNoticeText;
                var runtime = vm.ProbeWorkspaceAt(probeWs)?.Sessions
                    .FirstOrDefault(r => r.LocalId == restartMasterLocal);
                return new
                {
                    Active = vm.ProbeActiveLocalId,
                    Surface = vm.ChatSurface?.LocalId ?? "",
                    Input = vm.InputText,
                    BoxText = this.FindControl<TextBox>("ComposerInput")?.Text ?? "<missing>",
                    Draft = runtime?.DraftText ?? "",
                    HistoryCount = vm.InputHistory.Count,
                    HistoryText = string.Join("\u001f", vm.InputHistory.Entries),
                };
            });
            var noticeCountBeforeDraft = vm.ProbeRowsOf(probeWs, restartMasterLocal)
                .Count(r => r.Kind == "user" &&
                    r.Text.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal));
            var noticeSeqBeforeDraft = MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0");
            var ackPathDraft = Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.ack");
            var ackBeforeDraft = File.Exists(ackPathDraft) ? File.ReadAllText(ackPathDraft).Trim() : "";
            var draftNoticeSend = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "Worker 探针：Master 草稿存在时完成 [mock-stop:end_turn]",
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            var draftNoticeArrived = await MwWaitAsync(() =>
            {
                var rows = vm.ProbeRowsOf(probeWs, restartMasterLocal);
                var count = rows.Count(r => r.Kind == "user" &&
                    r.Text.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal));
                var status = vm.ProbeSessionStatusOf(probeWs, restartMasterLocal);
                return count > noticeCountBeforeDraft &&
                       status.EndsWith("|False|False", StringComparison.Ordinal);
            }, 30000);
            var ackAdvancedDraft = await MwWaitAsync(() =>
            {
                var ack = File.Exists(ackPathDraft) ? File.ReadAllText(ackPathDraft).Trim() : "";
                return ack.Length > 0 && ack != ackBeforeDraft &&
                       ack == MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0").ToString();
            }, 5000);
            await Task.Delay(150);
            var draftAfter = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var runtime = vm.ProbeWorkspaceAt(probeWs)?.Sessions
                    .FirstOrDefault(r => r.LocalId == restartMasterLocal);
                return new
                {
                    Active = vm.ProbeActiveLocalId,
                    Surface = vm.ChatSurface?.LocalId ?? "",
                    Input = vm.InputText,
                    BoxText = this.FindControl<TextBox>("ComposerInput")?.Text ?? "<missing>",
                    Draft = runtime?.DraftText ?? "",
                    HistoryCount = vm.InputHistory.Count,
                    HistoryText = string.Join("\u001f", vm.InputHistory.Entries),
                };
            });
            var draftNoticeRows = vm.ProbeRowsOf(probeWs, restartMasterLocal)
                .Where(r => r.Kind == "user" && r.Text.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal))
                .Select(r => r.Text).ToList();
            var draftNoticeRow = draftNoticeRows.LastOrDefault() ?? "";
            var draftNoticeAgent = vm.ProbeSessionAgentText(probeWs, restartMasterLocal);
            var noticeSeqAfterDraft = MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0");
            var ackAfterDraft = File.Exists(ackPathDraft) ? File.ReadAllText(ackPathDraft).Trim() : "";
            Check("MW12i/master-draft-preserved-on-notice",
                draftBefore.Active == restartMasterLocal &&
                draftBefore.Surface == restartMasterLocal &&
                draftBefore.Input == draftNoticeText && draftBefore.Draft == draftNoticeText &&
                draftNoticeSend.IsError == false &&
                draftNoticeSend.Structured["ok"]?.GetValue<bool>() == true &&
                draftNoticeSend.Structured["state"]?.GetValue<string>() == "listening" &&
                draftNoticeArrived &&
                draftNoticeRows.Count == noticeCountBeforeDraft + 1 &&
                draftNoticeRow.StartsWith("[Worker dev0 completed]", StringComparison.Ordinal) &&
                draftNoticeAgent == draftNoticeRow &&
                draftAfter.Active == restartMasterLocal &&
                draftAfter.Surface == restartMasterLocal &&
                draftAfter.Input == draftNoticeText &&
                draftAfter.BoxText == draftNoticeText &&
                draftAfter.Draft == draftNoticeText &&
                !draftAfter.HistoryText.Contains("[Worker dev0 completed]", StringComparison.Ordinal) &&
                noticeSeqAfterDraft == noticeSeqBeforeDraft + 1 &&
                ackAdvancedDraft && ackAfterDraft == noticeSeqAfterDraft.ToString() &&
                vm.ProbeSessionStatusOf(probeWs, restartMasterLocal).EndsWith("|False|False", StringComparison.Ordinal),
                $"draftActive={draftBefore.Active}/{draftBefore.Surface} " +
                $"before=(inputEq={draftBefore.Input == draftNoticeText},draftEq={draftBefore.Draft == draftNoticeText},history={draftBefore.HistoryCount}) " +
                $"after=(active={draftAfter.Active},surface={draftAfter.Surface},input='{Shorten(draftAfter.Input, 60)}',box='{Shorten(draftAfter.BoxText, 60)}',draft='{Shorten(draftAfter.Draft, 60)}'," +
                $"inputEq={draftAfter.Input == draftNoticeText},boxEq={draftAfter.BoxText == draftNoticeText},draftEq={draftAfter.Draft == draftNoticeText}," +
                $"history={draftAfter.HistoryCount},historyHasNotice={draftAfter.HistoryText.Contains("[Worker dev0 completed]", StringComparison.Ordinal)}) " +
                $"sendOk={draftNoticeSend.Structured["ok"]} state={draftNoticeSend.Structured["state"]} arrived={draftNoticeArrived} " +
                $"notices={noticeCountBeforeDraft}->{draftNoticeRows.Count} seq={noticeSeqBeforeDraft}->{noticeSeqAfterDraft} " +
                $"ack={ackBeforeDraft}->{ackAfterDraft} ackAdvanced={ackAdvancedDraft} " +
                $"agentEqRow={draftNoticeAgent == draftNoticeRow} row='{Shorten(draftNoticeRow, 90)}' agent='{Shorten(draftNoticeAgent, 90)}'");
            Save();

            // ── MW12j：排队消息取得回合槽即出队并刷新排队条；编辑 / 取消 / 忙碌拒绝保留 / 多条顺序 ──
            var queueWorkerLocal = MasterWorkerStore.FindSlotByName(probeWs, "dev0")?.SessionLocalId ?? workerLocal;
            var queueNoticeSeqBase = MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0");
            var queueAckPath = Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.ack");
            // 先让 Master 保持忙碌，阻塞 Worker 完成通知投递，避免通知回合的 mock 交互把活动视图切回 Master。
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(restartMasterLocal));
            var queueMasterBlocker = "排队探针：Master 占用-" + tag + " [mock-delay:14000] [mock-stop:end_turn]";
            var queueMasterBlockerTask = vm.ProbeSendAsync(queueMasterBlocker);
            var queueMasterBusy = await MwWaitAsync(() =>
                vm.ProbeActiveLocalId == restartMasterLocal &&
                vm.ProbeSessionStatusOf(probeWs, restartMasterLocal).Contains("|True|", StringComparison.Ordinal) &&
                vm.ProbeRowsOf(probeWs, restartMasterLocal)
                    .Any(r => r.Kind == "user" && r.Text == queueMasterBlocker), 5000);
            var queueReady = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var activated = queueWorkerLocal.Length > 0 && vm.ProbeActivate(queueWorkerLocal);
                vm.InputText = "";
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return new
                {
                    Activated = activated,
                    Active = vm.ProbeActiveLocalId,
                    Idle = rt is { Busy: false },
                    QueueCount = rt?.Queue.Count ?? -1,
                    ComposerCount = vm.QueuedMessages.Count,
                    Visible = vm.QueuedVisible,
                };
            });
            var queueSlowText = "排队探针：占用回合-" + tag + " [mock-delay:3500] [mock-stop:end_turn]";
            var queueSlowTask = vm.ProbeSendAsync(queueSlowText);
            var queueSlowBusy = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return rt is { Busy: true } && vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Any(r => r.Kind == "user" && r.Text == queueSlowText);
            }, 10000);
            var queue1Raw = "排队探针：第一条-" + tag + " [mock-delay:2200] [mock-stop:end_turn]";
            var queue1Edited = "排队探针：第一条已编辑-" + tag + " [mock-delay:2200] [mock-stop:end_turn]";
            var queue2Text = "排队探针：第二条-" + tag + " [mock-delay:2200] [mock-stop:end_turn]";
            var queue3Text = "排队探针：第三条已取消-" + tag + " [mock-stop:end_turn]";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = queue1Raw;
                vm.SendCommand.Execute(null);
                vm.InputText = queue2Text;
                vm.SendCommand.Execute(null);
            });
            var queueTwoReady = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return rt is not null && rt.Queue.Count == 2 && vm.QueuedMessages.Count == 2 && vm.QueuedVisible;
            }, 5000);
            var queueTwo = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return new
                {
                    QueueCount = rt?.Queue.Count ?? -1,
                    ComposerCount = vm.QueuedMessages.Count,
                    Visible = vm.QueuedVisible,
                    CountText = vm.QueuedCountText,
                    Order = string.Join("|", rt?.Queue.Select(m => m.Text) ?? []),
                    SameCollection = rt is not null && ReferenceEquals(vm.QueuedMessages, rt.Queue),
                };
            });
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = queue3Text;
                vm.SendCommand.Execute(null);
            });
            var queueThreeReady = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return rt is not null && rt.Queue.Count == 3 &&
                       vm.QueuedCountText.Contains("· 3", StringComparison.Ordinal);
            }, 5000);
            var queueEditCancel = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                if (rt is null || rt.Queue.Count < 3) return "<missing>";
                var first = rt.Queue[0];
                first.ToggleEditCommand.Execute(null);
                var editing = first.Editing && first.ToggleText == "Done";
                first.Text = queue1Edited;
                first.ToggleEditCommand.Execute(null);
                var edited = !first.Editing && first.ToggleText == "Edit" && first.Text == queue1Edited;
                var third = rt.Queue[2];
                third.RemoveCommand.Execute(null);
                return $"editing={editing} edited={edited} count={rt.Queue.Count} visible={vm.QueuedVisible} " +
                       $"text='{vm.QueuedCountText}' order='{string.Join("|", rt.Queue.Select(m => m.Text))}'";
            });
            var queueEditCancelExpected =
                $"editing=True edited=True count=2 visible=True " +
                $"text='Queued (sent one by one after this turn) · 2' order='{queue1Edited}|{queue2Text}'";
            // 忙碌竞态 / 失败被拒：同一队列发送入口不得误删仍在队首的消息；慢回合结束后必须成功重试。
            var queueRetainRt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
            var queueRetainHead = queueRetainRt is { Queue.Count: > 0 } ? queueRetainRt.Queue[0] : null;
            var queueRetainSent = queueRetainRt is not null && queueRetainHead is not null
                ? await vm.SendQueuedAsync(queueRetainRt, queueRetainHead)
                : true;
            var queueRetain = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return new
                {
                    Sent = queueRetainSent,
                    Count = rt?.Queue.Count ?? -1,
                    HeadSame = rt is { Queue.Count: > 0 } && ReferenceEquals(rt.Queue[0], queueRetainHead),
                    Visible = vm.QueuedVisible,
                    Text = vm.QueuedCountText,
                    Head = rt is { Queue.Count: > 0 } ? rt.Queue[0].Text : "",
                };
            });
            var queueSlowSent = await queueSlowTask;
            var queue1Running = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var users = vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return rt is { Busy: true } && users.Contains(queue1Edited);
            }, 10000);
            var queue1During = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var users = vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return new
                {
                    Busy = rt?.Busy == true,
                    QueueCount = rt?.Queue.Count ?? -1,
                    Head = rt is { Queue.Count: > 0 } ? rt.Queue[0].Text : "",
                    ComposerCount = vm.QueuedMessages.Count,
                    Visible = vm.QueuedVisible,
                    CountText = vm.QueuedCountText,
                    Q1Rows = users.Count(u => u == queue1Edited),
                    Q2Rows = users.Count(u => u == queue2Text),
                };
            });
            var queue2Running = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var users = vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return rt is { Busy: true } && users.Contains(queue2Text);
            }, 10000);
            var queue2During = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var users = vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return new
                {
                    Busy = rt?.Busy == true,
                    QueueCount = rt?.Queue.Count ?? -1,
                    ComposerCount = vm.QueuedMessages.Count,
                    Visible = vm.QueuedVisible,
                    CountText = vm.QueuedCountText,
                    Q1Rows = users.Count(u => u == queue1Edited),
                    Q2Rows = users.Count(u => u == queue2Text),
                };
            });
            var queueDrained = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var users = vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return rt is { Busy: false } && rt.Queue.Count == 0 &&
                       vm.QueuedMessages.Count == 0 && !vm.QueuedVisible &&
                       users.Count(u => u == queueSlowText) == 1 &&
                       users.Count(u => u == queue1Edited) == 1 &&
                       users.Count(u => u == queue2Text) == 1;
            }, 15000);
            var queueFinal = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var rows = vm.ProbeRowsOf(probeWs, queueWorkerLocal);
                var users = rows.Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return new
                {
                    Active = vm.ProbeActiveLocalId,
                    Busy = rt?.Busy == true,
                    QueueCount = rt?.Queue.Count ?? -1,
                    ComposerCount = vm.QueuedMessages.Count,
                    Visible = vm.QueuedVisible,
                    SlowRows = users.Count(u => u == queueSlowText),
                    Q1Rows = users.Count(u => u == queue1Edited),
                    Q2Rows = users.Count(u => u == queue2Text),
                    Q3Rows = users.Count(u => u == queue3Text),
                    Q1BeforeQ2 = users.IndexOf(queue1Edited) >= 0 &&
                                 users.IndexOf(queue1Edited) < users.IndexOf(queue2Text),
                    LastUser = users.LastOrDefault() ?? "",
                    AgentText = vm.ProbeSessionAgentText(probeWs, queueWorkerLocal),
                };
            });
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(restartMasterLocal));
            var queueBlockerSent = await queueMasterBlockerTask;
            var queueAfterBlockSeq = queueNoticeSeqBase + 3;
            var queueAfterBlockAck = await MwWaitAsync(() =>
            {
                var masterRt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == restartMasterLocal);
                var latest = MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0");
                var ack = File.Exists(queueAckPath) ? File.ReadAllText(queueAckPath).Trim() : "";
                return latest == queueAfterBlockSeq && ack == queueAfterBlockSeq.ToString() &&
                       masterRt is { Busy: false } && masterRt.Queue.Count == 0 &&
                       MasterWorkerCoordinator.For(probeWs).PeekPending().Count == 0;
            }, 45000);
            Check("MW12j/queue-clears-when-started",
                queueMasterBusy && queueWorkerLocal.Length > 0 && queueReady.Activated &&
                queueReady.Active == queueWorkerLocal &&
                queueReady.Idle && queueReady.QueueCount == 0 && queueReady.ComposerCount == 0 && !queueReady.Visible &&
                queueSlowBusy &&
                queueTwoReady && queueTwo.QueueCount == 2 && queueTwo.ComposerCount == 2 && queueTwo.Visible &&
                queueTwo.CountText == "Queued (sent one by one after this turn) · 2" &&
                queueTwo.Order == queue1Raw + "|" + queue2Text && queueTwo.SameCollection &&
                queueThreeReady && queueEditCancel == queueEditCancelExpected &&
                queueRetain.Sent == false && queueRetain.Count == 2 && queueRetain.HeadSame &&
                queueRetain.Visible && queueRetain.Head == queue1Edited &&
                queueRetain.Text == "Queued (sent one by one after this turn) · 2" &&
                queueSlowSent == SendDispatchResult.Sent &&
                queue1Running && queue1During.Busy && queue1During.QueueCount == 1 &&
                queue1During.Head == queue2Text && queue1During.ComposerCount == 1 && queue1During.Visible &&
                queue1During.CountText == "Queued (sent one by one after this turn) · 1" &&
                queue1During.Q1Rows == 1 && queue1During.Q2Rows == 0 &&
                queue2Running && queue2During.Busy && queue2During.QueueCount == 0 &&
                queue2During.ComposerCount == 0 && !queue2During.Visible &&
                queue2During.Q1Rows == 1 && queue2During.Q2Rows == 1 &&
                queueDrained && queueFinal.Active == queueWorkerLocal && !queueFinal.Busy &&
                queueFinal.QueueCount == 0 && queueFinal.ComposerCount == 0 && !queueFinal.Visible &&
                queueFinal.SlowRows == 1 && queueFinal.Q1Rows == 1 && queueFinal.Q2Rows == 1 &&
                queueFinal.Q3Rows == 0 && queueFinal.Q1BeforeQ2 &&
                queueFinal.LastUser == queue2Text && queueFinal.AgentText == queue2Text &&
                queueBlockerSent == SendDispatchResult.Sent && queueAfterBlockAck,
                $"local='{queueWorkerLocal}' masterBusy={queueMasterBusy} ready=(activated={queueReady.Activated},active={queueReady.Active},idle={queueReady.Idle},q={queueReady.QueueCount},composer={queueReady.ComposerCount},visible={queueReady.Visible}) " +
                $"slowBusy={queueSlowBusy} slowSent={queueSlowSent} " +
                $"two=(ready={queueTwoReady},q={queueTwo.QueueCount},composer={queueTwo.ComposerCount},visible={queueTwo.Visible},text='{queueTwo.CountText}',orderEq={queueTwo.Order == queue1Raw + "|" + queue2Text},sameCol={queueTwo.SameCollection}) " +
                $"threeReady={queueThreeReady} editCancel='{Shorten(queueEditCancel, 190)}' " +
                $"retain=(sent={queueRetain.Sent},count={queueRetain.Count},headSame={queueRetain.HeadSame},visible={queueRetain.Visible},headEq={queueRetain.Head == queue1Edited},text='{queueRetain.Text}') " +
                $"q1Run={queue1Running} q1=(busy={queue1During.Busy},q={queue1During.QueueCount},headEq2={queue1During.Head == queue2Text},composer={queue1During.ComposerCount},visible={queue1During.Visible},text='{queue1During.CountText}',q1Rows={queue1During.Q1Rows},q2Rows={queue1During.Q2Rows}) " +
                $"q2Run={queue2Running} q2=(busy={queue2During.Busy},q={queue2During.QueueCount},composer={queue2During.ComposerCount},visible={queue2During.Visible},text='{queue2During.CountText}',q1Rows={queue2During.Q1Rows},q2Rows={queue2During.Q2Rows}) " +
                $"drained={queueDrained} final=(active={queueFinal.Active},busy={queueFinal.Busy},q={queueFinal.QueueCount},composer={queueFinal.ComposerCount},visible={queueFinal.Visible},slow={queueFinal.SlowRows},q1={queueFinal.Q1Rows},q2={queueFinal.Q2Rows},q3={queueFinal.Q3Rows},order={queueFinal.Q1BeforeQ2},lastEq={queueFinal.LastUser == queue2Text},agentEq={queueFinal.AgentText == queue2Text}) " +
                $"masterBlocker=(sent={queueBlockerSent},afterBlockAck={queueAfterBlockAck})");
            Save();

            // ── MW12k：非活动会话（Worker dev0）的排队消息在后台开始执行时出队；切回后排队条与 runtime.Queue 一致 ──
            var bgSlowText = "排队探针：后台占用回合-" + tag + " [mock-delay:2800] [mock-stop:end_turn]";
            var bgQueuedText = "排队探针：后台排入-" + tag + " [mock-delay:1600] [mock-stop:end_turn]";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.ProbeActivate(queueWorkerLocal);
                vm.InputText = "";
            });
            var bgStarted = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return vm.ProbeActiveLocalId == queueWorkerLocal && rt is { Busy: false } &&
                       rt.Queue.Count == 0 && vm.QueuedMessages.Count == 0 && !vm.QueuedVisible;
            }, 5000);
            var bgSlowTask = vm.ProbeSendAsync(bgSlowText);
            var bgSlowBusy = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return rt is { Busy: true } && vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Any(r => r.Kind == "user" && r.Text == bgSlowText);
            }, 10000);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = bgQueuedText;
                vm.SendCommand.Execute(null);
            });
            var bgQueued = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return rt is not null && rt.Queue.Count == 1 && vm.QueuedVisible &&
                       vm.QueuedCountText.Contains("· 1", StringComparison.Ordinal);
            }, 5000);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(restartMasterLocal));
            var bgMasterView = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var masterRt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == restartMasterLocal);
                var workerRt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                return new
                {
                    Active = vm.ProbeActiveLocalId,
                    MasterQueue = masterRt?.Queue.Count ?? -1,
                    ComposerCount = vm.QueuedMessages.Count,
                    Visible = vm.QueuedVisible,
                    SameCollection = masterRt is not null && ReferenceEquals(vm.QueuedMessages, masterRt.Queue),
                    WorkerQueue = workerRt?.Queue.Count ?? -1,
                };
            });
            var bgSlowSent = await bgSlowTask;
            var bgRunning = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var users = vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return rt is { Busy: true } && users.Contains(bgQueuedText);
            }, 10000);
            var bgDuring = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var workerRt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var masterRt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == restartMasterLocal);
                return new
                {
                    Active = vm.ProbeActiveLocalId,
                    WorkerBusy = workerRt?.Busy == true,
                    WorkerQueue = workerRt?.Queue.Count ?? -1,
                    MasterQueue = masterRt?.Queue.Count ?? -1,
                    MasterComposerCount = vm.QueuedMessages.Count,
                    MasterVisible = vm.QueuedVisible,
                };
            });
            var bgDone = await MwWaitAsync(() =>
            {
                var rt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var users = vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return rt is { Busy: false } && rt.Queue.Count == 0 && users.Count(u => u == bgQueuedText) == 1;
            }, 12000);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(queueWorkerLocal));
            var bgSwitched = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var workerRt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == queueWorkerLocal);
                var users = vm.ProbeRowsOf(probeWs, queueWorkerLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return new
                {
                    Active = vm.ProbeActiveLocalId,
                    QueueCount = workerRt?.Queue.Count ?? -1,
                    ComposerCount = vm.QueuedMessages.Count,
                    Visible = vm.QueuedVisible,
                    SameCollection = workerRt is not null && ReferenceEquals(vm.QueuedMessages, workerRt.Queue),
                    Busy = workerRt?.Busy == true,
                    BgRows = users.Count(u => u == bgQueuedText),
                    WorkerAgentText = vm.ProbeSessionAgentText(probeWs, queueWorkerLocal),
                };
            });
            // 回到 Master，等待本次队列测试触发的 Worker 完成通知全部投递并确认，避免干扰后续断言。
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(restartMasterLocal));
            var queueNoticeFinalSeq = queueNoticeSeqBase + 5;
            var queueNoticesDrained = await MwWaitAsync(() =>
            {
                var masterRt = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == restartMasterLocal);
                var latest = MasterWorkerCoordinator.For(probeWs).LatestSeqFor("dev0");
                var ack = File.Exists(queueAckPath) ? File.ReadAllText(queueAckPath).Trim() : "";
                return latest == queueNoticeFinalSeq &&
                       masterRt is { Busy: false } && masterRt.Queue.Count == 0 &&
                       MasterWorkerCoordinator.For(probeWs).PeekPending().Count == 0 &&
                       ack == queueNoticeFinalSeq.ToString();
            }, 20000);
            Check("MW12k/queue-background-session-consistent",
                bgStarted && bgSlowBusy && bgQueued &&
                bgMasterView.Active == restartMasterLocal &&
                bgMasterView.MasterQueue == 0 && bgMasterView.ComposerCount == 0 && !bgMasterView.Visible &&
                bgMasterView.SameCollection && bgMasterView.WorkerQueue == 1 &&
                bgSlowSent == SendDispatchResult.Sent &&
                bgRunning && bgDuring.Active == restartMasterLocal && bgDuring.WorkerBusy &&
                bgDuring.WorkerQueue == 0 &&
                bgDuring.MasterQueue == 0 && bgDuring.MasterComposerCount == 0 && !bgDuring.MasterVisible &&
                bgDone && bgSwitched.Active == queueWorkerLocal && !bgSwitched.Busy &&
                bgSwitched.QueueCount == 0 && bgSwitched.ComposerCount == 0 && !bgSwitched.Visible &&
                bgSwitched.SameCollection && bgSwitched.BgRows == 1 &&
                bgSwitched.WorkerAgentText == bgQueuedText &&
                queueNoticesDrained,
                $"started={bgStarted} slowBusy={bgSlowBusy} queued={bgQueued} slowSent={bgSlowSent} " +
                $"masterView=(active={bgMasterView.Active},masterQ={bgMasterView.MasterQueue},composer={bgMasterView.ComposerCount},visible={bgMasterView.Visible},same={bgMasterView.SameCollection},workerQ={bgMasterView.WorkerQueue}) " +
                $"running={bgRunning} during=(active={bgDuring.Active},workerBusy={bgDuring.WorkerBusy},workerQ={bgDuring.WorkerQueue},masterQ={bgDuring.MasterQueue},masterComposer={bgDuring.MasterComposerCount},masterVisible={bgDuring.MasterVisible}) " +
                $"done={bgDone} switched=(active={bgSwitched.Active},busy={bgSwitched.Busy},q={bgSwitched.QueueCount},composer={bgSwitched.ComposerCount},visible={bgSwitched.Visible},same={bgSwitched.SameCollection},bgRows={bgSwitched.BgRows},agentEq={bgSwitched.WorkerAgentText == bgQueuedText}) " +
                $"noticeSeq={queueNoticeSeqBase}->{queueNoticeFinalSeq} noticesDrained={queueNoticesDrained}");
            Save();

            // ── MW12g：worker_create 带 prompt 立即发送，首条 Worker 注入可见且完成后回到 listening ──
            var createPromptRaw = "Worker 探针：创建即发送 [mock-stop:end_turn]";
            var createPromptExpected = $"你是Worker在项目{displayName}的dev1工作区工作\n\n" + createPromptRaw;
            var createWithPrompt = await MwToolAsync(vm, probeWs, "worker_create", new JsonObject
            {
                ["title"] = "探针 dev1 prompt",
                ["prompt"] = createPromptRaw,
            });
            var createPromptWorker = (string?)createWithPrompt.Structured["worker"] ?? "";
            var createPromptLocal = (string?)createWithPrompt.Structured["sessionLocalId"] ?? "";
            var createPromptDone = createPromptLocal.Length > 0 && await MwWaitAsync(() =>
            {
                var slot = MasterWorkerStore.FindSlotByName(probeWs, createPromptWorker);
                if (slot is not { State: "listening", FirstPromptInjected: true }) return false;
                var users = vm.ProbeRowsOf(probeWs, createPromptLocal)
                    .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
                return users.Count == 1 && users[0] == createPromptExpected;
            }, 30000);
            var createPromptUsers = createPromptLocal.Length > 0
                ? vm.ProbeRowsOf(probeWs, createPromptLocal).Where(r => r.Kind == "user").Select(r => r.Text).ToList()
                : [];
            var createPromptSlot = MasterWorkerStore.FindSlotByName(probeWs, createPromptWorker);
            var createPromptAgentText = createPromptLocal.Length > 0
                ? vm.ProbeSessionAgentText(probeWs, createPromptLocal)
                : "";
            var deletePromptWorker = await MwToolAsync(vm, probeWs, "worker_delete", new JsonObject
            {
                ["worker"] = createPromptWorker,
            });
            Check("MW12g/worker-create-prompt",
                createWithPrompt.IsError == false && createWithPrompt.Structured["ok"]?.GetValue<bool>() == true &&
                createPromptWorker == "dev1" &&
                (string?)createWithPrompt.Structured["directory"] == ".vscode/.wci/worktrees/dev1" &&
                createPromptDone &&
                createPromptUsers.Count == 1 && createPromptUsers[0] == createPromptExpected &&
                createPromptAgentText == createPromptExpected &&
                createPromptSlot is { Role: "worker", FirstPromptInjected: true } &&
                deletePromptWorker.Structured["ok"]?.GetValue<bool>() == true &&
                deletePromptWorker.Structured["directoryRemoved"]?.GetValue<bool>() == false &&
                Directory.Exists(dev1),
                $"create='{Shorten(createWithPrompt.Structured.ToJsonString(), 130)}' worker='{createPromptWorker}' " +
                $"local='{createPromptLocal}' done={createPromptDone} users={createPromptUsers.Count} " +
                $"last='{Shorten(createPromptUsers.LastOrDefault() ?? "", 100)}' " +
                $"agentEq={createPromptAgentText == createPromptExpected} " +
                $"slot=({createPromptSlot?.State},{createPromptSlot?.FirstPromptInjected}) " +
                $"delete='{Shorten(deletePromptWorker.Structured.ToJsonString(), 100)}' dirExists={Directory.Exists(dev1)}");
            Save();

            // ── MW12h：worker_delete / purge 路径安全（越界路径与符号链接 / 重解析点拒绝） ──
            var outsideDir = Path.Combine(Path.GetTempPath(), "coax-mw-outside-" + tag);
            var linkTargetDir = Path.Combine(Path.GetTempPath(), "coax-mw-linktarget-" + tag);
            Directory.CreateDirectory(outsideDir);
            Directory.CreateDirectory(linkTargetDir);
            var linkPath = Path.Combine(worktrees, "linkx");
            var junction = await MwCreateJunctionAsync(linkPath, linkTargetDir);
            var cfgForSafety = MasterWorkerStore.Load(probeWs);
            cfgForSafety.Slots.Add(new MasterWorkerSlot
            {
                Name = "outsiderel",
                Role = "worker",
                Directory = Path.GetRelativePath(worktrees, outsideDir),
            });
            cfgForSafety.Slots.Add(new MasterWorkerSlot
            {
                Name = "outsideabs",
                Role = "worker",
                Directory = outsideDir,
            });
            cfgForSafety.Slots.Add(new MasterWorkerSlot
            {
                Name = "linkx",
                Role = "worker",
                Directory = ".vscode/.wci/worktrees/linkx",
            });
            MasterWorkerStore.Save(probeWs, cfgForSafety);
            var delOutsideRel = await MwToolAsync(vm, probeWs, "worker_delete", new JsonObject
            {
                ["worker"] = "outsiderel", ["purge"] = true,
            });
            var delOutsideAbs = await MwToolAsync(vm, probeWs, "worker_delete", new JsonObject
            {
                ["worker"] = "outsideabs", ["purge"] = false,
            });
            var delLink = await MwToolAsync(vm, probeWs, "worker_delete", new JsonObject
            {
                ["worker"] = "linkx", ["purge"] = true,
            });
            var safetySlotsStill = new[] { "outsiderel", "outsideabs", "linkx" }
                .All(n => MasterWorkerStore.FindSlotByName(probeWs, n) is { Role: "worker" });
            var outsideIntact = Directory.Exists(outsideDir);
            var linkTargetIntact = Directory.Exists(linkTargetDir);
            var linkIntact = junction.Ok && Directory.Exists(linkPath);
            var safetyCfg = MasterWorkerStore.Load(probeWs);
            safetyCfg.Slots.RemoveAll(s => s.Name is "outsiderel" or "outsideabs" or "linkx");
            MasterWorkerStore.Save(probeWs, safetyCfg);
            var linkRemoved = false;
            if (junction.Ok)
            {
                try
                {
                    await MwRunProcessAsync("cmd.exe", ["/c", "rmdir", linkPath], probeWs);
                    linkRemoved = !Directory.Exists(linkPath);
                }
                catch (Exception)
                {
                    // 清理失败按未清理记录。
                }
                if (!linkRemoved)
                {
                    try { Directory.Delete(linkPath, false); linkRemoved = !Directory.Exists(linkPath); }
                    catch (Exception) { /* 同上 */ }
                }
            }
            try { Directory.Delete(outsideDir, false); } catch (Exception) { /* 空目录清理 */ }
            try { Directory.Delete(linkTargetDir, false); } catch (Exception) { /* 空目录清理 */ }
            Check("MW12h/delete-path-safety",
                junction.Ok && linkIntact &&
                delOutsideRel.Structured["ok"]?.GetValue<bool>() == false &&
                delOutsideRel.Structured["error"]?.GetValue<string>() == "UNSAFE_WORKER_DIRECTORY" &&
                delOutsideAbs.Structured["ok"]?.GetValue<bool>() == false &&
                delOutsideAbs.Structured["error"]?.GetValue<string>() == "UNSAFE_WORKER_DIRECTORY" &&
                delLink.Structured["ok"]?.GetValue<bool>() == false &&
                delLink.Structured["error"]?.GetValue<string>() == "UNSAFE_WORKER_DIRECTORY" &&
                safetySlotsStill && outsideIntact && linkTargetIntact && linkIntact &&
                linkRemoved && !Directory.Exists(outsideDir) && !Directory.Exists(linkTargetDir),
                $"junction={junction.Ok}('{Shorten(junction.Detail, 80)}') " +
                $"rel='{Shorten(delOutsideRel.Structured.ToJsonString(), 110)}' " +
                $"abs='{Shorten(delOutsideAbs.Structured.ToJsonString(), 110)}' " +
                $"link='{Shorten(delLink.Structured.ToJsonString(), 110)}' " +
                $"slotsStill={safetySlotsStill} outside={outsideIntact} target={linkTargetIntact} " +
                $"linkIntact={linkIntact} cleaned={linkRemoved}");
            Save();

            // ── MW14a：非法 / 越界 worktree-links.json 均被拒绝且不泄漏槽位 / 会话 ──
            var dev1SharedBeforeBad = MwJunctionTarget(Path.Combine(dev1, "shared"));
            var badConfigs = new (string Name, string Json)[]
            {
                ("malformed", "{not-json"),
                ("missing-directories", "{}"),
                ("absolute", "{\"directories\":[\"/abs/path\"]}"),
                ("drive", "{\"directories\":[\"C:\\\\outside\"]}"),
                ("escape", "{\"directories\":[\"../outside\"]}"),
                ("empty-item", "{\"directories\":[\"\"]}"),
                ("duplicate", "{\"directories\":[\"shared\",\"SHARED\"]}"),
                ("internal", "{\"directories\":[\".git/objects\"]}"),
                ("internal-vscode", "{\"directories\":[\".vscode\"]}"),
                ("nested", "{\"directories\":[\"assets\",\"assets/cache\"]}"),
            };
            var badAllRejected = true;
            var badDetails = new List<string>();
            foreach (var (badName, badJson) in badConfigs)
            {
                File.WriteAllText(linksConfigPath, badJson, new UTF8Encoding(false));
                var cfgBeforeBad = MasterWorkerStore.Load(probeWs).Slots.Select(s => s.Name).ToList();
                var sessionsBeforeBad = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
                var badCreate = await MwToolAsync(vm, probeWs, "worker_create",
                    new JsonObject { ["title"] = "非法配置 " + badName });
                var badError = (string?)badCreate.Structured["error"] ?? "";
                var badOk = badCreate.Structured["ok"]?.GetValue<bool>() == false &&
                            badError == WorktreeLinksResult.NotConfiguredError;
                var cfgAfterBad = MasterWorkerStore.Load(probeWs).Slots.Select(s => s.Name).ToList();
                var sessionsAfterBad = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
                var slotLeak = !cfgAfterBad.SequenceEqual(cfgBeforeBad);
                if (!badOk || slotLeak || sessionsAfterBad != sessionsBeforeBad) badAllRejected = false;
                badDetails.Add($"{badName}:ok={badOk},err={badError},leak={slotLeak},sessions={sessionsAfterBad}");
            }
            var dev1SharedAfterBad = MwJunctionTarget(Path.Combine(dev1, "shared"));
            var dev1SharedIntactBad = MwSamePath(dev1SharedBeforeBad, dev1SharedAfterBad);
            Check("MW14a/invalid-config-rejected",
                badAllRejected && dev1SharedIntactBad,
                $"results=[{string.Join(" | ", badDetails)}] sharedIntact={dev1SharedIntactBad}");
            Save();

            // ── MW14b：修改配置后再次 worker_create 刷新链接：错误目标 junction 更新、过期链接移除、新增链接创建 ──
            var wrongTarget = Path.Combine(Path.GetTempPath(), "coax-mw-wrong-" + tag);
            Directory.CreateDirectory(wrongTarget);
            File.WriteAllText(Path.Combine(wrongTarget, "wrong.txt"), "wrong");
            var dev1SharedLink = Path.Combine(dev1, "shared");
            if (Directory.Exists(dev1SharedLink)) Directory.Delete(dev1SharedLink, false);
            var wrongJunction = await MwCreateJunctionAsync(dev1SharedLink, wrongTarget);
            var toolsCacheMaster = Path.Combine(probeWs, "tools", "cache");
            File.WriteAllText(linksConfigPath,
                "{\"directories\":[\"shared\",\"tools\\\\cache\"]}", new UTF8Encoding(false));
            var refreshCreate = await MwToolAsync(vm, probeWs, "worker_create",
                new JsonObject { ["title"] = "刷新链接 dev1" });
            var refreshWorker = (string?)refreshCreate.Structured["worker"] ?? "";
            var refreshLocal = (string?)refreshCreate.Structured["sessionLocalId"] ?? "";
            var dev1SharedRefreshed = MwJunctionTarget(dev1SharedLink);
            var dev1ToolsCache = Path.Combine(dev1, "tools", "cache");
            var dev1ToolsTarget = MwJunctionTarget(dev1ToolsCache);
            var dev1AssetsGone = !Directory.Exists(Path.Combine(dev1, "assets"));
            var dev1ReadShared = File.Exists(Path.Combine(dev1SharedLink, "shared.txt"))
                ? File.ReadAllText(Path.Combine(dev1SharedLink, "shared.txt")) : "";
            var dev1WriteSharedToMaster = false;
            try
            {
                File.WriteAllText(Path.Combine(dev1SharedLink, "from-dev1.txt"), "dev1-through-link");
                dev1WriteSharedToMaster = File.Exists(Path.Combine(sharedMaster, "from-dev1.txt")) &&
                                          File.ReadAllText(Path.Combine(sharedMaster, "from-dev1.txt")) ==
                                          "dev1-through-link";
            }
            catch (Exception)
            {
                // 读写失败由断言记录。
            }
            var wrongTargetIntact = File.Exists(Path.Combine(wrongTarget, "wrong.txt")) &&
                                    !File.Exists(Path.Combine(wrongTarget, "shared.txt"));
            Check("MW14b/config-change-refresh",
                wrongJunction.Ok && refreshCreate.Structured["ok"]?.GetValue<bool>() == true &&
                refreshWorker == "dev1" && refreshLocal.Length > 0 &&
                MwSamePath(dev1SharedRefreshed, sharedMaster) &&
                Directory.Exists(toolsCacheMaster) &&
                MwSamePath(dev1ToolsTarget, toolsCacheMaster) &&
                dev1AssetsGone && dev1ReadShared == "from-master" && dev1WriteSharedToMaster &&
                wrongTargetIntact,
                $"wrongJunction={wrongJunction.Ok} create='{Shorten(refreshCreate.Structured.ToJsonString(), 120)}' " +
                $"worker='{refreshWorker}' local='{refreshLocal}' sharedTarget='{dev1SharedRefreshed}' " +
                $"toolsTarget='{dev1ToolsTarget}' assetsGone={dev1AssetsGone} read='{dev1ReadShared}' " +
                $"write={dev1WriteSharedToMaster} wrongIntact={wrongTargetIntact}");
            Save();
            try { if (Directory.Exists(wrongTarget)) Directory.Delete(wrongTarget, true); } catch (Exception) { /* 临时目录 */ }

            // ── MW14c：worktree 目标已有普通目录 → 删除该目录本身并转为 junction，读取主工作区源内容，槽位 / 会话正常 ──
            var conflictMaster = Path.Combine(probeWs, "conflict");
            Directory.CreateDirectory(conflictMaster);
            File.WriteAllText(Path.Combine(conflictMaster, "master.txt"), "from-master-conflict");
            var conflictWorktreeDir = Path.Combine(worktrees, "dev2", "conflict");
            Directory.CreateDirectory(Path.Combine(conflictWorktreeDir, "nested"));
            File.WriteAllText(Path.Combine(conflictWorktreeDir, "user.txt"), "keep-me");
            File.WriteAllText(Path.Combine(conflictWorktreeDir, "nested", "deep.txt"), "deep");
            var unconfiguredKeep = Path.Combine(worktrees, "dev2", "keep");
            Directory.CreateDirectory(unconfiguredKeep);
            File.WriteAllText(Path.Combine(unconfiguredKeep, "keep.txt"), "keep-unconfigured");
            File.WriteAllText(linksConfigPath,
                "{\"directories\":[\"shared\",\"conflict\"]}", new UTF8Encoding(false));
            var slotsBeforeConflict = MasterWorkerStore.Load(probeWs).Slots.Select(s => s.Name).ToList();
            var sessionsBeforeConflict = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            var conflictCreate = await MwToolAsync(vm, probeWs, "worker_create",
                new JsonObject { ["title"] = "普通目录转换" });
            var conflictError = (string?)conflictCreate.Structured["error"] ?? "";
            var conflictWorker = (string?)conflictCreate.Structured["worker"] ?? "";
            var conflictLocal = (string?)conflictCreate.Structured["sessionLocalId"] ?? "";
            dev2Local = conflictLocal;
            var conflictSessionId = (string?)conflictCreate.Structured["sessionId"] ?? "";
            var conflictDirRel = (string?)conflictCreate.Structured["directory"] ?? "";
            var conflictTarget = MwJunctionTarget(conflictWorktreeDir);
            var conflictRead = File.Exists(Path.Combine(conflictWorktreeDir, "master.txt"))
                ? File.ReadAllText(Path.Combine(conflictWorktreeDir, "master.txt")) : "";
            var conflictUserRemoved = !File.Exists(Path.Combine(conflictWorktreeDir, "user.txt")) &&
                                      !Directory.Exists(Path.Combine(conflictWorktreeDir, "nested"));
            var conflictKeepIntact = File.Exists(Path.Combine(unconfiguredKeep, "keep.txt")) &&
                                     File.ReadAllText(Path.Combine(unconfiguredKeep, "keep.txt")) ==
                                     "keep-unconfigured";
            var conflictMasterIntact = File.Exists(Path.Combine(conflictMaster, "master.txt")) &&
                                       File.ReadAllText(Path.Combine(conflictMaster, "master.txt")) ==
                                       "from-master-conflict";
            var dev2SharedPath = Path.Combine(worktrees, "dev2", "shared");
            var slotsAfterConflict = MasterWorkerStore.Load(probeWs).Slots.Select(s => s.Name).ToList();
            var dev2Slot = MasterWorkerStore.FindSlotByName(probeWs, "dev2");
            var conflictInfo = conflictLocal.Length > 0
                ? vm.ProbeSessionSlotInfo(probeWs, conflictLocal) : "<missing>";
            var sessionsAfterConflict = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            Check("MW14c/plain-dir-converted",
                conflictCreate.IsError == false &&
                conflictCreate.Structured["ok"]?.GetValue<bool>() == true &&
                conflictError.Length == 0 &&
                conflictWorker == "dev2" && conflictLocal.Length > 0 &&
                conflictDirRel == ".vscode/.wci/worktrees/dev2" &&
                MwSamePath(conflictTarget, conflictMaster) &&
                conflictRead == "from-master-conflict" &&
                conflictUserRemoved && conflictKeepIntact && conflictMasterIntact &&
                MwSamePath(MwJunctionTarget(dev2SharedPath), sharedMaster) &&
                slotsAfterConflict.Count == slotsBeforeConflict.Count + 1 &&
                slotsBeforeConflict.All(slotsAfterConflict.Contains) && slotsAfterConflict.Contains("dev2") &&
                dev2Slot is { Role: "worker" } && dev2Slot.SessionLocalId == conflictLocal &&
                dev2Slot.SessionAgentId.Length > 0 &&
                conflictInfo.Contains("role=worker") && conflictInfo.Contains("slot=dev2") &&
                conflictInfo.Contains($"exec={Path.Combine(worktrees, "dev2")}") &&
                sessionsAfterConflict == sessionsBeforeConflict + 1,
                $"create='{Shorten(conflictCreate.Structured.ToJsonString(), 160)}' " +
                $"target='{conflictTarget}' read='{conflictRead}' userRemoved={conflictUserRemoved} " +
                $"keepIntact={conflictKeepIntact} masterIntact={conflictMasterIntact} " +
                $"sharedTarget='{MwJunctionTarget(dev2SharedPath)}' " +
                $"slots=[{string.Join(',', slotsAfterConflict)}] sessions={sessionsBeforeConflict}->{sessionsAfterConflict} " +
                $"info='{Shorten(conflictInfo, 120)}'");
            Save();

            // ── MW14e：既有已绑定 Worker 复用（worker_send）按新策略刷新：缺失创建、普通目录转换、错误 junction 更新、正确 junction 不动、未配置目录保留 ──
            var reuseExtraMaster = Path.Combine(probeWs, "extra");
            Directory.CreateDirectory(reuseExtraMaster);
            File.WriteAllText(Path.Combine(reuseExtraMaster, "extra.txt"), "extra-from-master");
            var reuseFreshMaster = Path.Combine(probeWs, "fresh");
            Directory.CreateDirectory(reuseFreshMaster);
            File.WriteAllText(Path.Combine(reuseFreshMaster, "fresh.txt"), "fresh-from-master");
            File.WriteAllText(linksConfigPath,
                "{\"directories\":[\"shared\",\"conflict\",\"extra\",\"fresh\"]}", new UTF8Encoding(false));
            var dev2Shared = Path.Combine(worktrees, "dev2", "shared");
            var dev2SharedCreatedUtc = Directory.GetCreationTimeUtc(dev2Shared);
            var dev2SharedWriteUtc = Directory.GetLastWriteTimeUtc(dev2Shared);
            var dev2Conflict = Path.Combine(worktrees, "dev2", "conflict");
            if (Directory.Exists(dev2Conflict)) Directory.Delete(dev2Conflict, false);
            Directory.CreateDirectory(dev2Conflict);
            File.WriteAllText(Path.Combine(dev2Conflict, "stale-user.txt"), "stale");
            var wrongReuseTarget = Path.Combine(Path.GetTempPath(), "coax-mw-wrong-reuse-" + tag);
            Directory.CreateDirectory(wrongReuseTarget);
            File.WriteAllText(Path.Combine(wrongReuseTarget, "wrong.txt"), "wrong");
            var dev2Extra = Path.Combine(worktrees, "dev2", "extra");
            var reuseWrongJunction = await MwCreateJunctionAsync(dev2Extra, wrongReuseTarget);
            var dev2Fresh = Path.Combine(worktrees, "dev2", "fresh");
            var dev2FreshMissingBefore = !Directory.Exists(dev2Fresh) && !File.Exists(dev2Fresh);
            var conflictSlotBeforeReuse = MasterWorkerStore.FindSlotByName(probeWs, "dev2");
            var sessionsBeforeReuse = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            await Task.Delay(60);
            var reuseSendRaw = "Worker 探针：既有 Worker 复用刷新 [mock-stop:end_turn]";
            var reuseSend = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev2",
                ["message"] = reuseSendRaw,
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            var reuseSharedAfter = Directory.Exists(dev2Shared) &&
                                   MwSamePath(MwJunctionTarget(dev2Shared), sharedMaster) &&
                                   Directory.GetCreationTimeUtc(dev2Shared) == dev2SharedCreatedUtc &&
                                   Directory.GetLastWriteTimeUtc(dev2Shared) == dev2SharedWriteUtc;
            var reuseConflictTarget = MwJunctionTarget(dev2Conflict);
            var reuseConflictRead = File.Exists(Path.Combine(dev2Conflict, "master.txt"))
                ? File.ReadAllText(Path.Combine(dev2Conflict, "master.txt")) : "";
            var reuseConflictUserGone = !File.Exists(Path.Combine(dev2Conflict, "stale-user.txt"));
            var reuseExtraTarget = MwJunctionTarget(dev2Extra);
            var reuseWrongIntact = File.Exists(Path.Combine(wrongReuseTarget, "wrong.txt")) &&
                                   !File.Exists(Path.Combine(wrongReuseTarget, "extra.txt"));
            var reuseFreshTarget = MwJunctionTarget(dev2Fresh);
            var reuseFreshRead = File.Exists(Path.Combine(dev2Fresh, "fresh.txt"))
                ? File.ReadAllText(Path.Combine(dev2Fresh, "fresh.txt")) : "";
            var dev2KeepAfter = File.Exists(Path.Combine(unconfiguredKeep, "keep.txt")) &&
                                File.ReadAllText(Path.Combine(unconfiguredKeep, "keep.txt")) ==
                                "keep-unconfigured";
            var conflictSlotAfterReuse = MasterWorkerStore.FindSlotByName(probeWs, "dev2");
            var sessionsAfterReuse = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            var reuseExpectedMessage = $"你是Worker在项目{displayName}的dev2工作区工作\n\n{reuseSendRaw}";
            var reuseAgentText = vm.ProbeSessionAgentText(probeWs, conflictLocal);
            Check("MW14e/existing-worker-reuse-refresh",
                reuseSend.IsError == false && reuseSend.Structured["ok"]?.GetValue<bool>() == true &&
                reuseSharedAfter &&
                MwSamePath(reuseConflictTarget, conflictMaster) && reuseConflictRead == "from-master-conflict" &&
                reuseConflictUserGone &&
                dev2FreshMissingBefore && MwSamePath(reuseFreshTarget, reuseFreshMaster) &&
                reuseFreshRead == "fresh-from-master" &&
                reuseWrongJunction.Ok && MwSamePath(reuseExtraTarget, reuseExtraMaster) && reuseWrongIntact &&
                dev2KeepAfter &&
                conflictSlotBeforeReuse is { Role: "worker" } &&
                conflictSlotAfterReuse is { Role: "worker" } &&
                conflictSlotAfterReuse.SessionLocalId == conflictSlotBeforeReuse.SessionLocalId &&
                conflictSlotAfterReuse.SessionAgentId == conflictSlotBeforeReuse.SessionAgentId &&
                sessionsAfterReuse == sessionsBeforeReuse &&
                reuseAgentText == reuseExpectedMessage,
                $"send='{Shorten(reuseSend.Structured.ToJsonString(), 130)}' " +
                $"sharedRetained={reuseSharedAfter} conflictTarget='{reuseConflictTarget}' read='{reuseConflictRead}' " +
                $"staleGone={reuseConflictUserGone} freshBefore={dev2FreshMissingBefore} " +
                $"freshTarget='{reuseFreshTarget}' freshRead='{reuseFreshRead}' " +
                $"wrongJunction={reuseWrongJunction.Ok} extraTarget='{reuseExtraTarget}' wrongIntact={reuseWrongIntact} " +
                $"keep={dev2KeepAfter} sessions={sessionsBeforeReuse}->{sessionsAfterReuse} " +
                $"agentEq={reuseAgentText == reuseExpectedMessage}");
            Save();
            try { if (Directory.Exists(wrongReuseTarget)) Directory.Delete(wrongReuseTarget, true); } catch (Exception) { /* 临时目录 */ }

            // ── MW14f：既有 Worker 从历史重开（载入路径）同样按当前配置刷新链接 ──
            var dev2Worktree = Path.Combine(worktrees, "dev2");
            var seededDev2 = MwSeedSummary(dev2Worktree, conflictSessionId, "探针 dev2 历史", seededSummaryDirs);
            if (Directory.Exists(dev2Shared)) Directory.Delete(dev2Shared, false);
            Directory.CreateDirectory(dev2Shared);
            File.WriteAllText(Path.Combine(dev2Shared, "reopen-stale.txt"), "stale");
            var dev2Close = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeCloseSession(conflictLocal));
            var dev2Closed = await MwWaitAsync(() => vm.ProbeRowCount(conflictLocal) < 0 &&
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.LocalId == conflictLocal) == false, 15000);
            if (conflictSessionId.Length > 0)
                await Dispatcher.UIThread.InvokeAsync(() => { _ = vm.ProbeOpenSessionByIdAsync(conflictSessionId); });
            var reopenedDev2Local = conflictSessionId.Length > 0
                ? await vm.ProbeWaitSessionByAgentIdAsync(probeWs, conflictSessionId, 60000) : "";
            if (reopenedDev2Local.Length > 0) dev2Local = reopenedDev2Local;
            var reopenedDev2Info = reopenedDev2Local.Length > 0
                ? vm.ProbeSessionSlotInfo(probeWs, reopenedDev2Local) : "<missing>";
            var dev2SlotAfterReopen = MasterWorkerStore.FindSlotByName(probeWs, "dev2");
            Check("MW14f/existing-worker-reopen-refresh",
                seededDev2 != null && dev2Close && dev2Closed &&
                MwSamePath(MwJunctionTarget(dev2Shared), sharedMaster) &&
                !File.Exists(Path.Combine(dev2Shared, "reopen-stale.txt")) &&
                File.Exists(Path.Combine(dev2Shared, "shared.txt")) &&
                reopenedDev2Local.Length > 0 &&
                reopenedDev2Info.Contains("role=worker") && reopenedDev2Info.Contains("slot=dev2") &&
                dev2SlotAfterReopen is { Role: "worker" } &&
                dev2SlotAfterReopen.SessionAgentId == conflictSessionId,
                $"seeded={seededDev2 != null} close={dev2Close}/{dev2Closed} " +
                $"sharedTarget='{MwJunctionTarget(dev2Shared)}' staleGone={!File.Exists(Path.Combine(dev2Shared, "reopen-stale.txt"))} " +
                $"reopened='{reopenedDev2Local}' info='{Shorten(reopenedDev2Info, 110)}' " +
                $"slot=(role={dev2SlotAfterReopen?.Role},agent='{dev2SlotAfterReopen?.SessionAgentId}')");
            Save();
            var delRefresh = await MwToolAsync(vm, probeWs, "worker_delete",
                new JsonObject { ["worker"] = refreshWorker });

            // ── MW14d：缺配置时已有 Master / Worker 会话不受影响，新 Worker 仍被拒绝且不泄漏槽位 ──
            File.Delete(linksConfigPath);
            // 先等前序 Worker 完成通知投递完、Master 空闲，避免测试消息因 Master 正忙而排队。
            await MwWaitAsync(() =>
            {
                var master = vm.ProbeWorkspaceAt(probeWs)?.Sessions.FirstOrDefault(r => r.LocalId == masterLocal);
                return master is { Busy: false } && master.Queue.Count == 0 &&
                       MasterWorkerCoordinator.For(probeWs).PeekPending().Count == 0;
            }, 15000);
            await Task.Delay(300);
            var masterExistingSend = await vm.ProbeSendAsync("主从探针：缺配置时已有 Master 可用 [mock-stop:end_turn]");
            var existingWorkerSend = await MwToolAsync(vm, probeWs, "worker_send", new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "Worker 探针：缺配置时已有 Worker 可用 [mock-stop:end_turn]",
                ["wait"] = true,
                ["timeoutMs"] = 30000,
            });
            var slotsBeforeNoCfg = MasterWorkerStore.Load(probeWs).Slots.Select(s => s.Name).ToList();
            var sessionsBeforeNoCfg = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            var noCfgCreate = await MwToolAsync(vm, probeWs, "worker_create",
                new JsonObject { ["title"] = "缺配置新 Worker" });
            var noCfgError = (string?)noCfgCreate.Structured["error"] ?? "";
            var slotsAfterNoCfg = MasterWorkerStore.Load(probeWs).Slots.Select(s => s.Name).ToList();
            var sessionsAfterNoCfg = vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1;
            Check("MW14d/existing-sessions-unaffected",
                delRefresh.Structured["ok"]?.GetValue<bool>() == true &&
                masterExistingSend == SendDispatchResult.Sent &&
                existingWorkerSend.Structured["ok"]?.GetValue<bool>() == true &&
                noCfgCreate.Structured["ok"]?.GetValue<bool>() == false &&
                noCfgError == WorktreeLinksResult.NotConfiguredError &&
                slotsAfterNoCfg.SequenceEqual(slotsBeforeNoCfg) &&
                sessionsAfterNoCfg == sessionsBeforeNoCfg,
                $"delRefresh='{Shorten(delRefresh.Structured.ToJsonString(), 80)}' masterSend={masterExistingSend} " +
                $"workerSend='{Shorten(existingWorkerSend.Structured.ToJsonString(), 100)}' " +
                $"noCfg='{Shorten(noCfgCreate.Structured.ToJsonString(), 120)}' " +
                $"slots=[{string.Join(',', slotsAfterNoCfg)}] sessions={sessionsAfterNoCfg}");
            Save();
            // MW16 / MW16a 故意不提供 worktree-links.json：Master 原地替换不受配置影响，Worker 原地替换被拒绝并保留旧会话。
            if (File.Exists(linksConfigPath)) File.Delete(linksConfigPath);
            // ── MW16：New session（页头按钮 / Ctrl+N 共用命令）原地替换当前 Master，仍为 Master 槽 ──
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(masterLocal));
            SessionRuntime? oldMasterRuntime = null;
            var masterBeforeReplace = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                oldMasterRuntime = state?.Sessions.FirstOrDefault(r => r.LocalId == masterLocal);
                if (oldMasterRuntime is not null) oldMasterRuntime.Title = "旧 Master 标题";
                var cfg = MasterWorkerStore.Load(probeWs);
                return new
                {
                    Local = oldMasterRuntime?.LocalId ?? "",
                    SessionId = oldMasterRuntime?.SessionId ?? "",
                    Alive = oldMasterRuntime?.Session?.IsAlive == true,
                    Rows = oldMasterRuntime?.Rows.Count ?? -1,
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    SlotNames = string.Join(",", cfg.Slots.Select(s => s.Name)),
                    SlotCount = cfg.Slots.Count,
                    DevCount = MasterWorkerStore.CountDevDirectories(probeWs),
                };
            });
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewSessionCommand.ExecuteAsync(null));
            await vm.ProbeWaitReadyAsync(60000);
            var oldMasterClosed = await MwWaitAsync(() => oldMasterRuntime?.Session?.IsAlive == false, 10000);
            var masterAfterReplace = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                var r = state?.Sessions.FirstOrDefault(x => x.LocalId == masterLocal);
                var cfg = MasterWorkerStore.Load(probeWs);
                return new
                {
                    Local = r?.LocalId ?? "",
                    SessionId = r?.SessionId ?? "",
                    Alive = r?.Session?.IsAlive == true,
                    Rows = r?.Rows.Count ?? -1,
                    Title = r?.TrajectoryTitle ?? "",
                    Active = state?.ActiveSession?.LocalId ?? "",
                    OldDetached = oldMasterRuntime is not null && state is not null &&
                                  !state.Sessions.Contains(oldMasterRuntime),
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    SlotNames = string.Join(",", cfg.Slots.Select(s => s.Name)),
                    SlotCount = cfg.Slots.Count,
                    DevCount = MasterWorkerStore.CountDevDirectories(probeWs),
                };
            });
            var newMasterSlot = MasterWorkerStore.FindSlotByName(probeWs, "master");
            var newMasterInfo = vm.ProbeSessionSlotInfo(probeWs, masterLocal);
            var newMasterBadge = vm.ProbeSlotBadgeOf(masterLocal);
            var newMasterServers = vm.ProbeMcpServersOf(probeWs, "master").Select(s => s.Name).ToList();
            var rawMasterReplace = "主从探针：原地替换 Master 首条消息 [mock-stop:end_turn]";
            var masterReplaceCount = MasterWorkerStore.CountDevDirectories(probeWs);
            var expectedMasterReplace = $"你作为Master管理.vscode/.wci/worktrees下共{masterReplaceCount}个工作区\n优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。\n\n" + rawMasterReplace;
            var masterReplaceSend = await vm.ProbeSendAsync(rawMasterReplace);
            var masterReplaceUsers = vm.ProbeRowsOf(probeWs, masterLocal)
                .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var masterReplaceAgent = vm.ProbeSessionAgentText(probeWs, masterLocal);
            var masterSlotAfterReplaceSend = MasterWorkerStore.FindSlotByName(probeWs, "master");
            Check("MW16/master-inplace-new-session",
                !File.Exists(linksConfigPath) &&
                masterBeforeReplace.Alive && masterBeforeReplace.SessionId.Length > 0 &&
                masterBeforeReplace.Sessions == masterAfterReplace.Sessions &&
                masterBeforeReplace.Tabs == masterAfterReplace.Tabs &&
                masterBeforeReplace.TabIds == masterAfterReplace.TabIds &&
                masterBeforeReplace.SlotCount == masterAfterReplace.SlotCount &&
                masterBeforeReplace.SlotNames == masterAfterReplace.SlotNames &&
                masterBeforeReplace.DevCount == masterAfterReplace.DevCount &&
                masterAfterReplace.Local == masterBeforeReplace.Local &&
                masterAfterReplace.Active == masterBeforeReplace.Local &&
                masterAfterReplace.SessionId.Length > 0 &&
                masterAfterReplace.SessionId != masterBeforeReplace.SessionId &&
                masterAfterReplace.Alive && masterAfterReplace.Rows == 0 &&
                masterAfterReplace.Title == masterAfterReplace.Local &&
                masterAfterReplace.OldDetached && oldMasterClosed &&
                newMasterSlot is { Role: "master" } &&
                newMasterSlot.SessionLocalId == masterAfterReplace.Local &&
                newMasterSlot.SessionAgentId == masterAfterReplace.SessionId &&
                !newMasterSlot.FirstPromptInjected &&
                newMasterInfo.Contains("role=master") && newMasterInfo.Contains("slot=master") &&
                newMasterInfo.Contains($"exec={probeWs}") && newMasterInfo.Contains($"sessionCwd={probeWs}") &&
                newMasterBadge == "Master" && newMasterServers.Contains("chatacp-master") &&
                masterReplaceSend == SendDispatchResult.Sent &&
                masterReplaceAgent == expectedMasterReplace &&
                masterReplaceUsers.Count == 1 && masterReplaceUsers[0] == expectedMasterReplace &&
                masterSlotAfterReplaceSend is { FirstPromptInjected: true },
                $"before=(local='{masterBeforeReplace.Local}',id='{masterBeforeReplace.SessionId}',rows={masterBeforeReplace.Rows},sessions={masterBeforeReplace.Sessions},tabs={masterBeforeReplace.Tabs},slots=[{masterBeforeReplace.SlotNames}],dev={masterBeforeReplace.DevCount}) " +
                $"after=(local='{masterAfterReplace.Local}',id='{masterAfterReplace.SessionId}',alive={masterAfterReplace.Alive},rows={masterAfterReplace.Rows},title='{masterAfterReplace.Title}',active='{masterAfterReplace.Active}',sessions={masterAfterReplace.Sessions},tabs={masterAfterReplace.Tabs},oldDetached={masterAfterReplace.OldDetached},oldClosed={oldMasterClosed}) " +
                $"slot=(role={newMasterSlot?.Role},local='{newMasterSlot?.SessionLocalId}',agent='{newMasterSlot?.SessionAgentId}',first={newMasterSlot?.FirstPromptInjected}) " +
                $"info='{Shorten(newMasterInfo, 150)}' badge='{newMasterBadge}' servers=[{string.Join(',', newMasterServers)}] " +
                $"send={masterReplaceSend} eq={masterReplaceAgent == expectedMasterReplace} users={masterReplaceUsers.Count} " +
                $"last='{Shorten(masterReplaceUsers.LastOrDefault() ?? "", 110)}' firstAfter={masterSlotAfterReplaceSend?.FirstPromptInjected}");
            Save();

            // ── MW16a：缺配置时 Worker 原地替换失败，保留旧 Worker（不关闭、不丢槽位、不产生新会话）并提示配置路径与写法 ──
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(workerLocal));
            SessionRuntime? keptWorkerRuntime = null;
            var workerNoCfgBefore = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                keptWorkerRuntime = state?.Sessions.FirstOrDefault(r => r.LocalId == workerLocal);
                if (keptWorkerRuntime is not null) keptWorkerRuntime.Title = "缺配置保留的 Worker";
                var cfg = MasterWorkerStore.Load(probeWs);
                var slot = cfg.Slots.FirstOrDefault(s => s.Name == "dev0");
                return new
                {
                    Local = keptWorkerRuntime?.LocalId ?? "",
                    SessionId = keptWorkerRuntime?.SessionId ?? "",
                    Alive = keptWorkerRuntime?.Session?.IsAlive == true,
                    Rows = keptWorkerRuntime?.Rows.Count ?? -1,
                    Title = keptWorkerRuntime?.TrajectoryTitle ?? "",
                    Active = state?.ActiveSession?.LocalId ?? "",
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    SlotNames = string.Join(",", cfg.Slots.Select(s => s.Name)),
                    Slot = slot is null ? "" : $"{slot.Role}:{slot.SessionLocalId}:{slot.SessionAgentId}:{slot.FirstPromptInjected}:{slot.State}",
                };
            });
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewSessionCommand.ExecuteAsync(null));
            var workerNoCfgToasts = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeToastTexts());
            var workerNoCfgAfter = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                var r = state?.Sessions.FirstOrDefault(x => x.LocalId == workerLocal);
                var cfg = MasterWorkerStore.Load(probeWs);
                var slot = cfg.Slots.FirstOrDefault(s => s.Name == "dev0");
                return new
                {
                    Local = r?.LocalId ?? "",
                    SessionId = r?.SessionId ?? "",
                    Alive = r?.Session?.IsAlive == true,
                    Rows = r?.Rows.Count ?? -1,
                    Title = r?.TrajectoryTitle ?? "",
                    Active = state?.ActiveSession?.LocalId ?? "",
                    SameRuntime = keptWorkerRuntime is not null && ReferenceEquals(r, keptWorkerRuntime),
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    SlotNames = string.Join(",", cfg.Slots.Select(s => s.Name)),
                    Slot = slot is null ? "" : $"{slot.Role}:{slot.SessionLocalId}:{slot.SessionAgentId}:{slot.FirstPromptInjected}:{slot.State}",
                };
            });
            var workerNoCfgLog = vm.ProbeLogsContaining("原地新建 Worker 会话失败", 3);
            var workerNoCfgToast = workerNoCfgToasts.FirstOrDefault(t =>
                t.Contains(".vscode/.wci/worktree-links.json", StringComparison.Ordinal)) ?? "";
            Check("MW16a/worker-inplace-missing-config-keeps-worker",
                !File.Exists(linksConfigPath) &&
                workerNoCfgBefore.Alive && workerNoCfgBefore.SessionId.Length > 0 &&
                workerNoCfgAfter.SameRuntime && workerNoCfgAfter.Alive &&
                workerNoCfgAfter.Local == workerNoCfgBefore.Local &&
                workerNoCfgAfter.SessionId == workerNoCfgBefore.SessionId &&
                workerNoCfgAfter.Rows == workerNoCfgBefore.Rows &&
                workerNoCfgAfter.Title == workerNoCfgBefore.Title &&
                workerNoCfgAfter.Active == workerNoCfgBefore.Local &&
                workerNoCfgAfter.Sessions == workerNoCfgBefore.Sessions &&
                workerNoCfgAfter.Tabs == workerNoCfgBefore.Tabs &&
                workerNoCfgAfter.TabIds == workerNoCfgBefore.TabIds &&
                workerNoCfgAfter.SlotNames == workerNoCfgBefore.SlotNames &&
                workerNoCfgAfter.Slot == workerNoCfgBefore.Slot &&
                workerNoCfgToast.Contains(".vscode/.wci/worktree-links.json", StringComparison.Ordinal) &&
                workerNoCfgToast.Contains(linksConfigPath, StringComparison.OrdinalIgnoreCase) &&
                workerNoCfgToast.Contains("directories", StringComparison.Ordinal) &&
                workerNoCfgLog.Contains(".vscode/.wci/worktree-links.json", StringComparison.Ordinal) &&
                workerNoCfgLog.Contains("directories", StringComparison.Ordinal),
                $"before=(local='{workerNoCfgBefore.Local}',id='{workerNoCfgBefore.SessionId}',alive={workerNoCfgBefore.Alive},rows={workerNoCfgBefore.Rows},title='{workerNoCfgBefore.Title}',active='{workerNoCfgBefore.Active}',sessions={workerNoCfgBefore.Sessions},tabs={workerNoCfgBefore.Tabs},slot='{workerNoCfgBefore.Slot}') " +
                $"after=(local='{workerNoCfgAfter.Local}',id='{workerNoCfgAfter.SessionId}',alive={workerNoCfgAfter.Alive},rows={workerNoCfgAfter.Rows},title='{workerNoCfgAfter.Title}',active='{workerNoCfgAfter.Active}',sameRuntime={workerNoCfgAfter.SameRuntime},sessions={workerNoCfgAfter.Sessions},tabs={workerNoCfgAfter.Tabs},slot='{workerNoCfgAfter.Slot}') " +
                $"toast='{Shorten(workerNoCfgToast, 180)}' log='{Shorten(workerNoCfgLog, 180)}'");
            Save();

            // ── MW16b：Worker devN 原地替换（配置有效）：仍在同一 devN 槽位 / 目录，按最新配置刷新槽位链接，仍是 Worker 注入 ──
            var linkedRefreshMaster = Path.Combine(probeWs, "linked-refresh");
            Directory.CreateDirectory(linkedRefreshMaster);
            File.WriteAllText(Path.Combine(linkedRefreshMaster, "refresh.txt"), "refresh-ok");
            File.WriteAllText(linksConfigPath,
                "{\"directories\":[\"shared\",\"linked-refresh\"]}", new UTF8Encoding(false));
            var dev0LinkedRefresh = Path.Combine(dev0, "linked-refresh");
            var dev0LinkedRefreshBefore = Directory.Exists(dev0LinkedRefresh) ||
                                          MwJunctionTarget(dev0LinkedRefresh).Length > 0;
            var dev0StaleAssets = Path.Combine(dev0, "assets", "cache");
            var dev0StaleAssetsBefore = Directory.Exists(dev0StaleAssets) ||
                                        MwJunctionTarget(dev0StaleAssets).Length > 0;
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(workerLocal));
            SessionRuntime? oldWorkerRuntime = null;
            var workerBeforeReplace = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                oldWorkerRuntime = state?.Sessions.FirstOrDefault(r => r.LocalId == workerLocal);
                if (oldWorkerRuntime is not null) oldWorkerRuntime.Title = "旧 Worker 标题";
                var cfg = MasterWorkerStore.Load(probeWs);
                return new
                {
                    Local = oldWorkerRuntime?.LocalId ?? "",
                    SessionId = oldWorkerRuntime?.SessionId ?? "",
                    Alive = oldWorkerRuntime?.Session?.IsAlive == true,
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    SlotNames = string.Join(",", cfg.Slots.Select(s => s.Name)),
                    SlotCount = cfg.Slots.Count,
                    DevCount = MasterWorkerStore.CountDevDirectories(probeWs),
                };
            });
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewSessionCommand.ExecuteAsync(null));
            await vm.ProbeWaitReadyAsync(60000);
            var oldWorkerClosed = await MwWaitAsync(() => oldWorkerRuntime?.Session?.IsAlive == false, 10000);
            var workerAfterReplace = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                var r = state?.Sessions.FirstOrDefault(x => x.LocalId == workerLocal);
                var cfg = MasterWorkerStore.Load(probeWs);
                return new
                {
                    Local = r?.LocalId ?? "",
                    SessionId = r?.SessionId ?? "",
                    Alive = r?.Session?.IsAlive == true,
                    Rows = r?.Rows.Count ?? -1,
                    Title = r?.TrajectoryTitle ?? "",
                    Active = state?.ActiveSession?.LocalId ?? "",
                    OldDetached = oldWorkerRuntime is not null && state is not null &&
                                  !state.Sessions.Contains(oldWorkerRuntime),
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    SlotNames = string.Join(",", cfg.Slots.Select(s => s.Name)),
                    SlotCount = cfg.Slots.Count,
                    DevCount = MasterWorkerStore.CountDevDirectories(probeWs),
                };
            });
            var newWorkerSlot = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            var newWorkerInfo = vm.ProbeSessionSlotInfo(probeWs, workerLocal);
            var newWorkerBadge = vm.ProbeSlotBadgeOf(workerLocal);
            var rawWorkerReplace = "主从探针：原地替换 Worker 首条消息 [mock-stop:end_turn]";
            var expectedWorkerReplace = $"你是Worker在项目{displayName}的dev0工作区工作\n\n" + rawWorkerReplace;
            var workerReplaceSend = await vm.ProbeSendAsync(rawWorkerReplace);
            var workerReplaceUsers = vm.ProbeRowsOf(probeWs, workerLocal)
                .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var workerReplaceAgent = vm.ProbeSessionAgentText(probeWs, workerLocal);
            var workerSlotAfterReplaceSend = MasterWorkerStore.FindSlotByName(probeWs, "dev0");
            Check("MW16b/worker-inplace-new-session",
                workerBeforeReplace.Alive && workerBeforeReplace.SessionId.Length > 0 &&
                workerBeforeReplace.Sessions == workerAfterReplace.Sessions &&
                workerBeforeReplace.Tabs == workerAfterReplace.Tabs &&
                workerBeforeReplace.TabIds == workerAfterReplace.TabIds &&
                workerBeforeReplace.SlotCount == workerAfterReplace.SlotCount &&
                workerBeforeReplace.SlotNames == workerAfterReplace.SlotNames &&
                workerBeforeReplace.DevCount == workerAfterReplace.DevCount &&
                workerAfterReplace.Local == workerBeforeReplace.Local &&
                workerAfterReplace.Active == workerBeforeReplace.Local &&
                workerAfterReplace.SessionId.Length > 0 &&
                workerAfterReplace.SessionId != workerBeforeReplace.SessionId &&
                workerAfterReplace.Alive && workerAfterReplace.Rows == 0 &&
                workerAfterReplace.Title == workerAfterReplace.Local &&
                workerAfterReplace.OldDetached && oldWorkerClosed &&
                newWorkerSlot is { Role: "worker" } &&
                newWorkerSlot.SessionLocalId == workerAfterReplace.Local &&
                newWorkerSlot.SessionAgentId == workerAfterReplace.SessionId &&
                !newWorkerSlot.FirstPromptInjected &&
                newWorkerInfo.Contains("role=worker") && newWorkerInfo.Contains("slot=dev0") &&
                newWorkerInfo.Contains($"exec={dev0}") && newWorkerInfo.Contains($"sessionCwd={dev0}") &&
                newWorkerBadge == "dev0" &&
                !dev0LinkedRefreshBefore &&
                MwSamePath(MwJunctionTarget(dev0LinkedRefresh), linkedRefreshMaster) &&
                File.Exists(Path.Combine(dev0LinkedRefresh, "refresh.txt")) &&
                dev0StaleAssetsBefore && !Directory.Exists(dev0StaleAssets) &&
                workerReplaceSend == SendDispatchResult.Sent &&
                workerReplaceAgent == expectedWorkerReplace &&
                workerReplaceUsers.Count == 1 && workerReplaceUsers[0] == expectedWorkerReplace &&
                workerSlotAfterReplaceSend is { FirstPromptInjected: true },
                $"before=(local='{workerBeforeReplace.Local}',id='{workerBeforeReplace.SessionId}',sessions={workerBeforeReplace.Sessions},tabs={workerBeforeReplace.Tabs},slots=[{workerBeforeReplace.SlotNames}],dev={workerBeforeReplace.DevCount}) " +
                $"after=(local='{workerAfterReplace.Local}',id='{workerAfterReplace.SessionId}',alive={workerAfterReplace.Alive},rows={workerAfterReplace.Rows},title='{workerAfterReplace.Title}',active='{workerAfterReplace.Active}',sessions={workerAfterReplace.Sessions},tabs={workerAfterReplace.Tabs},oldDetached={workerAfterReplace.OldDetached},oldClosed={oldWorkerClosed}) " +
                $"slot=(role={newWorkerSlot?.Role},local='{newWorkerSlot?.SessionLocalId}',agent='{newWorkerSlot?.SessionAgentId}',first={newWorkerSlot?.FirstPromptInjected}) " +
                $"info='{Shorten(newWorkerInfo, 150)}' badge='{newWorkerBadge}' " +
                $"links=(newBefore={dev0LinkedRefreshBefore},target='{MwJunctionTarget(dev0LinkedRefresh)}',refreshExists={File.Exists(Path.Combine(dev0LinkedRefresh, "refresh.txt"))},staleBefore={dev0StaleAssetsBefore},staleGone={!Directory.Exists(dev0StaleAssets)}) " +
                $"send={workerReplaceSend} eq={workerReplaceAgent == expectedWorkerReplace} users={workerReplaceUsers.Count} " +
                $"last='{Shorten(workerReplaceUsers.LastOrDefault() ?? "", 110)}' firstAfter={workerSlotAfterReplaceSend?.FirstPromptInjected}");
            Save();

            // ── MW13：退出主从模式后新会话回到普通工作区根目录 ──
            await Dispatcher.UIThread.InvokeAsync(() =>
                vm.ToggleMasterWorkerCommand.Execute(FindRow(vm)));
            await Task.Delay(150);
            var rowDisabled = FindRow(vm);
            var cfgDisabled = MasterWorkerStore.Load(probeWs);
            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(60000);
            normalLocal = vm.ProbeActiveLocalId;
            var normalInfo = normalLocal.Length > 0 ? vm.ProbeSessionSlotInfo(probeWs, normalLocal) : "<missing>";
            var createdNormal = normalLocal.Length > 0 && normalInfo.Contains("role= slot= ");
            var normalBadge = normalLocal.Length > 0 ? vm.ProbeSlotBadgeOf(normalLocal) : "<missing>";
            Check("MW13/disable",
                rowDisabled is { IsMasterWorker: false } &&
                rowDisabled.MasterWorkerMenuText == "Convert to Master-Worker workspace" &&
                !cfgDisabled.Enabled &&
                createdNormal &&
                normalInfo.Contains("role= slot= ") && normalInfo.Contains($"exec={probeWs}") &&
                normalInfo.Contains($"sessionCwd={probeWs}") && normalBadge == "",
                $"rowMw={rowDisabled?.IsMasterWorker} menu='{rowDisabled?.MasterWorkerMenuText}' " +
                $"enabled={cfgDisabled.Enabled} created={createdNormal} normal='{normalInfo}' badge='{normalBadge}'");
            Save();

            // ── MW13b：退出主从模式后侧栏视觉标记复原为普通工作区（含折叠 rail） ──
            var visualOff = await ProbeMwVisualAsync(probeWs, false);
            var railOff = await ProbeMwRailAsync(vm, probeWs, false);
            Check("MW13b/visual-restored", visualOff.Ok && railOff.Ok, visualOff.Detail + " | " + railOff.Detail);
            Save();

            // ── MW16c：普通会话原地替换（无 worktree-links.json 配置也不受影响），仍为工作区根目录普通会话（无槽位 / 无注入） ──
            if (File.Exists(linksConfigPath)) File.Delete(linksConfigPath);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(normalLocal));
            var ordinarySeed = "普通探针：原地替换前旧会话消息 [mock-stop:end_turn]";
            var ordinarySeedSend = await vm.ProbeSendAsync(ordinarySeed);
            SessionRuntime? oldNormalRuntime = null;
            var normalBeforeReplace = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                oldNormalRuntime = state?.Sessions.FirstOrDefault(r => r.LocalId == normalLocal);
                if (oldNormalRuntime is not null) oldNormalRuntime.Title = "旧普通会话标题";
                var cfg = MasterWorkerStore.Load(probeWs);
                var slotSig = string.Join("|", cfg.Slots.Select(s =>
                    $"{s.Name}:{s.Role}:{s.SessionLocalId}:{s.SessionAgentId}:{s.FirstPromptInjected}"));
                return new
                {
                    Local = oldNormalRuntime?.LocalId ?? "",
                    SessionId = oldNormalRuntime?.SessionId ?? "",
                    Alive = oldNormalRuntime?.Session?.IsAlive == true,
                    Rows = oldNormalRuntime?.Rows.Count ?? -1,
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    SlotSig = slotSig,
                };
            });
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewSessionCommand.ExecuteAsync(null));
            await vm.ProbeWaitReadyAsync(60000);
            var oldNormalClosed = await MwWaitAsync(() => oldNormalRuntime?.Session?.IsAlive == false, 10000);
            var normalAfterReplace = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                var r = state?.Sessions.FirstOrDefault(x => x.LocalId == normalLocal);
                var cfg = MasterWorkerStore.Load(probeWs);
                var slotSig = string.Join("|", cfg.Slots.Select(s =>
                    $"{s.Name}:{s.Role}:{s.SessionLocalId}:{s.SessionAgentId}:{s.FirstPromptInjected}"));
                return new
                {
                    Local = r?.LocalId ?? "",
                    SessionId = r?.SessionId ?? "",
                    Alive = r?.Session?.IsAlive == true,
                    Rows = r?.Rows.Count ?? -1,
                    Title = r?.TrajectoryTitle ?? "",
                    Active = state?.ActiveSession?.LocalId ?? "",
                    OldDetached = oldNormalRuntime is not null && state is not null &&
                                  !state.Sessions.Contains(oldNormalRuntime),
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    SlotSig = slotSig,
                };
            });
            var normalNewInfo = vm.ProbeSessionSlotInfo(probeWs, normalLocal);
            var normalNewBadge = vm.ProbeSlotBadgeOf(normalLocal);
            var rawNormalReplace = "普通探针：原地替换后首条消息 [mock-stop:end_turn]";
            var normalReplaceSend = await vm.ProbeSendAsync(rawNormalReplace);
            var normalReplaceUsers = vm.ProbeRowsOf(probeWs, normalLocal)
                .Where(r => r.Kind == "user").Select(r => r.Text).ToList();
            var normalReplaceAgent = vm.ProbeSessionAgentText(probeWs, normalLocal);
            Check("MW16c/normal-inplace-new-session",
                !File.Exists(linksConfigPath) &&
                ordinarySeedSend == SendDispatchResult.Sent && normalBeforeReplace.Rows > 0 &&
                normalBeforeReplace.Alive && normalBeforeReplace.SessionId.Length > 0 &&
                normalBeforeReplace.Sessions == normalAfterReplace.Sessions &&
                normalBeforeReplace.Tabs == normalAfterReplace.Tabs &&
                normalBeforeReplace.TabIds == normalAfterReplace.TabIds &&
                normalBeforeReplace.SlotSig == normalAfterReplace.SlotSig &&
                normalAfterReplace.Local == normalBeforeReplace.Local &&
                normalAfterReplace.Active == normalBeforeReplace.Local &&
                normalAfterReplace.SessionId.Length > 0 &&
                normalAfterReplace.SessionId != normalBeforeReplace.SessionId &&
                normalAfterReplace.Alive && normalAfterReplace.Rows == 0 &&
                normalAfterReplace.Title == normalAfterReplace.Local &&
                normalAfterReplace.OldDetached && oldNormalClosed &&
                normalNewInfo.Contains("role= ") && normalNewInfo.Contains("slot= ") &&
                normalNewInfo.Contains($"exec={probeWs}") && normalNewInfo.Contains($"sessionCwd={probeWs}") &&
                normalNewBadge.Length == 0 &&
                normalReplaceSend == SendDispatchResult.Sent &&
                normalReplaceAgent == rawNormalReplace &&
                normalReplaceUsers.Count == 1 && normalReplaceUsers[0] == rawNormalReplace,
                $"seed={ordinarySeedSend}/rows={normalBeforeReplace.Rows} before=(local='{normalBeforeReplace.Local}',id='{normalBeforeReplace.SessionId}',sessions={normalBeforeReplace.Sessions},tabs={normalBeforeReplace.Tabs},slots='{Shorten(normalBeforeReplace.SlotSig, 100)}') " +
                $"after=(local='{normalAfterReplace.Local}',id='{normalAfterReplace.SessionId}',alive={normalAfterReplace.Alive},rows={normalAfterReplace.Rows},title='{normalAfterReplace.Title}',active='{normalAfterReplace.Active}',sessions={normalAfterReplace.Sessions},tabs={normalAfterReplace.Tabs},oldDetached={normalAfterReplace.OldDetached},oldClosed={oldNormalClosed}) " +
                $"info='{Shorten(normalNewInfo, 140)}' badge='{normalNewBadge}' slotSame={normalBeforeReplace.SlotSig == normalAfterReplace.SlotSig} " +
                $"send={normalReplaceSend} eq={normalReplaceAgent == rawNormalReplace} users={normalReplaceUsers.Count} last='{Shorten(normalReplaceUsers.LastOrDefault() ?? "", 100)}'");
            Save();

            // ── MW16d：双击工作区 / LaunchAgentCommand 仍是新开额外会话（不替换当前会话） ──
            var extraBefore = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                var r = state?.Sessions.FirstOrDefault(x => x.LocalId == normalLocal);
                return new
                {
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    SessionId = r?.SessionId ?? "",
                    Alive = r?.Session?.IsAlive == true,
                };
            });
            await Dispatcher.UIThread.InvokeAsync(() => vm.LaunchAgentCommand.Execute(FindRow(vm)));
            var extraAdded = await MwWaitAsync(() =>
                vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count == extraBefore.Sessions + 1 &&
                vm.ProbeActiveLocalId.Length > 0 && vm.ProbeActiveLocalId != normalLocal, 30000);
            if (extraAdded) await vm.ProbeWaitReadyAsync(60000);
            extraLocal = vm.ProbeActiveLocalId;
            var extraInfo = extraAdded ? vm.ProbeSessionSlotInfo(probeWs, extraLocal) : "<not-added>";
            var extraAfter = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                var oldNormal = state?.Sessions.FirstOrDefault(x => x.LocalId == normalLocal);
                return new
                {
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    Sessions = state?.Sessions.Count ?? -1,
                    OldNormalId = oldNormal?.SessionId ?? "",
                    OldNormalAlive = oldNormal?.Session?.IsAlive == true,
                };
            });
            Check("MW16d/workspace-launch-adds",
                extraAdded && extraLocal.Length > 0 && extraLocal != normalLocal &&
                extraAfter.Sessions == extraBefore.Sessions + 1 &&
                extraAfter.Tabs == extraBefore.Tabs + 1 &&
                extraAfter.TabIds.Contains(extraLocal, StringComparison.Ordinal) &&
                extraAfter.TabIds.Contains(normalLocal, StringComparison.Ordinal) &&
                extraAfter.OldNormalId == extraBefore.SessionId && extraAfter.OldNormalAlive &&
                extraInfo.Contains("role= ") && extraInfo.Contains("slot= ") &&
                extraInfo.Contains($"exec={probeWs}") && extraInfo.Contains($"sessionCwd={probeWs}"),
                $"before=(sessions={extraBefore.Sessions},tabs={extraBefore.Tabs},normalId='{extraBefore.SessionId}',alive={extraBefore.Alive}) " +
                $"added={extraAdded} extra='{extraLocal}' after=(sessions={extraAfter.Sessions},tabs={extraAfter.Tabs},tabIds=[{extraAfter.TabIds}],normalId='{extraAfter.OldNormalId}',normalAlive={extraAfter.OldNormalAlive}) " +
                $"info='{Shorten(extraInfo, 140)}'");
            Save();
            if (extraAdded && extraLocal.Length > 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeCloseSession(extraLocal));
                await MwWaitAsync(() => vm.ProbeRowCount(extraLocal) < 0 &&
                    vm.ProbeWorkspaceAt(probeWs)?.Sessions.Any(r => r.LocalId == extraLocal) == false, 15000);
            }
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActivate(normalLocal));

            // ── MW17：原地新会话启动失败（无效 agent 预设）时保留原会话，不出现双会话或丢会话 ──
            SessionRuntime? failOldRuntime = null;
            var failBefore = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                failOldRuntime = state?.Sessions.FirstOrDefault(r => r.LocalId == normalLocal);
                if (failOldRuntime is not null) failOldRuntime.Title = "失败时保留的原会话";
                var cfg = MasterWorkerStore.Load(probeWs);
                return new
                {
                    Local = failOldRuntime?.LocalId ?? "",
                    SessionId = failOldRuntime?.SessionId ?? "",
                    Alive = failOldRuntime?.Session?.IsAlive == true,
                    Rows = failOldRuntime?.Rows.Count ?? -1,
                    Title = failOldRuntime?.TrajectoryTitle ?? "",
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    Active = state?.ActiveSession?.LocalId ?? "",
                    Preset = state?.SelectedAgent,
                };
            });
            var badPreset = new AgentPreset("probe-bad", "Probe Bad Agent",
                Path.Combine(Path.GetTempPath(), "coax-no-such-agent-" + tag + ".exe"),
                [], new Dictionary<string, string>(), []);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (vm.ProbeWorkspaceAt(probeWs) is { } state) state.SelectedAgent = badPreset;
            });
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewSessionCommand.ExecuteAsync(null));
            await Task.Delay(300);
            var failAfter = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var state = vm.ProbeWorkspaceAt(probeWs);
                var r = state?.Sessions.FirstOrDefault(x => x.LocalId == normalLocal);
                var cfg = MasterWorkerStore.Load(probeWs);
                return new
                {
                    Local = r?.LocalId ?? "",
                    SessionId = r?.SessionId ?? "",
                    Alive = r?.Session?.IsAlive == true,
                    Rows = r?.Rows.Count ?? -1,
                    Title = r?.TrajectoryTitle ?? "",
                    Active = state?.ActiveSession?.LocalId ?? "",
                    SameRuntime = failOldRuntime is not null && ReferenceEquals(r, failOldRuntime),
                    Sessions = state?.Sessions.Count ?? -1,
                    Tabs = vm.SessionTabs.Count,
                    TabIds = string.Join(",", vm.SessionTabs.Select(t => t.LocalId)),
                    PresetId = vm.SelectedAgent?.Id ?? "",
                };
            });
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (failBefore.Preset is { } preset && vm.ProbeWorkspaceAt(probeWs) is { } state)
                    state.SelectedAgent = preset;
            });
            var failToast = toastWatch.Snapshot().Any(t => t.Contains("New session failed", StringComparison.Ordinal));
            var failLog = vm.ProbeLogsContaining("原地新建会话失败", 3);
            Check("MW17/inplace-new-failure-keeps-original",
                failBefore.Alive && failBefore.SessionId.Length > 0 && failBefore.Rows > 0 &&
                failAfter.SameRuntime && failAfter.Alive &&
                failAfter.Local == failBefore.Local && failAfter.SessionId == failBefore.SessionId &&
                failAfter.Active == failBefore.Local && failAfter.Rows == failBefore.Rows &&
                failAfter.Title == failBefore.Title &&
                failAfter.Sessions == failBefore.Sessions && failAfter.Tabs == failBefore.Tabs &&
                failAfter.TabIds == failBefore.TabIds &&
                failAfter.PresetId == (failBefore.Preset?.Id ?? "") &&
                failToast && failLog.Contains("原地新建会话失败", StringComparison.Ordinal),
                $"before=(local='{failBefore.Local}',id='{failBefore.SessionId}',alive={failBefore.Alive},rows={failBefore.Rows},title='{failBefore.Title}',sessions={failBefore.Sessions},tabs={failBefore.Tabs},preset='{failBefore.Preset?.Id}') " +
                $"after=(local='{failAfter.Local}',id='{failAfter.SessionId}',alive={failAfter.Alive},rows={failAfter.Rows},title='{failAfter.Title}',active='{failAfter.Active}',sameRuntime={failAfter.SameRuntime},sessions={failAfter.Sessions},tabs={failAfter.Tabs},preset='{failAfter.PresetId}') " +
                $"toast={failToast} log='{Shorten(failLog, 140)}'");
            Save();
        }
        catch (Exception ex)
        {
            Add($"[FATAL] {ex.GetType().Name}: {ex.Message}");
            Add(ex.StackTrace ?? "");
            failed++;
        }
        finally
        {
            elicitation?.Dispose();
            toastWatch?.Dispose();
            if (feishu is not null) feishu.Dispose();
            try { FeishuChannelStore.Delete("probe-mw"); } catch (Exception) { /* 隔离 home */ }
            try
            {
                if (_vm is { } restoreVm && restoreVm.WorkerWaitImmediate != originalWorkerWaitImmediate)
                    await Dispatcher.UIThread.InvokeAsync(() => restoreVm.ToggleWorkerWaitImmediateCommand.Execute(null));
            }
            catch (Exception)
            {
                // 恢复开关失败不影响清理。
            }

            CopyEvidenceFile(MasterWorkerStore.ConfigPath(probeWs), "91-master-worker-final.master-worker.json");
            CopyEvidenceFile(Path.Combine(probeWs, ".vscode", ".wci", "master-worker", "notifications.jsonl"),
                "91-master-worker-final.notifications.jsonl");
            foreach (var local in new[] { masterLocal, workerLocal, autoDev0Local, autoDev1Local, reopenedLocal, normalLocal, extraLocal, dev2Local })
            {
                if (string.IsNullOrEmpty(local) || _vm is not { } closing || closing.ProbeRowCount(local) < 0) continue;
                try
                {
                    closing.ProbeCloseSession(local);
                    var closed = await MwWaitAsync(() => _vm is { } v && v.ProbeRowCount(local) < 0, 20000);
                    Add($"[CLEANUP] close-session local='{local}' closed={closed}");
                }
                catch (Exception ex)
                {
                    Add($"[CLEANUP] close-session local='{local}' failed {ex.GetType().Name}: {ex.Message}");
                }
            }
            foreach (var summaryDir in seededSummaryDirs)
            {
                try
                {
                    if (Directory.Exists(summaryDir)) Directory.Delete(summaryDir, true);
                }
                catch (Exception)
                {
                    // 隔离目录留待外层清理。
                }
            }
            try
            {
                if (_vm is not null && !string.Equals(_vm.Cwd, original, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(original))
                {
                    await OpenWorkspaceInProcessAsync(original, null);
                    await Task.Delay(600);
                }
            }
            catch (Exception ex)
            {
                Add($"[CLEANUP] back-to-origin failed {ex.GetType().Name}: {ex.Message}");
            }
            try { WorkspaceLauncher.Forget(probeWs); } catch (Exception) { /* 注册表不可写 */ }
            try { _vm?.RefreshWorkspacesCommand.Execute(null); } catch (Exception) { /* 退出前刷新 */ }
            try { await vm.ProbeReleaseWorkspaceAsync(probeWs); } catch (Exception) { /* 已停止 */ }
            string deleted;
            // 目录联接先单独删链接本身（.NET 递归删除遇到 junction 会拒绝），再由有界重试删整棵工作区。
            MwRemoveJunctionsUnder(probeWs);
            // 子进程（MockAgent / AcpHost）退出与新工作区运行时释放有短暂句柄延迟：有界重试删除。
            for (var attempt = 0; attempt < 24 && Directory.Exists(probeWs); attempt++)
            {
                try { Directory.Delete(probeWs, true); }
                catch (Exception) { MwRemoveJunctionsUnder(probeWs); await Task.Delay(250); }
            }
            if (!Directory.Exists(probeWs)) deleted = "deleted";
            else
            {
                try
                {
                    MwRemoveJunctionsUnder(probeWs);
                    Directory.Delete(probeWs, true);
                    deleted = Directory.Exists(probeWs) ? "failed" : "deleted";
                }
                catch (Exception)
                {
                    deleted = Directory.Exists(probeWs) ? "failed" : "absent";
                }
            }
            Add($"[CLEANUP] workspace={probeWs} delete={deleted}");
            Check("MW90/restore",
                !string.Equals(_vm?.Cwd, probeWs, StringComparison.OrdinalIgnoreCase) &&
                (deleted is "deleted" or "absent"),
                $"cwd='{_vm?.Cwd}' probeWsDir='{deleted}'");
            Save();
        }
    }

    private static async Task<IReadOnlyList<string>> MwWaitFeishuBodiesAsync(
        MwFeishuServer? server, string needle, int timeoutMs)
    {
        if (server is null) return [];
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        IReadOnlyList<string> bodies = [];
        while (true)
        {
            bodies = await server.WaitForBodiesAsync(0, 0);
            if (bodies.Count > 0 && bodies[^1].Contains(needle, StringComparison.Ordinal)) return bodies;
            if (Environment.TickCount64 >= deadline) return bodies;
            await Task.Delay(50);
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> MwRunProcessAsync(
        string fileName, IReadOnlyList<string> args, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return (-1, "", "process did not start");
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
        var outTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource(15000);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
            return (-1, "", "process timed out");
        }
        var stdout = await outTask;
        var stderr = await errTask;
        return (process.ExitCode, stdout, stderr);
    }

    private static async Task<(int ExitCode, string Output, string Error)> MwGitAsync(string dir,
        params string[] args)
    {
        var all = new List<string> { "-C", dir };
        all.AddRange(args);
        return await MwRunProcessAsync("git", all, dir);
    }

    private static async Task<(bool Ok, string Detail)> MwCreateJunctionAsync(string linkPath, string targetPath)
    {
        var result = await MwRunProcessAsync("cmd.exe", ["/c", "mklink", "/J", linkPath, targetPath],
            Path.GetTempPath());
        var detail = $"{result.Output} {result.Error}".Trim();
        return (result.ExitCode == 0 && Directory.Exists(linkPath), detail);
    }

    private static string MwJunctionTarget(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return "";
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return "";
            var raw = new DirectoryInfo(path).LinkTarget;
            if (string.IsNullOrEmpty(raw)) return "";
            var resolved = Path.IsPathRooted(raw) ? raw : Path.Combine(Path.GetDirectoryName(path) ?? "", raw);
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static bool MwSamePath(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
        try
        {
            var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
            var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>探针清理：先删目录联接本身，避免递归删除遇到 junction 失败或误删目标内容。</summary>
    private static void MwRemoveJunctionsUnder(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(current); }
            catch (Exception) { continue; }
            foreach (var entry in entries)
            {
                FileAttributes attrs;
                try { attrs = File.GetAttributes(entry); }
                catch (Exception) { continue; }
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    try
                    {
                        if ((attrs & FileAttributes.Directory) != 0) Directory.Delete(entry, false);
                        else File.Delete(entry);
                    }
                    catch (Exception)
                    {
                        // 清理尽力而为。
                    }
                    continue;
                }
                if ((attrs & FileAttributes.Directory) != 0) stack.Push(entry);
            }
        }
    }

    private static void MwForceDeleteTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        MwRemoveJunctionsUnder(dir);
        try
        {
            Directory.Delete(dir, true);
            return;
        }
        catch (Exception)
        {
            // git 对象文件在 Windows 上是只读的：清掉只读属性后再删。
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch (Exception) { /* 忽略 */ }
            }
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(sub, FileAttributes.Normal); } catch (Exception) { /* 忽略 */ }
            }
            try { File.SetAttributes(dir, FileAttributes.Normal); } catch (Exception) { /* 忽略 */ }
            Directory.Delete(dir, true);
        }
        catch (Exception)
        {
            // 临时目录清理失败不影响探针断言。
        }
    }

    private static async Task<bool> MwWaitAsync(Func<bool?> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            if (await Dispatcher.UIThread.InvokeAsync(condition) is true) return true;
            await Task.Delay(100);
        }
        return false;
    }

    private sealed record MwToolResult(int Status, JsonObject Structured, bool IsError, string Raw);

    private static async Task<MwToolResult> MwToolAsync(MainWindowViewModel vm, string cwd, string tool,
        JsonObject args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = tool,
                ["arguments"] = args,
            },
        }.ToJsonString();
        var (status, raw) = await vm.ProbeMcpCallAsync(cwd, "/mcp/master", "master", body);
        var root = raw is not null ? JsonNode.Parse(raw) as JsonObject : null;
        var result = root?["result"] as JsonObject;
        var structured = result?["structuredContent"] as JsonObject ?? new JsonObject();
        var isError = result?["isError"] is JsonValue ev && ev.TryGetValue<bool>(out var value) && value;
        return new MwToolResult(status, structured, isError, raw ?? "");
    }

    private static string Shorten(string text, int max)
    {
        var flat = text.Replace("\r", " ").Replace("\n", "\\n");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    private sealed record MwVisualProbe(bool Ok, string Detail);

    private static double RelativeLuminance(Color c)
    {
        static double Linear(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private static double ContrastRatio(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private async Task<MwVisualProbe> ProbeMwVisualAsync(string workspacePath, bool expectMw, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        MwVisualProbe last = new(false, "not-run");
        while (true)
        {
            last = await Dispatcher.UIThread.InvokeAsync(() => ProbeMwVisual(workspacePath, expectMw));
            if (last.Ok || Environment.TickCount64 >= deadline) return last;
            await Task.Delay(100);
        }
    }

    /// <summary>真实可视树回读主从工作区侧栏标记：分组底色/描边/左侧强调条、MW 实心徽章、Master/Worker 槽位徽章。</summary>
    private MwVisualProbe ProbeMwVisual(string workspacePath, bool expectMw)
    {
        var tree = this.FindControl<ItemsControl>("WorkspaceTree");
        if (tree is null) return new(false, "no WorkspaceTree");
        var descendants = tree.GetVisualDescendants().ToList();
        var group = descendants.OfType<Border>().FirstOrDefault(b =>
            b.Classes.Contains("sideWsGroup") &&
            b.DataContext is WorkspaceRow w &&
            string.Equals(w.Path, workspacePath, StringComparison.OrdinalIgnoreCase));
        if (group is null) return new(false, "group missing");
        var hasMw = group.Classes.Contains("mw");
        var groupBg = group.Background as ISolidColorBrush;
        var groupBorder = group.BorderBrush as ISolidColorBrush;
        var rail = group.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("sideMwRail"));
        var badge = group.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("mwBadge"));
        var badgeText = badge?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
        var badgeBg = badge?.Background as ISolidColorBrush;
        var badgeFg = badgeText?.Foreground as ISolidColorBrush;
        var slots = group.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("slotBadge") && b.IsVisible).ToList();
        var master = slots.Where(b => b.Classes.Contains("master")).ToList();
        var worker = slots.Where(b => b.Classes.Contains("worker")).ToList();
        var masterBg = master.FirstOrDefault()?.Background as ISolidColorBrush;
        var workerBorder = worker.FirstOrDefault()?.BorderBrush as ISolidColorBrush;
        var workerThickness = worker.FirstOrDefault()?.BorderThickness.Left ?? 0;
        var contrast = badgeBg is not null && badgeFg is not null ? ContrastRatio(badgeBg.Color, badgeFg.Color) : 0;
        var normalGroup = descendants.OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("sideWsGroup") && !b.Classes.Contains("mw") &&
                b.DataContext is WorkspaceRow nw &&
                !string.Equals(nw.Path, workspacePath, StringComparison.OrdinalIgnoreCase));
        var normalBg = normalGroup?.Background as ISolidColorBrush;
        var icon = group.GetVisualDescendants().OfType<CoaxIcon>()
            .FirstOrDefault(i => i.Classes.Contains("sideWsIcon"));
        var iconFg = icon?.Foreground as ISolidColorBrush;
        var iconMw = icon?.Classes.Contains("mw") == true;
        var normalIcon = normalGroup?.GetVisualDescendants().OfType<CoaxIcon>()
            .FirstOrDefault(i => i.Classes.Contains("sideWsIcon"));
        var normalIconFg = normalIcon?.Foreground as ISolidColorBrush;
        var wsRow = group.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("sideWsRow"));
        var wsRowMw = wsRow?.Classes.Contains("mw") == true;
        var wsRowBg = wsRow?.Background as ISolidColorBrush;
        static string B(ISolidColorBrush? b) =>
            b is null ? "null" : $"A{b.Color.A}/{b.Color.R:X2}{b.Color.G:X2}{b.Color.B:X2}";
        var detail = $"mw={hasMw} bg={B(groupBg)} border={B(groupBorder)} bt={group.BorderThickness.Left:0.#} " +
                     $"rail={rail is { IsVisible: true }}/{rail?.Width:0.#} badge={badge is { IsVisible: true }}/'{badgeText?.Text}'/" +
                     $"{B(badgeBg)}/{B(badgeFg)}/contrast={contrast:0.0} slots={slots.Count}/master={master.Count}({B(masterBg)})/" +
                     $"worker={worker.Count}({B(workerBorder)}/{workerThickness:0.#}) " +
                     $"iconMw={iconMw} iconFg={B(iconFg)} normalIconFg={B(normalIconFg)} " +
                     $"rowMw={wsRowMw} rowBg={B(wsRowBg)} normalBg={B(normalBg)}";
        if (expectMw)
        {
            var ok = hasMw &&
                     groupBg is { Color.A: > 0 and < 200 } &&
                     groupBorder is { Color.A: > 0 } && group.BorderThickness.Left >= 1 &&
                     rail is { IsVisible: true } && rail.Width >= 3 &&
                     badge is { IsVisible: true } && badgeText?.Text == "MW" &&
                     badgeBg is { Color.A: 255 } && contrast >= 4.5 &&
                     master.Count >= 1 && masterBg is { Color.A: 255 } &&
                     worker.Count >= 1 && workerBorder is { Color.A: > 0 } && workerThickness >= 1 &&
                     icon is not null && iconMw && iconFg is not null &&
                     (normalIconFg is null || iconFg.Color != normalIconFg.Color) &&
                     wsRow is not null && wsRowMw &&
                     (normalGroup is null || normalBg is null || normalBg.Color.A == 0);
            return new(ok, detail);
        }
        var off = !hasMw &&
                  (groupBg is null || groupBg.Color.A == 0) &&
                  group.BorderThickness.Left == 0 &&
                  rail is not { IsVisible: true } &&
                  badge is not { IsVisible: true } &&
                  icon is not null && !iconMw && iconFg is not null &&
                  (normalIconFg is null || iconFg.Color == normalIconFg.Color) &&
                  wsRow is not null && !wsRowMw &&
                  (normalGroup is null || normalBg is null || normalBg.Color.A == 0);
        return new(off, detail);
    }

    /// <summary>短暂切到折叠 rail 形态回读工作区按钮的主从高亮样式，读完恢复原形态。</summary>
    private async Task<MwVisualProbe> ProbeMwRailAsync(MainWindowViewModel vm, string workspacePath, bool expectMw,
        int timeoutMs = 4000, string? evidenceSuffix = null, string? evidenceDir = null)
    {
        var previous = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var prev = vm.SidebarRailShown;
            vm.SidebarRailShown = true;
            return prev;
        });
        try
        {
            await Task.Delay(150);
            var deadline = Environment.TickCount64 + timeoutMs;
            MwVisualProbe last = new(false, "not-run");
            while (true)
            {
                last = await Dispatcher.UIThread.InvokeAsync(() => ProbeMwRail(workspacePath, expectMw));
                if (last.Ok || Environment.TickCount64 >= deadline) break;
                await Task.Delay(100);
            }
            if (evidenceSuffix is { Length: > 0 } && evidenceDir is { Length: > 0 } &&
                Environment.GetEnvironmentVariable("COAX_PROBE_FAST") != "1")
            {
                await Task.Delay(150);
                await ShotAsync(evidenceDir, "91-master-worker-" + evidenceSuffix);
                await DumpTreeAsync(evidenceDir, "91-master-worker-" + evidenceSuffix);
            }
            return last;
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.SidebarRailShown = previous);
        }
    }

    private MwVisualProbe ProbeMwRail(string workspacePath, bool expectMw)
    {
        var rail = this.FindControl<StackPanel>("SidebarRail");
        if (rail is null) return new(false, "no SidebarRail");
        var buttons = rail.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("wsRailBtn")).ToList();
        var btn = buttons.FirstOrDefault(b =>
            b.DataContext is WorkspaceRow w &&
            string.Equals(w.Path, workspacePath, StringComparison.OrdinalIgnoreCase));
        if (btn is null) return new(false, $"rail button missing (buttons={buttons.Count})");
        var hasMw = btn.Classes.Contains("mw");
        var bg = btn.Background as ISolidColorBrush;
        var border = btn.BorderBrush as ISolidColorBrush;
        var thickness = btn.BorderThickness.Left;
        var glyph = btn.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("wsRailGlyph"));
        var glyphMw = glyph?.Classes.Contains("mw") == true;
        var fg = glyph?.Foreground as ISolidColorBrush;
        static string B(ISolidColorBrush? b) =>
            b is null ? "null" : $"A{b.Color.A}/{b.Color.R:X2}{b.Color.G:X2}{b.Color.B:X2}";
        var detail = $"railButton mw={hasMw} bg={B(bg)} border={B(border)} bt={thickness:0.#} " +
                     $"glyph='{glyph?.Text}' glyphMw={glyphMw} fg={B(fg)} visible={btn.IsEffectivelyVisible} " +
                     $"railVisible={rail.IsEffectivelyVisible}";
        var ok = expectMw
            ? hasMw && btn.IsEffectivelyVisible && rail.IsEffectivelyVisible &&
              bg is { Color.A: > 0 } && border is { Color.A: > 0 } && thickness >= 1 &&
              glyph is not null && glyphMw && fg is { Color.A: 255 }
            : !hasMw && !glyphMw && (bg is null || bg.Color.A == 0);
        return new(ok, detail);
    }

    private static string? MwSeedSummary(string cwd, string sessionId, string title, List<string> createdDirs)
    {
        var now = DateTimeOffset.UtcNow.ToString("o");
        var body = new JsonObject
        {
            ["info"] = new JsonObject
            {
                ["id"] = sessionId,
                ["cwd"] = cwd,
                ["title"] = title,
            },
            ["session_summary"] = title,
            ["created_at"] = now,
            ["updated_at"] = now,
            ["current_model_id"] = "grok-4.7",
            ["num_chat_messages"] = 12,
        };
        foreach (var dir in GrokSessionDisk.EncodeGrokSessionCwdCandidates(cwd))
        {
            var target = Path.Combine(GrokSessionDisk.GetGrokSessionsRoot(), dir, sessionId);
            try
            {
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "summary.json"), body.ToJsonString());
                createdDirs.Add(target);
                return target;
            }
            catch (Exception)
            {
                // 换下一个编码候选。
            }
        }
        return null;
    }

    /// <summary>记录整个探针期间出现过的 toast 文本（3.2 s 自动消失，轮询防漏）。</summary>
    private sealed class ToastWatcher : IDisposable
    {
        private readonly MainWindowViewModel _vm;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<string, byte> _seen = new(StringComparer.Ordinal);

        private ToastWatcher(MainWindowViewModel vm)
        {
            _vm = vm;
            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        var texts = await Dispatcher.UIThread.InvokeAsync(() => _vm.ProbeToastTexts());
                        foreach (var text in texts) _seen[text] = 1;
                        await Task.Delay(50, _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception)
                    {
                        // 退出期调度器关闭，忽略。
                    }
                }
            });
        }

        public static ToastWatcher Start(MainWindowViewModel vm) => new(vm);

        public IReadOnlyList<string> Snapshot() => _seen.Keys.ToList();

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (Exception) { /* 已释放 */ }
            _cts.Dispose();
        }
    }

    /// <summary>自动提交探针工作区里出现的 mock elicitation 表单（等同用户点提交），让完整回合不挂起。</summary>
    private sealed class ElicitationAutoResponder : IDisposable
    {
        private readonly MainWindowViewModel _vm;
        private readonly string _cwd;
        private readonly CancellationTokenSource _cts = new();

        private ElicitationAutoResponder(MainWindowViewModel vm, string cwd)
        {
            _vm = vm;
            _cwd = cwd;
            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            var state = _vm.ProbeWorkspaceAt(_cwd);
                            if (state is null) return;
                            foreach (var runtime in state.Sessions.ToList())
                            {
                                foreach (var row in runtime.Rows.ToList())
                                {
                                    if (row is ElicitationCardRow { IsResolved: false } card)
                                        card.SubmitCommand.Execute(null);
                                }
                            }
                        });
                        await Task.Delay(50, _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception)
                    {
                        // 退出期调度器关闭，忽略。
                    }
                }
            });
        }

        public static ElicitationAutoResponder Start(MainWindowViewModel vm, string cwd) => new(vm, cwd);

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (Exception) { /* 已释放 */ }
            _cts.Dispose();
        }
    }

    /// <summary>本地最小 HTTP 接收端（飞书 webhook 假端点），捕获 POST 请求体并回 200 {"code":0}。</summary>
    private sealed class MwFeishuServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<string> _bodies = new();

        private MwFeishuServer(TcpListener listener, string url)
        {
            _listener = listener;
            Url = url;
            _ = Task.Run(AcceptLoopAsync);
        }

        public string Url { get; }

        public static MwFeishuServer Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            return new MwFeishuServer(listener, $"http://127.0.0.1:{port}/hook");
        }

        public async Task<IReadOnlyList<string>> WaitForBodiesAsync(int count, int timeoutMs)
        {
            var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            while (_bodies.Count < count && Environment.TickCount64 < deadline)
                await Task.Delay(50);
            return _bodies.ToArray();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    using var stream = client.GetStream();
                    var body = await ReadRequestAsync(stream, _cts.Token);
                    if (body is not null) _bodies.Enqueue(body);
                    var response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 11\r\n" +
                        "Connection: close\r\n\r\n{\"code\":0}");
                    await stream.WriteAsync(response, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    // 客户端提前关闭 / 监听停止，继续接收下一条。
                }
            }
        }

        private static async Task<string?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[8192];
            using var collected = new MemoryStream();
            var headerEnd = -1;
            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read <= 0) return null;
                collected.Write(buffer, 0, read);
                headerEnd = FindHeaderEnd(collected.GetBuffer(), (int)collected.Length);
                if (collected.Length > 1_000_000) return null;
            }
            var bytes = collected.GetBuffer();
            var length = (int)collected.Length;
            var headerText = Encoding.ASCII.GetString(bytes, 0, headerEnd);
            var contentLength = 0;
            foreach (var line in headerText.Split("\r\n"))
            {
                if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) continue;
                _ = int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
            }
            var bodyStart = headerEnd + 4;
            var total = bodyStart + Math.Max(0, contentLength);
            while (collected.Length < total)
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read <= 0) break;
                collected.Write(buffer, 0, read);
            }
            bytes = collected.GetBuffer();
            length = (int)collected.Length;
            if (length <= bodyStart) return "";
            var count = Math.Min(Math.Max(0, contentLength), length - bodyStart);
            return Encoding.UTF8.GetString(bytes, bodyStart, count);
        }

        private static int FindHeaderEnd(byte[] bytes, int length)
        {
            for (var i = 0; i + 3 < length; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (Exception) { /* 已释放 */ }
            try { _listener.Stop(); } catch (Exception) { /* 已停止 */ }
            _cts.Dispose();
        }
    }
}
#endif
