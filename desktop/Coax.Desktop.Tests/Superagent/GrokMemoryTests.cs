using System.Text;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// Grok memory-v2 只读工具底座的回归：BLAKE3 向量、工作区目录名、远端名归一化、文件枚举 / 读取 / 检索。
/// </summary>
public sealed class GrokMemoryTests
{
    [Fact]
    public void Blake3_MatchesOfficialVectors()
    {
        Assert.Equal("af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262",
            Convert.ToHexStringLower(Blake3.Hash(ReadOnlySpan<byte>.Empty)));
        Assert.Equal("6437b3ac38465133ffb63b75273a8db548c558465d79db03fd359c6cd5bd9d85",
            Convert.ToHexStringLower(Blake3.Hash("abc"u8)));
    }

    [Fact]
    public void WorkspaceHash_MatchesGrokDirectoryForCoax()
    {
        // 本机 Grok 给 origin unrealflow/COAX 生成的目录名是 coax-0ba23b7e，与这里的前 8 位一致。
        Assert.Equal("0ba23b7e", Blake3.Hex8("unrealflow/COAX"u8));
    }

    [Theory]
    [InlineData("https://github.com/unrealflow/COAX.git", "unrealflow/COAX")]
    [InlineData("git@github.com:unrealflow/COAX.git", "unrealflow/COAX")]
    [InlineData("ssh://git@github.com/unrealflow/COAX.git", "unrealflow/COAX")]
    [InlineData("https://github.com/unrealflow/COAX/", "unrealflow/COAX")]
    public void NormalizeRemoteUrl_MatchesGrokShape(string url, string expected) =>
        Assert.Equal(expected, GrokMemoryStore.NormalizeRemoteUrl(url));

    [Fact]
    public void NormalizeRemoteUrl_RejectsUnusableForms()
    {
        Assert.Null(GrokMemoryStore.NormalizeRemoteUrl(@"C:\repo\COAX"));
        Assert.Null(GrokMemoryStore.NormalizeRemoteUrl("https://github.com/only-repo"));
        Assert.Null(GrokMemoryStore.NormalizeRemoteUrl(""));
    }

    [Theory]
    [InlineData("COAX", "coax")]
    [InlineData("SDK/COAX", "sdk-coax")]
    [InlineData("中文 目录", "workspace")]
    [InlineData("--a--b--", "a-b")]
    public void Slugify_MatchesGrokShape(string input, string expected)
    {
        var slug = GrokMemoryStore.Slugify(input, 40);
        if (slug.Length == 0) slug = "workspace";
        Assert.Equal(expected, slug);
    }

    [Fact]
    public void Store_ListsReadsAndSearchesBothScopes()
    {
        var root = TempRoot();
        try
        {
            var workspace = Path.Combine(root, "repo");
            Directory.CreateDirectory(workspace);
            var store = new GrokMemoryStore(Path.Combine(root, "memory-v2"));
            var wsDir = store.WorkspaceDirectory(workspace);
            Directory.CreateDirectory(Path.Combine(wsDir, "topics"));
            Directory.CreateDirectory(Path.Combine(wsDir, "observations", "_inbox"));
            Directory.CreateDirectory(Path.Combine(store.Root, "global", "topics"));

            File.WriteAllText(Path.Combine(wsDir, "MEMORY.md"), "# Workspace index\n- 构建\n",
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(wsDir, "topics", "构建.md"),
                "# 构建\n\n- 构建脚本用 build.ps1。\n- 禁止手工删 bin。\n", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(wsDir, "observations", "_inbox", "o1.md"),
                "构建日志峰值 500 MB\n", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(store.Root, "global", "topics", "偏好.md"),
                "构建前先看 docs/design。\n", new UTF8Encoding(false));

            var snapshots = store.List(workspace, "all");
            Assert.Equal(new[] { "workspace", "global" }, snapshots.Select(s => s.Scope));
            Assert.True(snapshots[0].Exists);
            Assert.Contains(snapshots[0].Topics, t => t.Path == "构建.md");
            Assert.Contains(snapshots[0].Observations, o => o.Path == "o1.md");
            Assert.Contains("Workspace index", snapshots[0].Index);

            var read = store.Read(workspace, "topics/构建.md", out var error, from: 3, lines: 1);
            Assert.Null(error);
            Assert.NotNull(read);
            Assert.Equal("workspace", read!.Scope);
            Assert.Equal(5, read.TotalLines);
            Assert.Contains("3→", read.Content);
            Assert.Contains("build.ps1", read.Content);

            var globalRead = store.Read(workspace, "global/topics/偏好.md", out var globalError);
            Assert.Null(globalError);
            Assert.Equal("global", globalRead!.Scope);

            var search = store.Search(workspace, "构建", "all", 20);
            Assert.Equal("ok", search.Status);
            Assert.Contains(search.Matches, m => m.Scope == "workspace" && m.Path == "构建.md");
            Assert.Contains(search.Matches, m => m.Scope == "global");

            var rejected = store.Read(workspace, "../topics/构建.md", out var rejectedError);
            Assert.Null(rejected);
            Assert.Contains("..", rejectedError);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-memory-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void TryDelete(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (Exception) { /* 测试清理失败不改变断言结果 */ }
    }
}

