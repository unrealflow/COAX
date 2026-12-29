using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Superagent;

/// <summary>一次请求使用的会话身份快照（对标 Grok Build 的 x-grok-* 头）。</summary>
public sealed record SuperagentHeaderSnapshot(string SessionId, string GroupId, string AgentId, int TurnIndex);

/// <summary>
/// Super agent 发往 Messages 端点的会话身份：<c>identity.json</c> 落盘在 Super 存储根下。
/// <para>
/// Grok Build 在推理请求上带 <c>x-grok-session-id</c> / <c>x-grok-conv-id</c> / <c>x-grok-agent-id</c>；
/// 桥的 <c>claude-code</c> 直通模式会把前两者映射为上游会话头。Super 也需要一组跨重启稳定的 ID：
/// 恢复会话沿用同一 session，开新对话才换 session / group，agent 身份保持不变。
/// </para>
/// </summary>
public sealed class SuperagentConversationContext
{
    private sealed record Identity(string SessionId, string GroupId, string AgentId);
    private readonly object _gate = new();
    private readonly string _path;
    private readonly bool _fileBacked;
    private readonly Action<string>? _log;
    private string _sessionId;
    private string _groupId;
    private string _agentId;
    private int _turnIndex = 1;

    public SuperagentConversationContext(string root, Action<string>? log = null)
    {
        _fileBacked = true;
        _path = Path.Combine(root, "identity.json");
        _log = log;
        var identity = Load();
        _sessionId = identity.SessionId;
        _groupId = identity.GroupId;
        _agentId = identity.AgentId;
    }

    /// <summary>
    /// 子进程侧的身份：<c>Coax.SuperAgent</c> 不持有身份文件，会话 / agent ID 由桌面进程随请求下发。
    /// 头构造仍走 <see cref="Snapshot"/>，与桌面进程的行为一致。
    /// </summary>
    private SuperagentConversationContext(SuperagentHeaderSnapshot snapshot)
    {
        _fileBacked = false;
        _path = "";
        _sessionId = snapshot.SessionId;
        _groupId = snapshot.GroupId;
        _agentId = snapshot.AgentId;
        _turnIndex = Math.Max(1, snapshot.TurnIndex);
    }

    /// <summary>用桌面进程下发的身份快照构造（子进程用；不落盘、不读写 identity.json）。</summary>
    public static SuperagentConversationContext FromSnapshot(SuperagentHeaderSnapshot snapshot) => new(snapshot);

    internal SuperagentHeaderSnapshot Snapshot()
    {
        lock (_gate)
            return new SuperagentHeaderSnapshot(_sessionId, _groupId, _agentId, _turnIndex);
    }

    /// <summary>每个用户回合开始时调用；同一回合的工具循环共用一个 turn 序号。</summary>
    public void BeginTurn(int index)
    {
        lock (_gate) _turnIndex = Math.Max(1, index);
    }

    /// <summary>开新对话：换 session / group（上游按新会话处理），保留 agent 身份。</summary>
    public void NewConversation()
    {
        lock (_gate)
        {
            _sessionId = NewSessionId();
            _groupId = NewSessionId();
            _turnIndex = 1;
            SaveLocked();
            _log?.Invoke($"Super agent 新会话身份：session={_sessionId} group={_groupId} agent={_agentId}");
        }
    }

    private Identity Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var root = JsonNode.Parse(File.ReadAllText(_path, new UTF8Encoding(false))) as JsonObject;
                var session = root?["sessionId"]?.GetValue<string>();
                var group = root?["groupId"]?.GetValue<string>();
                var agent = root?["agentId"]?.GetValue<string>();
                if (Guid.TryParse(session, out _) && Guid.TryParse(group, out _) && Guid.TryParse(agent, out _))
                    return new Identity(session!, group!, agent!);
            }
        }
        catch (Exception ex)
        {
            // 保留损坏证据，再按首次启动重建；身份文件坏了不应该拦住整个会话。
            var quarantined = AtomicFile.TryQuarantine(_path);
            _log?.Invoke($"Super agent 会话身份读取失败（{ex.GetType().Name}），已隔离：{quarantined ?? "未隔离"}");
        }

        var created = new Identity(NewSessionId(), NewSessionId(), Guid.NewGuid().ToString());
        Save(created);
        _log?.Invoke($"Super agent 新会话身份：session={created.SessionId} group={created.GroupId} agent={created.AgentId}");
        return created;
    }

    private void SaveLocked() => Save(new Identity(_sessionId, _groupId, _agentId));

    private void Save(Identity identity)
    {
        if (!_fileBacked) return;
        try
        {
            var folder = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            AtomicFile.WriteAllText(_path, new JsonObject
            {
                ["v"] = 1,
                ["sessionId"] = identity.SessionId,
                ["groupId"] = identity.GroupId,
                ["agentId"] = identity.AgentId,
            }.ToJsonString());
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Super agent 会话身份落盘失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>与 Grok 的会话 ID 同形状（UUIDv7，时间有序），便于上游按会话归组。</summary>
    private static string NewSessionId() => Guid.CreateVersion7().ToString();
}
