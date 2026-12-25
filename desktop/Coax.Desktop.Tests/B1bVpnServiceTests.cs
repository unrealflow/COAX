using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-5 / S-11：VPN 核心下载策略（仅 https、主机白名单、SHA-256 必配且校验一致、失败不落盘）、
/// 流式哈希复制，以及 StartAsync 的 ArgumentList 构造。
/// </summary>
public sealed class B1bVpnServiceTests : IDisposable
{
    private readonly string _root;
    private readonly byte[] _coreBytes;

    public B1bVpnServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-vpn-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        // 必须 >= MinCoreBytes（1 MB）才会被当作有效内核。
        _coreBytes = new byte[1024 * 1024 + 128];
        new Random(42).NextBytes(_coreBytes);
    }

    public void Dispose()
    {
        VpnService.DownloadStreamForTest = null;
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private string TargetPath => Path.Combine(_root, "bin", "mihomo.exe");

    [Fact]
    public async Task Download_Rejects_NonHttps_And_Does_Not_Land_Target()
    {
        var logs = new List<string>();
        var result = await VpnService.DownloadCoreFileAsync(
            "http://example.com/mihomo.exe", TargetPath, ["example.com"], Sha256Hex(_coreBytes),
            logs.Add, CancellationToken.None);
        Assert.Equal("core-url-invalid", result.Error);
        Assert.False(File.Exists(TargetPath));
        Assert.False(File.Exists(TargetPath + ".download"));
        Assert.Contains(logs, l => l.Contains("https"));
    }

    [Fact]
    public async Task Download_Rejects_Empty_Or_NonMatching_Whitelist()
    {
        var url = "https://cdn.example.com/mihomo.exe";
        var empty = await VpnService.DownloadCoreFileAsync(
            url, TargetPath, [], Sha256Hex(_coreBytes), null, CancellationToken.None);
        Assert.Equal("core-host-not-allowed", empty.Error);
        Assert.False(File.Exists(TargetPath));

        var otherHost = await VpnService.DownloadCoreFileAsync(
            url, TargetPath, ["other.example.com"], Sha256Hex(_coreBytes), null, CancellationToken.None);
        Assert.Equal("core-host-not-allowed", otherHost.Error);
        Assert.False(File.Exists(TargetPath));
    }

    [Fact]
    public async Task Download_Rejects_Missing_Or_Invalid_Hash()
    {
        var url = "https://cdn.example.com/mihomo.exe";
        var missing = await VpnService.DownloadCoreFileAsync(
            url, TargetPath, ["cdn.example.com"], null, null, CancellationToken.None);
        Assert.Equal("core-hash-missing", missing.Error);
        Assert.False(File.Exists(TargetPath));

        var invalid = await VpnService.DownloadCoreFileAsync(
            url, TargetPath, ["cdn.example.com"], "not-a-sha256", null, CancellationToken.None);
        Assert.Equal("core-hash-missing", invalid.Error);
        Assert.False(File.Exists(TargetPath));
    }

    [Fact]
    public async Task Download_Rejects_Hash_Mismatch_And_Deletes_Temp_File()
    {
        var wrong = new string('0', 64);
        VpnService.DownloadStreamForTest = (_, _) => Task.FromResult<Stream>(new MemoryStream(_coreBytes));
        var logs = new List<string>();
        var result = await VpnService.DownloadCoreFileAsync(
            "https://cdn.example.com/mihomo.exe", TargetPath, ["CDN.Example.com"], wrong,
            logs.Add, CancellationToken.None);

        Assert.Equal("core-hash-mismatch", result.Error);
        Assert.False(File.Exists(TargetPath));
        Assert.False(File.Exists(TargetPath + ".download"));
        Assert.Contains(logs, l => l.Contains("SHA-256"));
    }

    [Fact]
    public async Task Download_Accepts_Hash_Match_And_Lands_Target()
    {
        var expected = Sha256Hex(_coreBytes).ToUpperInvariant(); // 大小写不敏感
        VpnService.DownloadStreamForTest = (_, _) => Task.FromResult<Stream>(new MemoryStream(_coreBytes));
        var result = await VpnService.DownloadCoreFileAsync(
            "https://cdn.example.com/mihomo.exe", TargetPath, ["cdn.example.com"], expected,
            null, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(_coreBytes.Length, result.Size);
        Assert.True(File.Exists(TargetPath));
        Assert.Equal(_coreBytes, File.ReadAllBytes(TargetPath));
        Assert.False(File.Exists(TargetPath + ".download"));
    }

    [Fact]
    public async Task Download_Rejects_TooSmall_File_And_Does_Not_Land_Target()
    {
        var small = new byte[16];
        VpnService.DownloadStreamForTest = (_, _) => Task.FromResult<Stream>(new MemoryStream(small));
        var result = await VpnService.DownloadCoreFileAsync(
            "https://cdn.example.com/mihomo.exe", TargetPath, ["cdn.example.com"], Sha256Hex(small),
            null, CancellationToken.None);

        Assert.Equal("core-download-invalid", result.Error);
        Assert.False(File.Exists(TargetPath));
        Assert.False(File.Exists(TargetPath + ".download"));
    }

    [Fact]
    public async Task CopyAndHashAsync_Copies_Full_Stream_And_Returns_Sha256()
    {
        var data = Encoding.UTF8.GetBytes(new string('x', 200_000));
        await using var src = new MemoryStream(data);
        await using var dst = new MemoryStream();
        var hash = await VpnService.CopyAndHashAsync(src, dst, CancellationToken.None);
        Assert.Equal(Sha256Hex(data), hash);
        Assert.Equal(data, dst.ToArray());
    }

    [Fact]
    public void WhiteSpace_In_DataDir_And_Config_Stay_Single_Arguments()
    {
        var dataDir = Path.Combine(_root, "dir with \"quotes\" & spaces");
        var config = Path.Combine(dataDir, "config.yaml");
        var psi = VpnService.BuildStartInfo(@"C:\Tools\mihomo.exe", dataDir, config, dataDir);

        Assert.Equal(@"C:\Tools\mihomo.exe", psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(["-d", dataDir, "-f", config], psi.ArgumentList);
        Assert.Empty(psi.Arguments);
    }

    [Theory]
    [InlineData("example.com", true)]
    [InlineData("EXAMPLE.COM", true)]
    [InlineData("cdn.example.com", false)]
    [InlineData("", false)]
    public void AllowedHost_Matches_Exact_Host_Case_Insensitively(string host, bool expected)
    {
        Assert.Equal(expected, VpnService.IsAllowedCoreHost(host, ["example.com"]));
        Assert.False(VpnService.IsAllowedCoreHost("example.com", []));
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("SHA256:0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", true)]
    [InlineData("0123456789abcdef", false)]
    [InlineData("zz3456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    [InlineData(null, false)]
    public void Sha256_Validation_Requires_64_Hex_Chars(string? value, bool expected)
    {
        Assert.Equal(expected, VpnService.IsValidSha256(value, out _));
    }

    [Fact]
    public async Task Panel_SaveCorePolicy_Writes_Whitelist_And_Sha_To_AgentsJson()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var previous = Environment.GetEnvironmentVariable("CHATACP_HOME");
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            File.WriteAllText(Path.Combine(home, "agents.json"),
                "{\"vpn\":{\"subscriptionUrl\":\"https://sub.example/x\"}}", new UTF8Encoding(false));
            var dataDir = Path.Combine(_root, "vpn-data");
            await using var service = new VpnService(_root, null, dataDir);
            var vm = new VpnPanelViewModel(service);
            vm.ReleaseResources();
            vm.CoreAllowedHostsText = "cdn.example.com, example.com";
            vm.CoreSha256 = new string('a', 64);
            vm.SaveCorePolicyCommand.Execute(null);
            Assert.Equal("Saved", vm.CorePolicyStatus);

            var cfg = VpnService.ReadConfigForTest();
            Assert.Equal(["cdn.example.com", "example.com"], cfg.CoreAllowedHosts);
            Assert.Equal(new string('a', 64), cfg.CoreSha256);

            var disk = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "agents.json")))!.AsObject();
            Assert.Equal("https://sub.example/x", disk["vpn"]!["subscriptionUrl"]!.GetValue<string>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATACP_HOME", previous);
        }
    }

    [Fact]
    public async Task Panel_SaveCorePolicy_Failure_Shows_SaveFailureText()
    {
        var home = Path.Combine(_root, "home-fail");
        Directory.CreateDirectory(home);
        // 目录占住 agents.json：Save 换名失败 → 状态含 SaveFailureText。
        Directory.CreateDirectory(Path.Combine(home, "agents.json"));
        var previous = Environment.GetEnvironmentVariable("CHATACP_HOME");
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            var dataDir = Path.Combine(_root, "vpn-data-fail");
            await using var service = new VpnService(_root, null, dataDir);
            var vm = new VpnPanelViewModel(service);
            vm.ReleaseResources();
            vm.CoreAllowedHostsText = "example.com";
            vm.SaveCorePolicyCommand.Execute(null);
            Assert.StartsWith("Save failed: ", vm.CorePolicyStatus);
            Assert.Contains("Write failed", vm.CorePolicyStatus);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATACP_HOME", previous);
        }
    }

    [Fact]
    public async Task Panel_ErrorText_Maps_Core_Errors_To_Actionable_Text()
    {
        var home = Path.Combine(_root, "home-err");
        Directory.CreateDirectory(home);
        var previous = Environment.GetEnvironmentVariable("CHATACP_HOME");
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            var dataDir = Path.Combine(_root, "vpn-data-err");
            await using var service = new VpnService(_root, null, dataDir);
            var vm = new VpnPanelViewModel(service);
            vm.ReleaseResources();

            vm.Status = vm.Status with { Error = "core-host-not-allowed" };
            Assert.Contains("vpn.coreAllowedHosts", vm.ErrorText);
            Assert.Contains("Save Core Policy", vm.ErrorText);

            vm.Status = vm.Status with { Error = "core-hash-missing" };
            Assert.Contains("vpn.coreSha256", vm.ErrorText);
            Assert.Contains("Save Core Policy", vm.ErrorText);

            vm.Status = vm.Status with { Error = "core-download-failed" };
            Assert.Contains("stop mihomo", vm.ErrorText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATACP_HOME", previous);
        }
    }
}
