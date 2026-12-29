using System.Text.Json.Nodes;
using Coax.Desktop.Services.Mail;

namespace Coax.MailService;

/// <summary>
/// 离线自检（<c>--selftest</c>）：协议协商、工具清单、凭据加密与首启迁移。
/// 只使用临时 home，不联网、不碰用户配置。
/// </summary>
internal static class SelfTest
{
    private const string Secret = "SELFTEST-SECRET-CODE";

    public static async Task<int> RunAsync(string ignoredHome)
    {
        var failures = 0;
        var home = Path.Combine(Path.GetTempPath(), "coax-mail-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(home);
        try
        {
            failures += Check("version-negotiate",
                McpStdioServer.NegotiateVersion("2025-06-18") == "2025-06-18" &&
                McpStdioServer.NegotiateVersion("1999-01-01") == McpStdioServer.SupportedVersions[0] &&
                McpStdioServer.NegotiateVersion(null) == McpStdioServer.SupportedVersions[0]);

            var tools = new MailTools(home);
            var defs = tools.Definitions();
            var names = defs.Select(d => d["name"]?.GetValue<string>() ?? "").ToList();
            failures += Check("tools-list", names.Count >= 14 && names.Distinct(StringComparer.Ordinal).Count() == names.Count &&
                                              defs.All(d => d["inputSchema"]?["type"]?.GetValue<string>() == "object"));
            failures += Check("tools-contain-read-write",
                names.Contains("mail_list") && names.Contains("mail_read") &&
                names.Contains("mail_rule_upsert") && names.Contains("mail_account_upsert"));

            var account = new MailAccount(
                "selftest", "Selftest", "selftest@example.com",
                "imap.example.com", 993, "ssl", "password", "selftest@example.com",
                Secret, "", "INBOX", true);
            MailStore.SaveAccounts(home, [account], includeSecrets: true);
            failures += Check("plaintext-before-migrate",
                File.ReadAllText(MailFiles.Config(home)).Contains(Secret, StringComparison.Ordinal));

            var migrateError = MailSecretStore.Migrate(home, out var migrated);
            failures += Check("migrate-ok", migrateError is null && migrated == 1, migrateError);
            var configText = File.ReadAllText(MailFiles.Config(home));
            failures += Check("jsonc-no-secret", !configText.Contains(Secret, StringComparison.Ordinal));
            var parsed = MailJsonc.ReadObject(MailFiles.Config(home), out _);
            var accountNode = parsed?["accounts"]?[0] as JsonObject;
            failures += Check("jsonc-no-credential-keys",
                accountNode is not null && accountNode["password"] is null && accountNode["token"] is null);
            failures += Check("secrets-file", File.Exists(MailSecretStore.PathOf(home)));

            var loaded = MailSecretStore.LoadAccounts(home);
            failures += Check("decrypt-roundtrip",
                loaded.Accounts.Count == 1 && loaded.Accounts[0].Password == Secret,
                loaded.Error);

            var listed = await tools.CallAsync("mail_accounts_list", new JsonObject(), CancellationToken.None)
                .ConfigureAwait(false);
            var listJson = listed.Data?.ToJsonString() ?? "";
            failures += Check("masked-listing",
                !listed.IsError && !listJson.Contains(Secret, StringComparison.Ordinal) &&
                listJson.Contains("\"hasPassword\":true", StringComparison.Ordinal), listed.Text);
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 临时目录清理失败不影响结论 */ }
        }

        Console.WriteLine(failures == 0 ? "SELFTEST PASS" : "SELFTEST FAIL count=" + failures);
        return failures == 0 ? 0 : 1;
    }

    private static int Check(string name, bool ok, string? detail = null)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (ok || string.IsNullOrEmpty(detail) ? "" : "  " + detail));
        return ok ? 0 : 1;
    }
}
