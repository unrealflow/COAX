namespace Coax.Desktop.Services.Mail;

/// <summary>只读浏览：一封邮件的头部摘要（<c>mail_list</c> 使用，不改轮询游标）。</summary>
public sealed record MailBrowseItem(
    uint Uid,
    DateTimeOffset Date,
    string From,
    string FromAddress,
    string To,
    string Subject,
    string MessageId,
    bool HasAttachments,
    int Size);

public sealed record MailBrowseResult(bool Ok, string? Error, IReadOnlyList<MailBrowseItem> Items, int FolderCount)
{
    public static MailBrowseResult Fail(string error) => new(false, error, [], 0);
}

/// <summary>按 UID 读单封（<c>mail_read</c> 使用）。</summary>
public sealed record MailReadResult(bool Ok, string? Error, MailEnvelope? Mail)
{
    public static MailReadResult Fail(string error) => new(false, error, null);
}
