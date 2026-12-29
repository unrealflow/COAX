using System;
using System.IO;
using System.Text;

namespace Coax.SuperAgent;

/// <summary>
/// 全局行为约定 <c>~/.chatacp/AGENT.md</c>（<c>CHATACP_HOME</c> 可重定向）的只读加载。
/// 子进程不能引用桌面程序集（Avalonia / 主题服务），这里按同一路径规则独立读一次。
/// </summary>
internal static class GlobalInstructions
{
    private const int MaxChars = 16 * 1024;

    internal static string FilePath
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("CHATACP_HOME");
            if (string.IsNullOrWhiteSpace(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp");
            return Path.Combine(home, "AGENT.md");
        }
    }

    internal static string Load(Action<string>? log)
    {
        var path = FilePath;
        try
        {
            if (!File.Exists(path)) return "";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[MaxChars + 1];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = reader.Read(buffer, read, buffer.Length - read);
                if (count <= 0) break;
                read += count;
            }
            var text = new string(buffer, 0, read).Trim();
            if (read <= MaxChars) return text;
            return text[..MaxChars].TrimEnd() + "\n\n…（AGENT.md 已截断：超过 " + MaxChars + " 字符）";
        }
        catch (Exception ex)
        {
            log?.Invoke("全局 AGENT.md 读取失败（按无全局约定继续）：" + ex.Message);
            return "";
        }
    }
}
