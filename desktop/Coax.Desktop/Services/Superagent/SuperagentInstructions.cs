using System;
using System.IO;
using System.Text;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super agent 的全局行为约定：<c>~/.chatacp/AGENT.md</c>（<c>CHATACP_HOME</c> 可重定向）。
/// 装配 system 提示时放在最高优先级，优先于内置提示；文件缺失或读取失败按「没有全局约定」处理。
/// system 只在会话播种时发送，所以文件改动在「新会话」或换模型后生效。
/// </summary>
public static class SuperagentInstructions
{
    /// <summary>单文件上限：全局约定是行为摘要，超出部分截断并标注。</summary>
    public const int MaxChars = 16 * 1024;

    /// <summary>全局约定文件；与 agents.json / cron.json 同放在共用配置根。</summary>
    public static string FilePath => Path.Combine(SharedConfig.Home, "AGENT.md");

    /// <summary>只读加载；缺失返回空串。不动用户文件，也不进记忆工具。</summary>
    public static string Load(Action<string>? log = null)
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
            log?.Invoke("Super agent 全局 AGENT.md 读取失败（按无全局约定继续）：" + ex.Message);
            return "";
        }
    }
}
