using System.Text;

namespace Coax.Acp;

/// <summary>
/// 工具正文的完整保留：内存上限内直接持有原文，超过上限落到临时文件，按需回填。
/// 「查看全文 / 复制全文」取 <see cref="Read"/>，不会拿到被截断的前缀（Grok 的 block 正文全量保留）。
/// </summary>
public sealed class ToolOutputStore : IDisposable
{
    public const int DefaultMemoryLimit = 8 * 1024 * 1024;

    private readonly int _memoryLimit;
    private readonly string? _directory;
    private string _memory = "";
    private string? _path;

    /// <param name="memoryLimit">内存里直接持有的字符上限；更大时落盘。</param>
    /// <param name="directory">落盘目录；为空时用进程临时目录下的 <c>coax/tool-output</c>。</param>
    public ToolOutputStore(int memoryLimit = DefaultMemoryLimit, string? directory = null)
    {
        _memoryLimit = Math.Max(0, memoryLimit);
        _directory = directory;
    }

    /// <summary>最近一次写入的正文长度（包含落盘部分）。</summary>
    public int Length { get; private set; }

    /// <summary>正文已落盘（内存里只有空串）。</summary>
    public bool IsSpilled => _path is not null;

    /// <summary>内存里持有的那一段：落盘时为空串，供不需要完整正文的路径快速判断。</summary>
    public string InMemoryText => _memory;

    public void Set(string? text)
    {
        text ??= "";
        Length = text.Length;
        if (text.Length <= _memoryLimit)
        {
            _memory = text;
            DeleteFile();
            return;
        }

        try
        {
            var dir = _directory ?? Path.Combine(Path.GetTempPath(), "coax", "tool-output");
            Directory.CreateDirectory(dir);
            _path ??= Path.Combine(dir, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(_path, text, Encoding.UTF8);
            _memory = "";
        }
        catch (Exception)
        {
            // 落盘失败时退回内存：正文完整优先于内存水位。
            _memory = text;
            DeleteFile();
        }
    }

    /// <summary>取完整正文：落盘时从临时文件回填，读失败退回内存段。</summary>
    public string Read()
    {
        if (_path is not { } path) return _memory;
        try
        {
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception)
        {
            return _memory;
        }
    }

    public void Dispose()
    {
        DeleteFile();
        _memory = "";
        Length = 0;
    }

    private void DeleteFile()
    {
        if (_path is not { } path) return;
        _path = null;
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // 临时文件删不掉不影响正文已释放；系统会清理临时目录。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }
}
