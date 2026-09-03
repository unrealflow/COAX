using ChatACP.WorkerServer.Core;
using Xunit;
// WorkflowLibraryTests.cs — 双库文件操作：roots 解析 / slugify / parseScriptRef /
// uniqueStem / 建·列·改·删·移动（workspace ↔ global）/ 库根越权拒绝。

using ChatACP.WorkerServer.Core.Workflow;

namespace ChatACP.WorkerServer.Tests.Workflow;

public class WorkflowLibraryTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "wflib-" + Guid.NewGuid().ToString("N"));
    private readonly string _ws = Path.Combine(Path.GetTempPath(), "wfws-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch { }
        try { Directory.Delete(_ws, true); } catch { }
    }

    [Fact]
    public void ResolveRoots_joins_home_and_workspace()
    {
        var roots = WorkflowLibrary.ResolveRoots(_home, _ws, ".wci/workflows");
        Assert.Equal(Path.Combine(_home, ".chatacp", "workflows"), roots.GlobalDir);
        Assert.Equal(Path.Combine(_ws, ".wci", "workflows"), roots.WorkspaceDir);
    }

    [Fact]
    public void ResolveRoots_rejects_absolute_or_parent_traversing_workspace_path()
    {
        var roots = WorkflowLibrary.ResolveRoots(_home, _ws, @"C:\evil");
        Assert.Equal(Path.Combine(_ws, ".wci", "workflows"), roots.WorkspaceDir);
        var roots2 = WorkflowLibrary.ResolveRoots(_home, _ws, "../evil");
        Assert.Equal(Path.Combine(_ws, ".wci", "workflows"), roots2.WorkspaceDir);
        var roots3 = WorkflowLibrary.ResolveRoots(_home, null, null);
        Assert.Null(roots3.WorkspaceDir);
    }

    [Theory]
    [InlineData("设计 实现", "设计-实现")]
    [InlineData("Hello   World", "Hello-World")]
    [InlineData("a/b\\c:d*e", "a-b-c-d-e")]
    [InlineData("...dots...", "dots")]
    [InlineData("---", "untitled")]
    [InlineData("", "untitled")]
    public void SlugifyWorkflowName_normalizes_names(string input, string expected)
    {
        Assert.Equal(expected, WorkflowLibrary.SlugifyWorkflowName(input));
    }

    [Theory]
    [InlineData("foo", null, "foo")]
    [InlineData("foo.rhai", null, "foo")]
    [InlineData("workspace:foo.RHAI", "workspace", "foo")]
    [InlineData("global:bar", "global", "bar")]
    public void ParseScriptRef_accepts_stem_forms(string input, string? storage, string stem)
    {
        var (s, st) = WorkflowLibrary.ParseScriptRef(input);
        Assert.Equal(storage, s);
        Assert.Equal(stem, st);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("unknown:stem")]
    public void ParseScriptRef_rejects_path_like_refs(string input)
    {
        Assert.Throws<ArgumentException>(() => WorkflowLibrary.ParseScriptRef(input));
    }

    [Fact]
    public void UniqueStem_appends_numeric_suffix_on_conflict()
    {
        var dir = Path.Combine(_home, "lib");
        Directory.CreateDirectory(dir);
        Assert.Equal("foo", WorkflowLibrary.UniqueStem(dir, "foo"));
        File.WriteAllText(Path.Combine(dir, "foo.rhai"), "x");
        Assert.Equal("foo-2", WorkflowLibrary.UniqueStem(dir, "foo"));
        File.WriteAllText(Path.Combine(dir, "foo-2.rhai"), "x");
        Assert.Equal("foo-3", WorkflowLibrary.UniqueStem(dir, "foo"));
    }

    [Fact]
    public void Write_read_scan_remove_rename_roundtrip()
    {
        var roots = WorkflowLibrary.ResolveRoots(_home, _ws, null);
        Directory.CreateDirectory(roots.WorkspaceDir!);

        var wsFile = Path.Combine(roots.WorkspaceDir!, "alpha.rhai");
        WorkflowLibrary.WriteLibraryFile(wsFile, "let meta = #{ name: \"alpha\", description: \"d\" };", roots);
        Assert.Equal("let meta = #{ name: \"alpha\", description: \"d\" };", WorkflowLibrary.ReadLibraryFile(wsFile, roots));

        var gFile = Path.Combine(roots.GlobalDir, "beta.rhai");
        WorkflowLibrary.WriteLibraryFile(gFile, "let meta = #{ name: \"beta\", description: \"d\" };", roots);

        var scanned = WorkflowLibrary.ScanLibrary(roots);
        Assert.Equal(2, scanned.Count);
        Assert.Contains(scanned, f => f.Storage == "workspace" && f.Stem == "alpha");
        Assert.Contains(scanned, f => f.Storage == "global" && f.Stem == "beta");

        // workspace ↔ global 移动
        var movedTo = Path.Combine(roots.GlobalDir, "alpha.rhai");
        WorkflowLibrary.RenameLibraryFile(wsFile, movedTo, roots);
        Assert.False(File.Exists(wsFile));
        Assert.True(File.Exists(movedTo));
        Assert.Equal(2, WorkflowLibrary.ScanLibrary(roots).Count(f => f.Storage == "global"));

        // 删除
        WorkflowLibrary.RemoveLibraryFile(movedTo, roots);
        Assert.False(File.Exists(movedTo));
    }

    [Fact]
    public void Library_ops_reject_paths_outside_roots()
    {
        var roots = WorkflowLibrary.ResolveRoots(_home, _ws, null);
        var outside = Path.Combine(Path.GetTempPath(), "outside.rhai");
        Assert.Throws<UnauthorizedAccessException>(() => WorkflowLibrary.ReadLibraryFile(outside, roots));
        Assert.Throws<UnauthorizedAccessException>(() => WorkflowLibrary.WriteLibraryFile(outside, "x", roots));
        Assert.Throws<UnauthorizedAccessException>(() => WorkflowLibrary.RemoveLibraryFile(outside, roots));
    }

    [Fact]
    public void ScanLibrary_truncates_to_200_per_root()
    {
        var roots = WorkflowLibrary.ResolveRoots(_home, _ws, null);
        Directory.CreateDirectory(roots.GlobalDir);
        for (int i = 0; i < 205; i++)
        {
            File.WriteAllText(Path.Combine(roots.GlobalDir, $"s{i:000}.rhai"), "x");
        }
        var files = WorkflowLibrary.ScanLibrary(roots).Where(f => f.Storage == "global").ToList();
        Assert.Equal(200, files.Count);
    }
}
