using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Mail;

/// <summary>
/// 邮箱命令面（<c>coax_do</c> / <c>coax_capabilities</c>）：所有实现都转发给独立进程
/// <see cref="MailServiceClient"/>，参数与 MCP 工具同名同义；删除与发信走审批。
/// </summary>
public static class MailCommands
{
    public static void Register(CoaxCommandRegistry registry)
    {
        registry.Register(new CoaxCommandDescriptor("mail.status", "邮箱服务状态（账户 / 规则 / 队列计数）", "mail",
            [], RequiresApproval: false, Destructive: false), Call("mail_status"));

        registry.Register(new CoaxCommandDescriptor("mail.accounts", "账户列表（凭据恒为掩码）", "mail",
            [], RequiresApproval: false, Destructive: false), Call("mail_accounts_list"));

        registry.Register(new CoaxCommandDescriptor("mail.account.upsert",
            "新增 / 更新账户；password / token 省略表示保持原值", "mail",
            [new("account", "object", true, "账户字段（id 必填）")],
            RequiresApproval: false, Destructive: false), Call("mail_account_upsert"));

        registry.Register(new CoaxCommandDescriptor("mail.account.delete", "删除账户及其加密凭据", "mail",
            [new("id", "string", true, "账户 id")],
            RequiresApproval: true, Destructive: true), Call("mail_account_delete"));

        registry.Register(new CoaxCommandDescriptor("mail.test", "连接测试：CONNECT + AUTH + EXAMINE", "mail",
            [new("account", "string", true, "账户 id")],
            RequiresApproval: false, Destructive: false), Call("mail_test"));

        registry.Register(new CoaxCommandDescriptor("mail.list", "列出文件夹最近 N 封的头部（不改轮询游标）", "mail",
            [
                new("account", "string", true, "账户 id"),
                new("folder", "string", false, "文件夹（默认账户的 folder）"),
                new("limit", "int", false, "条数 1–50，默认 20"),
                new("beforeUid", "int", false, "只看 UID 小于该值的邮件"),
            ], RequiresApproval: false, Destructive: false), Call("mail_list"));

        registry.Register(new CoaxCommandDescriptor("mail.read", "按 UID 读一封（正文截断 + 附件元数据 + 隔离快照）", "mail",
            [
                new("account", "string", true, "账户 id"),
                new("uid", "int", true, "邮件 UID"),
                new("folder", "string", false, "文件夹（默认账户的 folder）"),
                new("maxChars", "int", false, "正文上限 500–20000，默认 8000"),
            ], RequiresApproval: false, Destructive: false), Call("mail_read"));

        registry.Register(new CoaxCommandDescriptor("mail.send", "用账户 SMTP 发一封纯文本邮件", "mail",
            [
                new("account", "string", true, "账户 id"),
                new("to", "string", true, "收件人地址"),
                new("subject", "string", true, "主题"),
                new("text", "string", true, "正文"),
            ], RequiresApproval: true, Destructive: false), Call("mail_send"));

        registry.Register(new CoaxCommandDescriptor("mail.rules", "规则全字段列表", "mail",
            [], RequiresApproval: false, Destructive: false), Call("mail_rules_list"));

        registry.Register(new CoaxCommandDescriptor("mail.rule.validate", "只校验不落盘的规则检查", "mail",
            [new("rule", "object", true, "规则对象")],
            RequiresApproval: false, Destructive: false), Call("mail_rule_validate"));

        registry.Register(new CoaxCommandDescriptor("mail.rule.upsert", "新增 / 按 id 更新一条规则", "mail",
            [new("rule", "object", true, "规则对象（id 必填）")],
            RequiresApproval: false, Destructive: false), Call("mail_rule_upsert"));

        registry.Register(new CoaxCommandDescriptor("mail.rule.delete", "按 id 删除一条规则", "mail",
            [new("id", "string", true, "规则 id")],
            RequiresApproval: true, Destructive: true), Call("mail_rule_delete"));

        registry.Register(new CoaxCommandDescriptor("mail.queue", "待人工批准的邮件派发队列", "mail",
            [new("limit", "int", false, "条数 1–50，默认 20")],
            RequiresApproval: false, Destructive: false), Call("mail_queue_list"));

        registry.Register(new CoaxCommandDescriptor("mail.log", "收信日志尾部", "mail",
            [new("limit", "int", false, "条数 1–200，默认 50")],
            RequiresApproval: false, Destructive: false), Call("mail_log"));
    }

    private static Func<JsonObject, CancellationToken, Task<CoaxCommandResult>> Call(string tool) =>
        (args, ct) => MailServiceClient.Shared.CallAsync(tool, args, ct);
}
