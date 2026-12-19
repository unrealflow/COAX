using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Acp;

/// <summary>一次已落盘写入（供 Keep/Undo 审核条与审计日志）。</summary>
public sealed record GrokFileWriteEvent(string AbsolutePath, string? Before, string After, DateTimeOffset At);

/// <summary>
/// ACP 反向文件桥（<c>fs/read_text_file</c> / <c>fs/write_text_file</c>）。
/// ChatACP 的 FsBridge + WritePipeline 的桌面化收敛：读保留原始 EOL/BOM 并播种 stale-write 基线；
/// 写复用 Core 的 WritePipeline（守卫 + 回读校验）。
///
/// 实际读写逻辑在 <see cref="HostFileService"/>；这里只负责把反向请求分发给该实现。
/// </summary>
public sealed class GrokFsBridge
{
    private HostFileService? _files;

    public GrokFsBridge(string cwd, FsSnapshotStore? snapshots = null)
    {
        Cwd = cwd;
        Snapshots = snapshots ?? new FsSnapshotStore();
    }

    public string Cwd { get; }

    /// <summary>写前基线与写后播种共用（每个会话一个实例）。</summary>
    public FsSnapshotStore Snapshots { get; }

    /// <summary>工作区边界根（默认 = cwd）。</summary>
    public IReadOnlyList<string> WorkspaceRoots { get; init; } = [];

    /// <summary>写身份：<c>hub</c> = 主会话（不受 duty 门闩限制）| <c>worker</c> = 受 duty 门闩限制。</summary>
    public string Role { get; init; } = "hub";

    /// <summary>worker 职责 id（designer / developer / reviewer / designer+reviewer）。Role=hub 时忽略。</summary>
    public string Duty { get; init; } = WorkerDutyId.Developer;

    public bool GuardEnabled { get; init; } = true;

    public bool PreserveEol { get; init; } = true;

    public Action<string>? Log { get; init; }

    public event Action<GrokFileWriteEvent>? FileWritten;

    public IReadOnlyList<string> EffectiveRoots =>
        WorkspaceRoots.Count > 0 ? WorkspaceRoots : [Cwd];

    /// <summary>反向请求分发（异步）；返回的 JsonObject 会被原样作为 JSON-RPC result 发出。写文件不阻塞调用线程。</summary>
    public async Task<System.Text.Json.Nodes.JsonObject> HandleAsync(
        string method, System.Text.Json.Nodes.JsonObject p)
    {
        switch (method)
        {
            case GrokProtocol.FsReadTextFile:
                return Read(
                    Json.StrOf(p, "path") ?? throw Fail("fs/read_text_file: missing path"),
                    Json.IntOf(p, "line"),
                    Json.IntOf(p, "limit"));

            case GrokProtocol.FsWriteTextFile:
                return await WriteAsync(
                    Json.StrOf(p, "path") ?? throw Fail("fs/write_text_file: missing path"),
                    Json.StrOf(p, "content") ?? "").ConfigureAwait(false);

            default:
                throw Fail($"unsupported reverse method: {method}");
        }
    }

    public System.Text.Json.Nodes.JsonObject Read(string path, int? line, int? limit) =>
        Files.Read(path, line, limit);

    public Task<System.Text.Json.Nodes.JsonObject> WriteAsync(string path, string content) =>
        Files.WriteAsync(path, content);

    /// <summary>首次读写时才建：init 属性（Role / Duty / 守卫开关）在构造后由对象初始化器赋值。</summary>
    private HostFileService Files
    {
        get
        {
            if (_files is null)
            {
                _files = new HostFileService(Cwd, Snapshots)
                {
                    WorkspaceRoots = WorkspaceRoots,
                    Role = Role,
                    Duty = Duty,
                    GuardEnabled = GuardEnabled,
                    PreserveEol = PreserveEol,
                    Log = Log,
                };
                _files.FileWritten += written => FileWritten?.Invoke(written);
            }
            return _files;
        }
    }

    private static AcpException Fail(string message) => new(message);
}

/// <summary>
/// 反向请求失败。Code 非空时作为错误数据的错误码透出（对齐 ChatACP 的错误码文案）。
/// </summary>
public sealed class AcpException(string message, string? code = null, long rpcCode = -32603)
    : Exception(message)
{
    public string? Code { get; } = code;
    public long RpcCode { get; } = rpcCode;
}
