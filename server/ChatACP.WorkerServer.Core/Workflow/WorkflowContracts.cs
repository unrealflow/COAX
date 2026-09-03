// WorkflowContracts.cs — 冻结契约缺口（设计文档 §4/§7；本文件承载 Workflow 层
// 需要但 Interfaces.cs/Model 未覆盖的类型，供 Workers/集成方共用）。
//
// ── IWorkflowWorkerDispatch 响应约定（本层与 WorkerService 的 de-facto 契约）──
//
// AgentAsync(...) 返回 JsonObject（camelCase）：
//   {
//     "ok": bool,                // worker 回合是否成功完成（false = 失败终态）
//     "agentId": string,         // 本步骤实际使用的 workerId（成功/失败时）
//     "assistantText"?: string,  // 最终 assistant 文本
//     "exportPath"?: string,     // 本次回合导出的 markdown 路径
//     "lastError"?: string,      // ok:false 时的错误摘要
//     "skipped": true?           // 该 duty 无可用 worker → 引擎按跳过处理（步骤 DUTY_NOT_ENABLED）
//   }
//   返回 null 亦按 skipped 处理。`[workflow:<name> · agent:<seq> <duty> <label>]`
//   前缀、duty inject、prompt 截 12k、output_schema 指令与运行日志兜底段
//   （runLogPath）均由 dispatch 内部拼装（workflowHost.ts doAgent 的 host 侧部分）。
//
// HostToolAsync(...) 返回 JsonObject：
//   { "ok": true, "value": ... } 或 { "ok": false, "error": {"code","message"} }
//
// Primary 完成注入：引擎检测 dispatch 是否实现 IWorkflowPrimaryNotify，
// 实现则在 MCP 触发的 run 终态时收到 `[workflow <name>] <status> …` 文本。

using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core;

/// <summary>
/// run_workflow MCP 入参（workflowTypes.ts WorkflowRunToolRequest 同构）——
/// 权威定义在 Workers/WorkerService.Tool.cs（Core.Workers 命名空间优先解析），
/// 含集成层新增的 WorkspaceId 字段。此处不重复声明（CS0101）。
/// </summary>

/// <summary>
/// run_workflow / wait 的工具层附加字段（TS WorkflowRunToolData 同构）。
/// Model.WorkflowRun 为 sealed（冻结不可改），无法子类化 —— 引擎在
/// RunByPresetOrIdAsync / WaitAsync 里把 timedOut/hint 记到
/// ConditionalWeakTable，集成方经 WorkflowEngine.GetToolEnvelope(run) 取出后
/// 与 run 字段合并为扁平 JSON（camelCase：timedOut / hint）。
/// </summary>
public sealed record WorkflowToolEnvelope(bool? TimedOut, string? Hint);

/// <summary>Primary 注入扩展点：dispatch（WorkerService）可选实现；引擎经 as 探测。</summary>
public interface IWorkflowPrimaryNotify
{
    /// <summary>注入 Primary 侧栏（bridge worker_notify 同语义；离线时静默丢弃）。</summary>
    void NotifyPrimary(string workspaceId, string text);
}
