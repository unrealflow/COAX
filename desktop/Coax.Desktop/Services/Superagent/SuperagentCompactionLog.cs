namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super agent 上下文压缩的落盘日志（低频）：恢复、门槛判定、压缩尝试与落盘各写一行。
/// <para>
/// Inspector 的「运行日志」只存在内存里，进程一重启就丢，压缩为什么没触发 / 触发了为什么没出卡
/// 事后查不到。这里按天写到 <c>%LOCALAPPDATA%\Coax\logs\superagent-compact-YYYYMMDD.log</c>，
/// 目录可用 <c>COAX_COMPACT_LOG_DIR</c> 覆盖；只记数值、耗时与错误文本，不记对话正文。
/// </para>
/// <para>
/// 限流：单进程最多 <see cref="MaxLinesPerRun"/> 行、当天文件超过 <see cref="MaxFileBytes"/> 即停写，
/// 写失败连续三次后放弃（日志失败不影响压缩）。
/// </para>
/// </summary>
internal sealed class SuperagentCompactionLog
{
    internal const int MaxLinesPerRun = 2000;
    internal const long MaxFileBytes = 256 * 1024;
    internal const int KeepDays = 7;
    internal const int MaxMessageChars = 240;

    private readonly object _gate = new();
    private readonly string? _folder;
    private int _lines;
    private int _failures;
    private bool _swept;
    private bool _sizeFull;
    private DateTime _day;

    public SuperagentCompactionLog(string? folder = null) => _folder = folder ?? ResolveFolder();

    /// <summary>默认目录：<c>COAX_COMPACT_LOG_DIR</c> → 应用日志目录；都不可用时返回 null（关闭日志）。</summary>
    public static string? ResolveFolder()
    {
        try
        {
            var raw = Environment.GetEnvironmentVariable("COAX_COMPACT_LOG_DIR");
            if (!string.IsNullOrWhiteSpace(raw)) return Path.GetFullPath(raw);
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Coax", "logs");
        }
        catch
        {
            return null;
        }
    }

    public void Write(string message)
    {
        if (_folder is null || string.IsNullOrWhiteSpace(message)) return;
        var now = DateTime.Now;
        var text = message.Length > MaxMessageChars ? message[..MaxMessageChars] + "…" : message;
        lock (_gate)
        {
            if (_lines >= MaxLinesPerRun || _failures >= 3) return;
            try
            {
                Directory.CreateDirectory(_folder);
                if (!_swept)
                {
                    _swept = true;
                    Sweep(now);
                }
                if (now.Date != _day)
                {
                    _day = now.Date;
                    _sizeFull = false;
                }
                var path = Path.Combine(_folder, $"superagent-compact-{now:yyyyMMdd}.log");
                if (!_sizeFull && File.Exists(path) && new FileInfo(path).Length > MaxFileBytes)
                    _sizeFull = true;
                if (_sizeFull) return;
                File.AppendAllText(path,
                    $"{now:HH:mm:ss.fff} pid={Environment.ProcessId} {text}{Environment.NewLine}");
                _lines++;
            }
            catch
            {
                _failures++;
            }
        }
    }

    /// <summary>删掉超过 <see cref="KeepDays"/> 天的同名日志；失败忽略。</summary>
    private void Sweep(DateTime now)
    {
        try
        {
            var oldest = now.Date.AddDays(-(KeepDays - 1));
            foreach (var file in Directory.EnumerateFiles(_folder!, "superagent-compact-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                const string prefix = "superagent-compact-";
                if (name.Length != prefix.Length + 8 || !name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (DateTime.TryParseExact(name[prefix.Length..], "yyyyMMdd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var day) &&
                    day < oldest)
                    File.Delete(file);
            }
        }
        catch
        {
            // 清理失败不影响写入。
        }
    }
}
