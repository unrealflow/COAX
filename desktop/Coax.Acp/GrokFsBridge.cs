using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Acp;

/// <summary>一次已落盘写入（供 Keep/Undo 审核条与审计日志）。</summary>
public sealed record GrokFileWriteEvent(string AbsolutePath, string? Before, string After, DateTimeOffset At);

/// <summary>
/// ACP 反向文件桥（<c>fs/read_text_file</c> / <c>fs/write_text_file</c>）。
/// ChatACP 的 FsBridge + WritePipeline 的桌面化收敛：
/// 读保留原始 EOL/BOM 并播种 stale-write 基线；写复用 Core 的 WritePipeline（守卫 + 回读校验）。
/// </summary>
public sealed class GrokFsBridge
{
    private static readonly string[] VisionImageExtensions =
        [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".tif", ".tiff"];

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

    /// <summary>反向请求分发；返回的 JsonNode 会被原样作为 JSON-RPC result 发出。</summary>
    public System.Text.Json.Nodes.JsonObject Handle(string method, System.Text.Json.Nodes.JsonObject p)
    {
        switch (method)
        {
            case GrokProtocol.FsReadTextFile:
                return Read(
                    Json.StrOf(p, "path") ?? throw Fail("fs/read_text_file: missing path"),
                    Json.IntOf(p, "line"),
                    Json.IntOf(p, "limit"));

            case GrokProtocol.FsWriteTextFile:
                return WriteAsync(
                    Json.StrOf(p, "path") ?? throw Fail("fs/write_text_file: missing path"),
                    Json.StrOf(p, "content") ?? "").GetAwaiter().GetResult();

            default:
                throw Fail($"unsupported reverse method: {method}");
        }
    }

    /// <summary>读文件：图片走 base64 data URL，文本保留原始字节解码结果并按 line/limit 切片。</summary>
    public System.Text.Json.Nodes.JsonObject Read(string path, int? line, int? limit)
    {
        var abs = WritePipeline.ResolveAbsolute(path, Cwd);

        if (IsVisionImage(abs) && File.Exists(abs))
        {
            var bytes = File.ReadAllBytes(abs);
            var mime = MimeFor(abs);
            var dataUrl = "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
            Log?.Invoke($"[fs] read image {abs} ({bytes.Length} bytes, {mime})");
            return new System.Text.Json.Nodes.JsonObject { ["content"] = dataUrl };
        }

        var current = DiskText.ReadOrNull(abs);
        if (current is null)
            throw Fail($"cannot read {abs}: file does not exist");

        if (current.IndexOf('\0') >= 0)
            throw Fail($"cannot read binary file (NUL byte found): {abs}");

        // 播种基线：agent 读到的内容就是后续 stale-write 判定的起点。
        Snapshots.Set(abs, current);
        Log?.Invoke($"[fs] read {abs} ({current.Length} chars)");

        var content = Slice(current, line, limit);
        return new System.Text.Json.Nodes.JsonObject { ["content"] = content };
    }

    /// <summary>写文件：走 Core WritePipeline（stale-write 守卫 + EOL/BOM 保真 + 回读校验）。</summary>
    public async Task<System.Text.Json.Nodes.JsonObject> WriteAsync(string path, string content)
    {
        var abs = WritePipeline.ResolveAbsolute(path, Cwd);
        string? before = null;

        try
        {
            await WritePipeline.WriteAsync(new WritePipelineRequest
            {
                WorkspaceId = "primary",
                WorkspaceRoots = EffectiveRoots,
                Cwd = Cwd,
                // hub = 主会话语义（不受 worker duty 门闩限制）；worker = 由 duty 决定可否写。
                Role = Role,
                Duty = Duty,
                FilePath = path,
                Content = content,
                SnapshotStore = Snapshots,
                GuardEnabled = GuardEnabled,
                PreserveEol = PreserveEol,
                // 主会话没有 Primary Keep/Undo 脏文件冲突概念（桌面版即 primary）。
                DirtyFilePolicy = "off",
                OnBeforeWrite = (_, _, cur) => before = cur,
                OnWritten = written =>
                {
                    Log?.Invoke($"[fs] wrote {written} ({content.Length} chars)");
                    FileWritten?.Invoke(new GrokFileWriteEvent(written, before, content, DateTimeOffset.UtcNow));
                },
            }).ConfigureAwait(false);
        }
        catch (WorkerServerException err)
        {
            // 错误码透传（STALE_WRITE / WRITE_OUTSIDE_WORKSPACE / WRITE_VERIFY_FAILED …）。
            throw new AcpException($"{(err.Code.Length > 0 ? err.Code + ": " : "")}{err.Message}", err.Code);
        }

        return new System.Text.Json.Nodes.JsonObject();
    }

    private static string Slice(string content, int? line, int? limit)
    {
        if (line is null && limit is null) return content;
        var rows = content.Split('\n');
        var start = Math.Max(0, (line ?? 1) - 1);
        if (start >= rows.Length) return "";
        var count = limit is int lim ? Math.Max(0, lim) : rows.Length - start;
        if (start + count > rows.Length) count = rows.Length - start;
        return string.Join('\n', rows.Skip(start).Take(count));
    }

    private static bool IsVisionImage(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Length > 0 && VisionImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    private static string MimeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".ico" => "image/x-icon",
        ".tif" or ".tiff" => "image/tiff",
        _ => "application/octet-stream",
    };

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
