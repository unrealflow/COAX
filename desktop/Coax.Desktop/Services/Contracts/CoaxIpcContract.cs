namespace Coax.Desktop.Services.Contracts;

/// <summary>一条 IPC 消息的声明：通道、名称、方向与 schema 版本。</summary>
public sealed record IpcMessage(string Channel, string Name, string Direction, int Version);

/// <summary>PTY 宿主控制通道的请求动词（短连接，一行一条）。</summary>
public static class PtyControl
{
    public const string Ping = "PING";
    public const string List = "LIST";
    public const string Kill = "KILL";
    public const string KillAll = "KILLALL";
    public const string Tail = "TAIL";
}

/// <summary>PTY 附着通道的帧（行长前缀 + 定长载荷）。</summary>
public static class PtyFrame
{
    public const string Attach = "ATTACH";
    public const string Ok = "OK";
    public const string Reused = "REUSED";
    public const string Nonce = "NONCE";
    public const string Journal = "J";
    public const string Data = "D";
    public const string Exit = "E";
    public const string Input = "I";
    public const string Resize = "R";
    public const string Kill = "K";
    public const string Error = "ERR";
    public const char End = '.';
    public const char DataChar = 'D';
    public const char ExitChar = 'E';
    public const char InputChar = 'I';
    public const char JournalChar = 'J';
}

/// <summary>宿主工具桥（loopback HTTP）的固定入口。</summary>
public static class HostBridgeContract
{
    public const string RouteCall = "/call";
    public const string RouteHealth = "/health";
    public const string FieldName = "name";
    public const string FieldArguments = "arguments";
    public const string FieldResult = "result";
    public const string FieldError = "error";
}

/// <summary>
/// A4：进程间契约集中表。新增 / 改名消息先登记在这里，契约单测枚举全部条目；
/// 通道按「谁调用谁」分层：pty 控制、pty 附着、host bridge、ACP。
/// </summary>
public static class CoaxIpcContract
{
    /// <summary>契约版本：任何不兼容的字段调整都要 +1。</summary>
    public const int SchemaVersion = 1;

    /// <summary>
    /// A4：ACP NDJSON 信封的方法名全集。值直接引用 <see cref="Coax.Acp.GrokProtocol"/>，
    /// 避免契约表与线上常量漂移；<c>CoaxIpcContractTests</c> 用反射逐项对账。
    /// </summary>
    public static class Acp
    {
        // 客户端 → agent
        public const string Initialize = Coax.Acp.GrokProtocol.Initialize;
        public const string Authenticate = Coax.Acp.GrokProtocol.Authenticate;
        public const string SessionNew = Coax.Acp.GrokProtocol.SessionNew;
        public const string SessionLoad = Coax.Acp.GrokProtocol.SessionLoad;
        public const string SessionList = Coax.Acp.GrokProtocol.SessionList;
        public const string SessionPrompt = Coax.Acp.GrokProtocol.SessionPrompt;
        public const string SessionCancel = Coax.Acp.GrokProtocol.SessionCancel;
        public const string SessionClose = Coax.Acp.GrokProtocol.SessionClose;
        public const string SessionSetModel = Coax.Acp.GrokProtocol.SessionSetModel;
        public const string SessionSetMode = Coax.Acp.GrokProtocol.SessionSetMode;
        public const string SessionSetConfigOption = Coax.Acp.GrokProtocol.SessionSetConfigOption;
        public const string Billing = Coax.Acp.GrokProtocol.Billing;

        // agent → 客户端（反向请求）
        public const string FsReadTextFile = Coax.Acp.GrokProtocol.FsReadTextFile;
        public const string FsWriteTextFile = Coax.Acp.GrokProtocol.FsWriteTextFile;
        public const string SessionRequestPermission = Coax.Acp.GrokProtocol.SessionRequestPermission;
        public const string ElicitationCreate = Coax.Acp.GrokProtocol.ElicitationCreate;
        public const string TerminalCreate = Coax.Acp.GrokProtocol.TerminalCreate;
        public const string TerminalOutput = Coax.Acp.GrokProtocol.TerminalOutput;
        public const string TerminalWaitForExit = Coax.Acp.GrokProtocol.TerminalWaitForExit;
        public const string TerminalKill = Coax.Acp.GrokProtocol.TerminalKill;
        public const string TerminalRelease = Coax.Acp.GrokProtocol.TerminalRelease;

        // agent → 客户端（通知）
        public const string SessionUpdate = Coax.Acp.GrokProtocol.SessionUpdate;
        /// <summary>xAI 扩展方法名的会话更新（上下文压缩事件实测走这条，载荷与 SessionUpdate 同形）。</summary>
        public const string XaiSessionUpdate = Coax.Acp.GrokProtocol.XaiSessionUpdate;
        public const string SessionNotification = Coax.Acp.GrokProtocol.SessionNotification;
    }

    /// <summary>宿主工具桥转发的工具名（与 <c>HostToolBridge.ToolNames</c> 白名单一致）。</summary>
    public static class Tools
    {
        public const string RunTerminal = "run_terminal";
        public const string TerminalCreate = "terminal_create";
        public const string TerminalWaitForExit = "terminal_wait_for_exit";
        public const string TerminalOutput = "terminal_output";
        public const string KillTerminal = "kill_terminal";
        public const string ReleaseTerminal = "release_terminal";
        public const string TerminalSnapshot = "terminal_snapshot";
        public const string TerminalHistory = "terminal_history";
        public const string TerminalSelection = "terminal_selection";
        public const string TerminalLastCommand = "terminal_last_command";
        public const string TerminalCwd = "terminal_cwd";
        public const string TerminalList = "terminal_list";
        public const string TerminalSplit = "terminal_split";
        /// <summary>F5：向终端页签写入（等价 Orca <c>terminal send</c>）。</summary>
        public const string TerminalSend = "terminal_send";
        public const string ListDir = "list_dir";
        public const string CreateDirectory = "create_directory";
        public const string FileSearch = "file_search";
        public const string GrepSearch = "grep_search";
        public const string GetErrors = "get_errors";
        public const string FileOpen = "file_open";
        public const string FileDiff = "file_diff";
        public const string FileOpenChanged = "file_open_changed";

        /// <summary>F5：脚本面工具（CLI 转发）。</summary>
        public const string Worktree = "worktree";
        public const string Tab = "tab";
        public const string Automations = "automations";
        public const string Artifacts = "artifacts";
        public const string GoTo = "goto";
        public const string Snapshot = "snapshot";
        public const string Click = "click";
        /// <summary>UI remote surface: ui.tree / ui.click / ui.type / ui.key / ui.scroll / ui.drag.</summary>
        public const string Ui = "ui";

        /// <summary>TODO 上报（宿主工具桥的纯 HTTP 入口，与 MCP chatacp-todo 同一实现）。</summary>
        public const string TodoComplete = "todo_complete";
        public const string TodoBlock = "todo_block";
        public const string TodoNote = "todo_note";
    }

    /// <summary>A4: complete host-tool enumeration; the contract test compares it to the bridge.</summary>
    public static IReadOnlyList<string> ToolNames { get; } =
    [
        Tools.RunTerminal, Tools.TerminalCreate, Tools.TerminalWaitForExit, Tools.TerminalOutput,
        Tools.KillTerminal, Tools.ReleaseTerminal, Tools.TerminalSnapshot, Tools.TerminalHistory,
        Tools.TerminalSelection, Tools.TerminalLastCommand, Tools.TerminalCwd,
        Tools.TerminalList, Tools.TerminalSplit, Tools.TerminalSend,
        Tools.ListDir, Tools.CreateDirectory, Tools.FileSearch, Tools.GrepSearch, Tools.GetErrors,
        Tools.FileOpen, Tools.FileDiff, Tools.FileOpenChanged,
        Tools.Worktree, Tools.Tab, Tools.Automations, Tools.Artifacts, Tools.GoTo, Tools.Snapshot,
        Tools.Click, Tools.Ui,
        Tools.TodoComplete, Tools.TodoBlock, Tools.TodoNote,
    ];

    public static IReadOnlyList<IpcMessage> Messages { get; } =
    [
        new("pty.control", PtyControl.Ping, "client→host", SchemaVersion),
        new("pty.control", PtyControl.List, "client→host", SchemaVersion),
        new("pty.control", PtyControl.Kill, "client→host", SchemaVersion),
        new("pty.control", PtyControl.KillAll, "client→host", SchemaVersion),
        new("pty.control", PtyControl.Tail, "client→host", SchemaVersion),
        new("pty.attach", PtyFrame.Attach, "client→host", SchemaVersion),
        new("pty.attach", PtyFrame.Ok, "host→client", SchemaVersion),
        new("pty.attach", PtyFrame.Reused, "host→client", SchemaVersion),
        new("pty.attach", PtyFrame.Nonce, "host→client", SchemaVersion),
        new("pty.attach", PtyFrame.Journal, "host→client", SchemaVersion),
        new("pty.attach", PtyFrame.Data, "host→client", SchemaVersion),
        new("pty.attach", PtyFrame.Exit, "host→client", SchemaVersion),
        new("pty.attach", PtyFrame.Input, "client→host", SchemaVersion),
        new("pty.attach", PtyFrame.Resize, "client→host", SchemaVersion),
        new("pty.attach", PtyFrame.Kill, "client→host", SchemaVersion),
        new("pty.attach", PtyFrame.Error, "host→client", SchemaVersion),
        new("host.bridge", HostBridgeContract.RouteCall, "either", SchemaVersion),
        new("host.bridge", HostBridgeContract.RouteHealth, "either", SchemaVersion),
        new("acp", Acp.Initialize, "client→agent", SchemaVersion),
        new("acp", Acp.Authenticate, "client→agent", SchemaVersion),
        new("acp", Acp.SessionNew, "client→agent", SchemaVersion),
        new("acp", Acp.SessionLoad, "client→agent", SchemaVersion),
        new("acp", Acp.SessionList, "client→agent", SchemaVersion),
        new("acp", Acp.SessionPrompt, "client→agent", SchemaVersion),
        new("acp", Acp.SessionCancel, "client→agent", SchemaVersion),
        new("acp", Acp.SessionClose, "client→agent", SchemaVersion),
        new("acp", Acp.SessionSetModel, "client→agent", SchemaVersion),
        new("acp", Acp.SessionSetMode, "client→agent", SchemaVersion),
        new("acp", Acp.SessionSetConfigOption, "client→agent", SchemaVersion),
        new("acp", Acp.Billing, "client→agent", SchemaVersion),
        new("acp", Acp.FsReadTextFile, "agent→client", SchemaVersion),
        new("acp", Acp.FsWriteTextFile, "agent→client", SchemaVersion),
        new("acp", Acp.SessionRequestPermission, "agent→client", SchemaVersion),
        new("acp", Acp.ElicitationCreate, "agent→client", SchemaVersion),
        new("acp", Acp.TerminalCreate, "agent→client", SchemaVersion),
        new("acp", Acp.TerminalOutput, "agent→client", SchemaVersion),
        new("acp", Acp.TerminalWaitForExit, "agent→client", SchemaVersion),
        new("acp", Acp.TerminalKill, "agent→client", SchemaVersion),
        new("acp", Acp.TerminalRelease, "agent→client", SchemaVersion),
        new("acp", Acp.SessionUpdate, "agent→client", SchemaVersion),
        new("acp.vendor", Acp.XaiSessionUpdate, "agent→client", SchemaVersion),
        new("acp", Acp.SessionNotification, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.SessionSetup, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.McpServersUpdated, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.McpServersUpdateMethod, "client→agent", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.McpInitialized, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.ModelsUpdate, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.SettingsUpdate, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.AnnouncementsUpdate, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.SessionsChanged, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.SessionsList, "client→agent", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.QueueChanged, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.PromptComplete, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.TaskBackgrounded, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.TaskCompleted, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.AskUserQuestion, "agent→client", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.SessionCompact, "client→agent", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.SessionInfo, "client→agent", SchemaVersion),
        new("acp.vendor", Coax.Acp.GrokProtocol.Vendor.ExitPlanMode, "agent→client", SchemaVersion),
        .. ToolNames.Select(name => new IpcMessage("host.tools", name, "agent→host", SchemaVersion)),
    ];
}
