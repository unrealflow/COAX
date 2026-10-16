using System.Text;

namespace Coax.Acp;

/// <summary>
/// 原始报文归档器：把 ACP 上下行写成 NDJSON，每行
/// <c>{"dir":"in|out","obj":{...原始 JSON-RPC...}}</c>。
/// 与 <c>docs/evidence/2026-10-14-grok-acp-spike/</c> 下的基线文件同格式，
/// 供双跑对照（§10-2）与 Inspector（§4.13）直接消费。
/// 多线程写入（读循环与写循环并发），内部串行化。
/// </summary>
public sealed class WireLogRecorder : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private bool _disposed;

    public WireLogRecorder(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        Path = path;
        _writer = new StreamWriter(
            new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false))
        {
            AutoFlush = true,
            NewLine = "\n",
        };
    }

    public string Path { get; }

    /// <summary>接 <c>AcpClient.WireTap</c> / <c>GrokSession.WireTap</c>。</summary>
    public void Record(string direction, string rawJsonLine)
    {
        if (_disposed || rawJsonLine.Length == 0) return;
        lock (_gate)
        {
            _writer.Write("{\"dir\":\"");
            _writer.Write(direction);
            _writer.Write("\",\"obj\":");
            _writer.Write(rawJsonLine);
            _writer.Write("}\n");
        }
    }

    /// <summary>默认归档路径：<c>&lt;dir&gt;/wire-&lt;tag&gt;.ndjson</c>。</summary>
    public static string DefaultPath(string directory, string tag) =>
        System.IO.Path.Combine(directory, $"wire-{tag}.ndjson");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writer.Dispose();
    }
}
