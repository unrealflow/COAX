using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Coax.Desktop.Services.Mail;

/// <summary>
/// MailKit / MimeKit 传输实现（MIT）：IMAP 只读收信 + 可选 SMTP 发信。
/// <para>不自己写 IMAP / MIME：认证、IDLE、MIME 解码都交给 MailKit；本类只做账户 → 请求参数映射。</para>
/// <para>游标是 IMAP UID 的十进制串：首次接入返回当前最大 UID（只建立基线），之后只取更大的 UID。</para>
/// </summary>
public sealed class MailKitTransport : IMailTransport
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<MailFetchResult> FetchAsync(MailFetchRequest request, CancellationToken ct)
    {
        var account = request.Account;
        using var client = new ImapClient();
        try
        {
            await ConnectImapAsync(client, account, ct).ConfigureAwait(false);
            await AuthenticateAsync(client, account, ct).ConfigureAwait(false);

            var folder = string.Equals(account.Folder, "INBOX", StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : client.GetFolder(account.Folder);
            if (folder is null) return MailFetchResult.Fail("folder not found: " + account.Folder);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

            var all = await folder.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
            if (all.Count == 0) return new MailFetchResult(true, null, [], "0");
            var maxUid = all.Max(u => u.Id);
            if (string.IsNullOrWhiteSpace(request.Cursor))
                return new MailFetchResult(true, null, [], maxUid.ToString());

            var cursor = uint.TryParse(request.Cursor.Trim(), out var parsed) ? parsed : 0;
            var limit = request.MaxMessages <= 0 ? 50 : Math.Min(request.MaxMessages, 200);
            var wanted = all.Where(u => u.Id > cursor).OrderBy(u => u.Id).Take(limit).ToList();
            if (wanted.Count == 0) return new MailFetchResult(true, null, [], maxUid.ToString());

            var messages = new List<MailEnvelope>(wanted.Count);
            foreach (var uid in wanted)
            {
                if (ct.IsCancellationRequested) break;
                var mime = await folder.GetMessageAsync(uid, ct).ConfigureAwait(false);
                messages.Add(ToEnvelope(account, folder.FullName, uid.Id, mime));
            }

            var next = wanted.Count >= limit ? wanted[^1].Id.ToString() : maxUid.ToString();
            return new MailFetchResult(true, null, messages, next);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MailFetchResult.Fail(Describe(ex));
        }
        finally
        {
            try { await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* 连接已断 / 服务器拒绝 QUIT 都不影响已取到的结果 */ }
        }
    }

    /// <summary>只读浏览：最近 N 封（可按 UID 向前翻页），不改轮询游标。</summary>
    public async Task<MailBrowseResult> ListAsync(
        MailAccount account, string? folderName, int limit, uint? beforeUid, CancellationToken ct)
    {
        using var client = new ImapClient();
        try
        {
            await ConnectImapAsync(client, account, ct).ConfigureAwait(false);
            await AuthenticateAsync(client, account, ct).ConfigureAwait(false);
            var name = string.IsNullOrWhiteSpace(folderName) ? account.Folder : folderName!;
            var folder = string.Equals(name, "INBOX", StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : client.GetFolder(name);
            if (folder is null) return MailBrowseResult.Fail("folder not found: " + name);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            var count = folder.Count;
            var all = await folder.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
            var wanted = all
                .Where(u => beforeUid is null || u.Id < beforeUid.Value)
                .OrderBy(u => u.Id)
                .TakeLast(Math.Clamp(limit, 1, 50))
                .ToList();
            if (wanted.Count == 0) return new MailBrowseResult(true, null, [], count);

            var summaries = await folder.FetchAsync(wanted,
                MessageSummaryItems.Envelope | MessageSummaryItems.UniqueId |
                MessageSummaryItems.BodyStructure | MessageSummaryItems.Size, ct).ConfigureAwait(false);
            var items = new List<MailBrowseItem>(summaries.Count);
            foreach (var summary in summaries)
            {
                if (summary.Envelope is not { } envelope) continue;
                var uid = summary.UniqueId;
                items.Add(new MailBrowseItem(
                    uid.Id,
                    envelope.Date ?? DateTimeOffset.MinValue,
                    envelope.From?.ToString() ?? "",
                    envelope.From?.Mailboxes.FirstOrDefault()?.Address ?? "",
                    envelope.To?.ToString() ?? "",
                    envelope.Subject ?? "",
                    envelope.MessageId ?? "",
                    HasAttachments(summary.Body),
                    (int)(summary.Size ?? 0)));
            }
            items.Sort((a, b) => b.Uid.CompareTo(a.Uid));
            return new MailBrowseResult(true, null, items, count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MailBrowseResult.Fail(Describe(ex));
        }
        finally
        {
            try { await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* 已断 / 服务器拒绝 QUIT 不影响结果 */ }
        }
    }

    /// <summary>按 UID 读单封（只读打开，不移动已读状态）。</summary>
    public async Task<MailReadResult> ReadAsync(MailAccount account, string? folderName, uint uid, CancellationToken ct)
    {
        using var client = new ImapClient();
        try
        {
            await ConnectImapAsync(client, account, ct).ConfigureAwait(false);
            await AuthenticateAsync(client, account, ct).ConfigureAwait(false);
            var name = string.IsNullOrWhiteSpace(folderName) ? account.Folder : folderName!;
            var folder = string.Equals(name, "INBOX", StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : client.GetFolder(name);
            if (folder is null) return MailReadResult.Fail("folder not found: " + name);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            var mime = await folder.GetMessageAsync(new UniqueId(uid), ct).ConfigureAwait(false);
            if (mime is null) return MailReadResult.Fail("uid not found: " + uid);
            return new MailReadResult(true, null, ToEnvelope(account, folder.FullName, uid, mime));
        }
        catch (MessageNotFoundException)
        {
            return MailReadResult.Fail("uid not found: " + uid);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MailReadResult.Fail(Describe(ex));
        }
        finally
        {
            try { await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* 已断 */ }
        }
    }

    private static bool HasAttachments(BodyPart? part)
    {
        switch (part)
        {
            case BodyPartMultipart multipart:
                foreach (var child in multipart.BodyParts)
                    if (HasAttachments(child)) return true;
                return false;
            case BodyPartBasic basic:
                return basic.IsAttachment;
            default:
                return false;
        }
    }

    public async Task<MailSendResult> SendAsync(
        MailAccount account, string to, string subject, string text, CancellationToken ct)
    {
        if (!account.CanSend) return MailSendResult.Fail("smtpHost is not configured");
        using var client = new SmtpClient();
        try
        {
            await client.ConnectAsync(account.SmtpHost, account.SmtpPort, Security(account.SmtpSecurity), ct)
                .ConfigureAwait(false);
            await AuthenticateAsync(client, account, ct).ConfigureAwait(false);
            var message = new MimeMessage();
            message.From.Add(MailboxAddress.Parse(account.Address));
            message.To.Add(MailboxAddress.Parse(to));
            message.Subject = subject ?? "";
            message.Body = new TextPart("plain") { Text = text ?? "" };
            await client.SendAsync(message, ct).ConfigureAwait(false);
            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
            return MailSendResult.Sent();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MailSendResult.Fail(Describe(ex));
        }
    }

    /// <summary>连接测试：只做 CONNECT + AUTHENTICATE + SELECT 文件夹，不取任何邮件。</summary>
    public async Task<MailSendResult> TestAccountAsync(MailAccount account, CancellationToken ct)
    {
        using var client = new ImapClient();
        try
        {
            await ConnectImapAsync(client, account, ct).ConfigureAwait(false);
            await AuthenticateAsync(client, account, ct).ConfigureAwait(false);
            var folder = string.Equals(account.Folder, "INBOX", StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : client.GetFolder(account.Folder);
            if (folder is null) return MailSendResult.Fail("folder not found: " + account.Folder);
            // MailKit 5.2 的 OpenAsync 返回 FolderAccess；邮件数要用 Count 取。
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
            return new MailSendResult(true, "connected; " + folder.Count + " messages in " + folder.Name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MailSendResult.Fail(Describe(ex));
        }
    }

    private static async Task AuthenticateAsync(ImapClient client, MailAccount account, CancellationToken ct)
    {
        if (account.UsesOAuth)
        {
            var sasl = new SaslMechanismOAuth2(account.Username, account.Token);
            await client.AuthenticateAsync(sasl, ct).ConfigureAwait(false);
            return;
        }
        await client.AuthenticateAsync(account.Username, account.Password, ct).ConfigureAwait(false);
    }

    private static async Task AuthenticateAsync(SmtpClient client, MailAccount account, CancellationToken ct)
    {
        if (account.UsesOAuth)
        {
            var sasl = new SaslMechanismOAuth2(account.Username, account.Token);
            await client.AuthenticateAsync(sasl, ct).ConfigureAwait(false);
            return;
        }
        await client.AuthenticateAsync(account.Username, account.Password, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 连接并发送 IMAP ID（RFC 2971）：网易（163 / 126 / yeah）在缺少 ID 时 AUTHENTICATE 能通过，
    /// 但随后的 SELECT / EXAMINE 返回 <c>NO Unsafe Login</c>。其它服务器不支持 ID 时跳过。
    /// </summary>
    private static async Task ConnectImapAsync(ImapClient client, MailAccount account, CancellationToken ct)
    {
        await client.ConnectAsync(account.ImapHost, account.ImapPort, Security(account.ImapSecurity), ct)
            .ConfigureAwait(false);
        if (!client.Capabilities.Contains(ImapCapability.Id)) return;
        await client.IdentifyAsync(new ImapImplementation
        {
            Name = "COAX Desktop",
            Version = typeof(MailKitTransport).Assembly.GetName().Version?.ToString() ?? "0",
            Vendor = "COAX",
        }, ct).ConfigureAwait(false);
    }

    private static SecureSocketOptions Security(string value) =>
        (value ?? "").Trim().ToLowerInvariant() switch
        {
            "starttls" => SecureSocketOptions.StartTls,
            "none" => SecureSocketOptions.None,
            _ => SecureSocketOptions.SslOnConnect,
        };

    private static MailEnvelope ToEnvelope(MailAccount account, string folder, uint uid, MimeMessage mime)
    {
        var attachments = new List<MailAttachment>();
        foreach (var entity in mime.Attachments)
        {
            var name = entity.ContentDisposition?.FileName ?? entity.ContentType.Name ?? "(unnamed)";
            var type = entity.ContentType.MimeType;
            long size = 0;
            try
            {
                if (entity is MimePart { Content.Stream.CanSeek: true } part)
                    size = part.Content.Stream.Length;
            }
            catch (Exception)
            {
                // 拿不到长度就记 0；大小只用于展示与附件白名单判断。
            }
            attachments.Add(new MailAttachment(name, type, size));
        }

        var text = mime.TextBody ?? "";
        var html = mime.HtmlBody ?? "";
        return new MailEnvelope(
            account.Id,
            folder,
            uid,
            mime.MessageId ?? "",
            mime.From.ToString(),
            mime.From.Mailboxes.FirstOrDefault()?.Address ?? "",
            mime.To.ToString(),
            mime.Subject ?? "",
            mime.Date,
            text,
            html,
            attachments,
            text.Length + html.Length);
    }

    /// <summary>把协议异常压成一行可读文案；凭据由调用方按账户列表再脱敏。</summary>
    private static string Describe(Exception ex) =>
        ex.GetType().Name + ": " + (ex.Message ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
}
