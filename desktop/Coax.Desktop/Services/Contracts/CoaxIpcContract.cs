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

    /// <summary>ACP NDJSON 信封里 COAX 依赖的事件 / 请求名。</summary>
    public static class Acp
    {
        public const string SessionUpdate = "session/update";
        public const string SessionLoad = "session/load";
        public const string SessionList = "session/list";
        public const string Initialize = "initialize";
        public const string Authenticate = "authenticate";
    }

    /// <summary>宿主工具桥转发的工具名（与 <c>HostToolBridge</c> 白名单一致）。</summary>
    public static class Tools
    {
        public const string RunTerminal = "run_terminal";
        public const string TerminalCreate = "terminal_create";
        public const string TerminalOutput = "terminal_output";
        public const string ListDir = "list_dir";
        public const string GrepSearch = "grep_search";
    }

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
        new("acp", Acp.SessionUpdate, "agent→client", SchemaVersion),
        new("acp", Acp.SessionLoad, "client→agent", SchemaVersion),
        new("acp", Acp.SessionList, "client→agent", SchemaVersion),
        new("host.tools", Tools.RunTerminal, "agent→host", SchemaVersion),
        new("host.tools", Tools.TerminalCreate, "agent→host", SchemaVersion),
        new("host.tools", Tools.TerminalOutput, "agent→host", SchemaVersion),
        new("host.tools", Tools.ListDir, "agent→host", SchemaVersion),
        new("host.tools", Tools.GrepSearch, "agent→host", SchemaVersion),
    ];
}
