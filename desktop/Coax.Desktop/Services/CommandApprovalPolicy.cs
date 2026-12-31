using System;
using System.Collections.Generic;

namespace Coax.Desktop.Services;

/// <summary>审批判定类别（R1–R4）：入口卡只留给立即生效的破坏 / 外部可见 / 立即执行代码。</summary>
public enum CommandApprovalClass
{
    Open,
    DocumentWrite,
    LocalConfigWrite,
    Destructive,
    DeferredCode,
    ImmediateCode,
}

/// <summary>
/// 「是否需要用户授权」的统一判定（2026-12-31 策略）：
/// 文档级写入与本地可逆配置不弹卡；延后代码执行不在写入时弹卡，改挂到真正执行的位置（execution_gate）。
/// </summary>
public static class CommandApprovalPolicy
{
    public const string ExecutionReason = "execution_gate";

    /// <summary>执行点可能再被门禁的命令（用于能力面提示模型）。</summary>
    private static readonly HashSet<string> ExecutionGated = new(StringComparer.OrdinalIgnoreCase)
    {
        "todo.complete", "automation.enable", "automation.run",
    };

    /// <summary>入口审批原因；null 表示入口不弹卡。</summary>
    public static string? EntryReason(CoaxCommandDescriptor descriptor) =>
        descriptor.RequiresApproval ? "requires_approval"
        : descriptor.Destructive ? "destructive"
        : null;

    public static bool RequiresEntryCard(CoaxCommandDescriptor descriptor) => EntryReason(descriptor) is not null;

    public static bool MayRequireExecutionApproval(string name) => ExecutionGated.Contains(name);
}
