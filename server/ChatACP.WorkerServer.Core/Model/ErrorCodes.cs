namespace ChatACP.WorkerServer.Core;

/// <summary>
/// 错误码全集 — 与 src/acp-module/workers（TS 版）逐字对齐（设计文档 §4）。
/// 注意 CHAIN_DEPTH_LIMIT 不是 thrown 错误码，而是 next 链回退时 nextHopError 的文本标记。
/// </summary>
public static class ErrorCodes
{
    public const string MissingParam = "MISSING_PARAM";
    public const string InvalidParam = "INVALID_PARAM";
    public const string UnknownMode = "UNKNOWN_MODE";
    public const string ForbiddenMode = "FORBIDDEN_MODE";
    public const string Internal = "INTERNAL";
    public const string WorkerBusy = "WORKER_BUSY";
    public const string PrimaryCreateLocked = "PRIMARY_CREATE_LOCKED";
    public const string AllBusy = "ALL_BUSY";
    public const string MaxWorkers = "MAX_WORKERS";
    public const string MaxProcesses = "MAX_PROCESSES";
    public const string DeveloperLimit = "DEVELOPER_LIMIT";
    public const string UnknownAgent = "UNKNOWN_AGENT";
    public const string WorkerNotFound = "WORKER_NOT_FOUND";
    public const string SessionNotFound = "SESSION_NOT_FOUND";
    public const string HistoryUnsupported = "HISTORY_UNSUPPORTED";
    public const string WaitTimeout = "WAIT_TIMEOUT";
    public const string SetModelFailed = "SET_MODEL_FAILED";
    public const string SwitchWhileBusy = "SWITCH_WHILE_BUSY";
    public const string WriteForbidden = "WRITE_FORBIDDEN";
    public const string WriteOutsideWorkspace = "WRITE_OUTSIDE_WORKSPACE";
    public const string DirtyFileConflict = "DIRTY_FILE_CONFLICT";
    public const string StaleWrite = "STALE_WRITE";
    public const string WriteFailed = "WRITE_FAILED";
    public const string WriteVerifyFailed = "WRITE_VERIFY_FAILED";
    public const string NotifyModeConflict = "NOTIFY_MODE_CONFLICT";
    public const string InvalidNotifyMode = "INVALID_NOTIFY_MODE";
    public const string NotifyMcpOnly = "NOTIFY_MCP_ONLY";
    public const string NotifyPrimaryOnly = "NOTIFY_PRIMARY_ONLY";
    public const string NotifyNoPrimary = "NOTIFY_NO_PRIMARY";
    public const string NotifyNextUnsupported = "NOTIFY_NEXT_UNSUPPORTED";
    public const string NotifyWorkflowNode = "NOTIFY_WORKFLOW_NODE";
    public const string WorkflowTooLarge = "WORKFLOW_TOO_LARGE";
    public const string WorkflowBusy = "WORKFLOW_BUSY";
    public const string WorkflowValidation = "WORKFLOW_VALIDATION";
    public const string Cancelled = "CANCELLED";
    public const string Busy = "BUSY";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string BadJson = "BAD_JSON";
    public const string NotFound = "NOT_FOUND";
    public const string UnknownTool = "UNKNOWN_TOOL";
    public const string NoAskHandler = "NO_ASK_HANDLER";
    public const string CwdOutsideWorkspace = "CWD_OUTSIDE_WORKSPACE";
    public const string NoWorkspace = "NO_WORKSPACE";
    public const string UnknownAction = "UNKNOWN_ACTION";
    public const string BridgeUnavailable = "BRIDGE_UNAVAILABLE";
    public const string ViewImageFailed = "VIEW_IMAGE_FAILED";

    /// <summary>next 链回退时 nextHopError 文本中携带的深度标记（非 thrown code）。</summary>
    public const string ChainDepthLimitText = "CHAIN_DEPTH_LIMIT";
}

/// <summary>可抛出的领域错误：Api 层把它转成 {ok:false, error:{code,message}}。</summary>
public sealed class WorkerServerException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
