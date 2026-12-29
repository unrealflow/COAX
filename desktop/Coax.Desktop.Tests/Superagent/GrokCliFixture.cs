using System.IO;
using Coax.Acp;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 对照 Grok Build 的用例需要本机 grok CLI；CI runner 上没有，按 skipped 记录。
/// xunit 2.x 不支持动态跳过（<c>SkipException.ForSkip</c> 只在 v3 生效，v2 下记成失败），
/// 这里统一走 <see cref="Xunit.SkippableFactAttribute"/> 的前置判断。
/// </summary>
internal static class GrokCliFixture
{
    public const string MissingReason = "未安装 grok CLI：跳过 Grok Build 对照";

    /// <summary>解析 grok 可执行文件；<c>~/.grok/bin</c> 与 PATH 都没有时返回 false。</summary>
    public static bool TryResolve(out string executable)
    {
        try
        {
            executable = GrokLocation.ResolveExecutable();
            return true;
        }
        catch (FileNotFoundException)
        {
            executable = string.Empty;
            return false;
        }
    }
}
