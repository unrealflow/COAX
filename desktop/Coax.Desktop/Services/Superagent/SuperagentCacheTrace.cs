using System;
using System.IO;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 每次模型调用的缓存诊断落盘：<c>COAX_SUPERAGENT_CACHE_LOG=&lt;文件路径&gt;</c> 时写入该文件；
/// 未设置或设为 <c>0/off/false</c> 时只走 Inspector 的运行日志。
/// <para>
/// Inspector 的运行日志重启后不可见，缓存命中率又需要跨重启对照；这里保留一份可选的持久文本。
/// 每条一行，写入失败只停掉本条日志，不影响模型调用。
/// </para>
/// </summary>
internal static class SuperagentCacheTrace
{
    private static readonly object Gate = new();
    private static readonly string? Configured = Environment.GetEnvironmentVariable("COAX_SUPERAGENT_CACHE_LOG");
    private static readonly bool Disabled = IsOff(Configured);
    private static bool _broken;

    public static void Write(string line)
    {
        if (Disabled || _broken || string.IsNullOrWhiteSpace(Configured)) return;
        lock (Gate)
        {
            try
            {
                var folder = Path.GetDirectoryName(Configured);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                File.AppendAllText(Configured, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch
            {
                // 目录不可写时停在这一条，避免每次调用都重复失败。
                _broken = true;
            }
        }
    }

    private static bool IsOff(string? value) =>
        value is not null &&
        (value.Equals("0", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("off", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("false", StringComparison.OrdinalIgnoreCase));
}
