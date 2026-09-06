using System.Security.Cryptography;
using System.Text;
using ChatACP.WorkerServer;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Auth;

/// <summary>
/// AuthCheck.Authenticate token 类别矩阵：主 token（面板/CLI）与派生 token
/// （agent 进程）的身份判定是 HT-01/HT-02 修复的根基 —— 角色由 token 类别决定，
/// 请求头（X-ChatACP-Caller）不再参与。
/// </summary>
public class AuthCheckTests
{
    private const string Master = "0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Secret = "fedcba9876543210fedcba9876543210fedcba9876543210";

    private static string Derived(string workerId) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(workerId)))
            .ToLowerInvariant();

    private static AuthCheck.AuthResult Auth(string? token, string? workerId = null) =>
        AuthCheck.Authenticate(token is null ? null : $"Bearer {token}", Master, Secret, workerId);

    [Fact]
    public void Master_token_authenticates_as_master()
    {
        var r = Auth(Master);
        Assert.Equal(AuthCategory.Master, r.Category);
        Assert.Null(r.WorkerId);
    }

    [Fact]
    public void Valid_derived_token_authenticates_as_worker_bound_to_id()
    {
        var r = Auth(Derived("w_abc"), "w_abc");
        Assert.Equal(AuthCategory.Worker, r.Category);
        Assert.Equal("w_abc", r.WorkerId);
    }

    [Fact]
    public void Derived_token_with_wrong_worker_id_is_rejected()
    {
        Assert.Equal(AuthCategory.None, Auth(Derived("w_abc"), "w_forged").Category);
    }

    [Fact]
    public void Non_master_token_without_worker_id_header_is_rejected()
    {
        Assert.Equal(AuthCategory.None, Auth(Derived("w_abc")).Category);
        Assert.Equal(AuthCategory.None, Auth("not-a-real-token").Category);
    }

    [Fact]
    public void Master_token_wins_even_with_worker_headers_present()
    {
        // 主 token 持有者带 worker 头（e2e 模拟场景）仍按 master 判定
        var r = Auth(Master, "w_abc");
        Assert.Equal(AuthCategory.Master, r.Category);
    }

    [Fact]
    public void Missing_or_malformed_header_is_rejected()
    {
        Assert.Equal(AuthCategory.None, AuthCheck.Authenticate(null, Master, Secret, null).Category);
        Assert.Equal(AuthCategory.None, AuthCheck.Authenticate("", Master, Secret, null).Category);
        Assert.Equal(AuthCategory.None, AuthCheck.Authenticate("Basic abc", Master, Secret, null).Category);
        Assert.Equal(AuthCategory.None, AuthCheck.Authenticate("Bearer", Master, Secret, null).Category);
        Assert.Equal(AuthCategory.None, AuthCheck.Authenticate("Bearer ", Master, Secret, null).Category);
    }

    [Fact]
    public void Empty_secret_rejects_derived_path()
    {
        Assert.Equal(AuthCategory.None, AuthCheck.Authenticate($"Bearer {Derived("w_abc")}", Master, "", "w_abc").Category);
    }

    [Fact]
    public void Master_compare_is_case_sensitive_hex()
    {
        // 恒时比较仍要求逐字节一致（hex 大小写不放宽）
        Assert.Equal(AuthCategory.None, Auth(Master.ToUpperInvariant()).Category);
    }
}
