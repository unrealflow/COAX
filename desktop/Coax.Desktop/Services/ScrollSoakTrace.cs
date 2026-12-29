using System.Globalization;
using System.IO;
using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 取证（<c>--mem-soak-input</c>）：逐拍记录会话流的真实滚动位移。
/// 落盘 <c>%COAX_MEM_LOG_DIR%</c>（缺省 <c>%LOCALAPPDATA%\Coax\logs</c>）下的
/// <c>scroll-soak-yyyyMMdd.log</c>，用来回答「soak 有没有真的滚起来」，
/// 不依赖截图与 StartTrace 开关。写入失败即静默停用。
/// </summary>
internal sealed class ScrollSoakTrace
{
    private readonly object _gate = new();
    private readonly string _path;
    private bool _broken;

    public ScrollSoakTrace()
    {
        _path = ResolvePath();
        Line($"# session start {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} path={_path}");
    }

    public void Line(string text)
    {
        lock (_gate)
        {
            if (_broken) return;
            try
            {
                // 逐条打开 / 追加 / 关闭：与 MemoryLog 同一条落盘路径。常开 StreamWriter
                // 在取证用的临时目录上出现过首次写失败即静默停用，代价是这里每拍多一次 open。
                File.AppendAllText(_path, text + '\n', Encoding.UTF8);
            }
            catch
            {
                _broken = true;
            }
        }
    }

    private static string ResolvePath()
    {
        string folder;
        var raw = Environment.GetEnvironmentVariable("COAX_MEM_LOG_DIR");
        if (!string.IsNullOrWhiteSpace(raw))
        {
            folder = Path.GetFullPath(raw);
        }
        else
        {
            folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Coax", "logs");
        }

        try
        {
            Directory.CreateDirectory(folder);
        }
        catch
        {
            // 目录不可建：仍返回路径，首次写入失败后自动停用。
        }

        return Path.Combine(folder, "scroll-soak-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
    }
}
