using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Local;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-3 / S-06 与 B1-5 / S-13 的公共底座：Mcp-Session-Id 随机化 + TTL 登记表，
/// 以及本地桥请求体的有界读取（恰好上限放行，超限返回 exceeded）。
/// </summary>
public sealed class B1bMcpSessionTests
{
    [Fact]
    public void TouchOrIssue_Generates_Random_Ids_And_Reuses_Active_Ones()
    {
        var now = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        var registry = new McpSessionRegistry(TimeSpan.FromMinutes(5), () => now);

        var first = registry.TouchOrIssue(null);
        var second = registry.TouchOrIssue(null);
        Assert.NotEqual(first, second);
        Assert.Matches("^coax-[0-9a-f]{32}$", first);
        Assert.Equal(first, registry.TouchOrIssue(first));
        Assert.True(registry.IsActive(first));
        Assert.Equal(2, registry.Count);
    }

    [Fact]
    public void Session_Expires_After_Ttl_And_Prune_Removes_It()
    {
        var now = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        var registry = new McpSessionRegistry(TimeSpan.FromMinutes(5), () => now);
        var id = registry.TouchOrIssue(null);

        // TTL 内续期：过期时间从最近使用时刻重新计算。
        now = now.AddMinutes(4);
        Assert.Equal(id, registry.TouchOrIssue(id));
        now = now.AddMinutes(4);
        Assert.True(registry.IsActive(id));

        now = now.AddMinutes(6);
        Assert.False(registry.IsActive(id));
        Assert.Equal(1, registry.Prune());
        Assert.Equal(0, registry.Count);

        var replacement = registry.TouchOrIssue(id);
        Assert.NotEqual(id, replacement);
        Assert.True(registry.IsActive(replacement));
        Assert.False(registry.IsActive(id));
    }

    [Fact]
    public void Remove_Invalidates_Session_Explicitly()
    {
        var registry = new McpSessionRegistry();
        var id = registry.TouchOrIssue(null);
        Assert.True(registry.Remove(id));
        Assert.False(registry.IsActive(id));
        Assert.False(registry.Remove(id));
        Assert.NotEqual(id, registry.TouchOrIssue(id));
    }

    [Fact]
    public void NewId_Is_Random_With_Coax_Prefix()
    {
        var a = McpSessionRegistry.NewId();
        var b = McpSessionRegistry.NewId();
        Assert.NotEqual(a, b);
        Assert.Matches(new Regex("^coax-[0-9a-f]{32}$"), a);
        Assert.True(McpSessionRegistry.DefaultTtl >= TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task ReadBoundedTextAsync_Allows_Exact_Limit_And_Rejects_Over()
    {
        var exact = Encoding.UTF8.GetBytes("{\"ok\":true}");
        await using (var stream = new MemoryStream(exact))
        {
            var (text, exceeded) = await LocalEndpointPolicy.ReadBoundedTextAsync(stream, exact.Length);
            Assert.False(exceeded);
            Assert.Equal("{\"ok\":true}", text);
        }

        await using (var stream = new MemoryStream(exact))
        {
            var (text, exceeded) = await LocalEndpointPolicy.ReadBoundedTextAsync(stream, exact.Length - 1);
            Assert.True(exceeded);
            Assert.Null(text);
        }
    }

    [Fact]
    public async Task ReadBoundedTextAsync_Counts_Characters_Across_Chunks_And_Validates_Max()
    {
        var text = new string('a', 20_000);
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
        {
            var (read, exceeded) = await LocalEndpointPolicy.ReadBoundedTextAsync(stream, 20_001);
            Assert.False(exceeded);
            Assert.Equal(20_000, read!.Length);
        }
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
        {
            var (read, exceeded) = await LocalEndpointPolicy.ReadBoundedTextAsync(stream, 19_999);
            Assert.True(exceeded);
            Assert.Null(read);
        }
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => LocalEndpointPolicy.ReadBoundedTextAsync(new MemoryStream(), 0));
    }
}
