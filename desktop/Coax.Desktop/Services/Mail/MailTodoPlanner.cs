using System.Security.Cryptography;
using System.Text;

namespace Coax.Desktop.Services.Mail;

/// <summary>
/// 邮件规则 <c>target=todo</c> 的纯函数部分：稳定 id 用于 ack 重试去重，标题用于 TODO 列表。
/// 写入与启动交给窗口侧（需要工作区状态与 TODO 存储）。
/// </summary>
public static class MailTodoPlanner
{
    /// <summary>同一账户 + 邮件 + 规则只对应一个 TODO id；重投事件不会生成第二条。</summary>
    public static string Id(string accountId, string messageId, string ruleId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(accountId + "|" + messageId + "|" + ruleId));
        return "todo-" + Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    /// <summary>TODO 标题：<c>[Mail] 主题</c>；空主题回落到规则名，过长截到 120。</summary>
    public static string Title(string subject, string ruleName)
    {
        var line = MailText.OneLine(subject);
        var title = "[Mail] " + (line.Length > 0 ? line : MailText.OneLine(ruleName));
        return title.Length <= 120 ? title : title[..120];
    }
}
