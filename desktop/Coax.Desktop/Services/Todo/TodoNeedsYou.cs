using System;

namespace Coax.Desktop.Services.Todo;

/// <summary>
/// TODO 页「需你处理」分区的唯一判定（设计文档 §3.4）：TODO 页与 Super 监视共用，禁止两处各写一份。
/// <c>Paused</c> 不属于需你处理（下次接管时继续）。
/// </summary>
public static class TodoNeedsYou
{
    public static bool IsNeedsYou(TodoStatus status) => status is TodoStatus.Blocked or TodoStatus.Failed;
}
