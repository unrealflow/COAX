using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Mail;

/// <summary>一个账户的两份凭据（auth=password 用 Password，auth=oauth2 用 Token）。</summary>
public sealed record MailSecretPair(string Password, string Token);

/// <summary>
/// 凭据的 DPAPI（CurrentUser）存储：JSONC 只留非密字段，<c>password</c> / <c>token</c> 落
/// <c>coax-mail-secrets.json</c>（每项 base64 密文，熵 <c>coax-mail-v1</c>）。
/// <para>同一 Windows 用户才能解密；换用户 / 漫游到其它机器会失败，错误文案要能指向这一点。</para>
/// <para>迁移：首启把 JSONC 里的明文凭据加密写入 secrets，读回校验后再原子重写 JSONC；任何一步失败都不改原文件。</para>
/// </summary>
public static class MailSecretStore
{
    public const string FileName = "coax-mail-secrets.json";
    private const string EntropyText = "coax-mail-v1";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes(EntropyText);

    public static string PathOf(string home) => Path.Combine(home, FileName);

    /// <summary>读取并解密全部凭据；文件缺失返回空。解密失败按账户收集错误，不抛出。</summary>
    public static IReadOnlyDictionary<string, MailSecretPair> Load(string home, out string? error)
    {
        error = null;
        var path = PathOf(home);
        if (!File.Exists(path)) return new Dictionary<string, MailSecretPair>(StringComparer.Ordinal);
        var result = new Dictionary<string, MailSecretPair>(StringComparer.Ordinal);
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root?["accounts"] is not JsonObject accounts) return result;
            var errors = new List<string>();
            foreach (var pair in accounts)
            {
                if (pair.Value is not JsonObject entry) continue;
                try
                {
                    var password = Decrypt(Str(entry, "password"));
                    var token = Decrypt(Str(entry, "token"));
                    result[pair.Key] = new MailSecretPair(password, token);
                }
                catch (Exception ex)
                {
                    errors.Add(pair.Key + ": " + ex.GetType().Name);
                }
            }
            if (errors.Count > 0)
                error = "无法解密凭据（需要同一 Windows 用户）：" + string.Join("；", errors);
        }
        catch (Exception ex)
        {
            error = "读取 " + FileName + " 失败：" + ex.Message;
        }
        return result;
    }

    /// <summary>加密写回；失败返回 false 并给出错误（调用方决定是否继续）。</summary>
    public static bool Save(string home, IReadOnlyDictionary<string, MailSecretPair> secrets, out string? error)
    {
        error = null;
        try
        {
            var accounts = new JsonObject();
            foreach (var pair in secrets)
            {
                var entry = new JsonObject();
                if (pair.Value.Password.Length > 0) entry["password"] = Encrypt(pair.Value.Password);
                if (pair.Value.Token.Length > 0) entry["token"] = Encrypt(pair.Value.Token);
                if (entry.Count > 0) accounts[pair.Key] = entry;
            }
            var root = new JsonObject
            {
                ["version"] = 1,
                ["protection"] = "dpapi-current-user",
                ["entropy"] = EntropyText,
                ["accounts"] = accounts,
            };
            AtomicFile.WriteAllText(PathOf(home), root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
            return true;
        }
        catch (Exception ex)
        {
            error = "写入 " + FileName + " 失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 读取账户并把 secrets 合并进来（服务端 / 面板统一入口）。
    /// JSONC 不含凭据时用 <c>requireCredentials:false</c> 解析，再按账户补 password / token 并做完整校验。
    /// </summary>
    public static MailAccountConfig LoadAccounts(string home)
    {
        var raw = MailStore.LoadAccounts(home, requireCredentials: false);
        var secrets = Load(home, out var secretError);
        var list = new List<MailAccount>();
        var errors = new List<string>();
        if (raw.Error is { Length: > 0 }) errors.Add(raw.Error);
        if (secretError is { Length: > 0 }) errors.Add(secretError);
        foreach (var account in raw.Accounts)
        {
            var merged = secrets.TryGetValue(account.Id, out var pair)
                ? account with { Password = pair.Password, Token = pair.Token }
                : account;
            if (MailStore.ValidateAccount(merged) is { } invalid) errors.Add($"{account.Id}: {invalid}");
            else list.Add(merged);
        }
        return new MailAccountConfig(list, errors.Count > 0 ? string.Join("；", errors) : null);
    }

    /// <summary>把给定账户的凭据并入 secrets 文件（不带凭据的账户保留原有条目）。</summary>
    public static bool SaveAccounts(string home, IReadOnlyList<MailAccount> accounts, out string? error)
    {
        var secrets = new Dictionary<string, MailSecretPair>(Load(home, out _), StringComparer.Ordinal);
        foreach (var account in accounts)
        {
            if (account.Password.Length > 0 || account.Token.Length > 0)
                secrets[account.Id] = new MailSecretPair(account.Password, account.Token);
        }
        return Save(home, secrets, out error);
    }

    /// <summary>
    /// 首启迁移：JSONC 里的明文凭据 → secrets 文件，随后原子重写 JSONC 去掉凭据。
    /// 没有明文凭据时直接返回 null（幂等）。返回 null 表示成功；否则为错误文案。
    /// </summary>
    public static string? Migrate(string home, out int migrated)
    {
        migrated = 0;
        var raw = MailStore.LoadAccounts(home, requireCredentials: false);
        if (raw.Accounts.Count == 0) return raw.Error;
        var plaintext = raw.Accounts
            .Where(a => a.Password.Length > 0 || a.Token.Length > 0)
            .ToList();
        if (plaintext.Count == 0) return null;

        var secrets = new Dictionary<string, MailSecretPair>(Load(home, out _), StringComparer.Ordinal);
        foreach (var account in plaintext)
            secrets[account.Id] = new MailSecretPair(account.Password, account.Token);

        if (!Save(home, secrets, out var saveError)) return saveError;
        var verify = Load(home, out var verifyError);
        foreach (var account in plaintext)
        {
            if (!verify.TryGetValue(account.Id, out var pair) || pair.Password != account.Password || pair.Token != account.Token)
                return "迁移校验失败：" + (verifyError ?? ("账户 " + account.Id + " 读回不一致"));
        }

        MailStore.SaveAccounts(home, raw.Accounts, includeSecrets: false);
        migrated = plaintext.Count;
        return null;
    }

    private static string Encrypt(string value)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("邮箱凭据使用 Windows DPAPI（CurrentUser）加密；当前平台不支持");
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));
    }

    private static string Decrypt(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("邮箱凭据使用 Windows DPAPI（CurrentUser）加密；当前平台不支持");
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy, DataProtectionScope.CurrentUser));
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
