using System;
using System.IO;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>2026-12-11 对齐：记忆目录字面检索（T2）与会话导出（T3）。</summary>
public sealed class MemoryAndExportTests
{
    private static string TempRoot() => Path.Combine(Path.GetTempPath(), "coax-test-" + Guid.NewGuid().ToString("n")[..8]);

    private static void Cleanup(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }

    [Fact]
    public void MemorySearch_Scans_Memory_Dir_Recursively()
    {
        var root = TempRoot();
        try
        {
            var mem = Path.Combine(root, ".vscode", ".wci", "memory");
            Directory.CreateDirectory(Path.Combine(mem, "deep"));
            File.WriteAllText(Path.Combine(mem, "a.md"), "alpha\nBeta 命中\n");
            File.WriteAllText(Path.Combine(mem, "deep", "b.txt"), "beta again\n");

            var hit = MemorySearch.Search(root, "beta");
            Assert.Equal("ok", hit.Status);
            Assert.Equal(2, hit.FilesScanned);
            Assert.Equal(2, hit.FilesMatched);
            Assert.Equal(2, hit.Matches.Count);
            Assert.False(hit.Truncated);
            Assert.Equal(".vscode/.wci/memory/a.md", hit.Matches[0].File);
            Assert.Equal(2, hit.Matches[0].Line);
            Assert.Equal(1, hit.Matches[0].Column);
            Assert.Equal(".vscode/.wci/memory/deep/b.txt", hit.Matches[1].File);
            Assert.Equal(1, hit.Matches[1].Line);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void MemorySearch_Honours_Case_Limit_And_Statuses()
    {
        var root = TempRoot();
        try
        {
            var mem = Path.Combine(root, ".vscode", ".wci", "memory");
            Directory.CreateDirectory(mem);
            File.WriteAllText(Path.Combine(mem, "a.md"), "Beta\nbeta\n");

            Assert.Single(MemorySearch.Search(root, "beta", caseSensitive: true).Matches);
            var capped = MemorySearch.Search(root, "beta", limit: 1);
            Assert.Single(capped.Matches);
            Assert.True(capped.Truncated);

            Assert.Equal("no_query", MemorySearch.Search(root, "  ").Status);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void MemorySearch_No_Dir_And_Empty_Match()
    {
        var root = TempRoot();
        try
        {
            Directory.CreateDirectory(root);
            Assert.Equal("no_memory_dir", MemorySearch.Search(root, "beta").Status);

            var mem = Path.Combine(root, ".vscode", ".wci", "memory");
            Directory.CreateDirectory(mem);
            File.WriteAllText(Path.Combine(mem, "a.md"), "alpha\n");
            var empty = MemorySearch.Search(root, "beta");
            Assert.Equal("empty", empty.Status);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task KeepChange_No_Longer_Writes_StoreJson()
    {
        var root = TempRoot();
        try
        {
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "note.md");
            await File.WriteAllTextAsync(file, "after");
            var tracker = new ChangeTracker(root,
                new ChatACP.WorkerServer.Core.Workers.FsSnapshotStore());
            var entry = tracker.Record(new Coax.Acp.GrokFileWriteEvent(
                file, "before", "after", DateTimeOffset.UtcNow));
            await tracker.KeepAsync(entry);
            await tracker.KeepAsync(entry);

            Assert.Empty(new MemoryStore(root).All());
            Assert.False(File.Exists(Path.Combine(root, ".vscode", ".wci", "memory", "store.json")));
            Assert.Equal("Kept", entry.Status.ToString());
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SessionExport_Writes_Markdown_Under_SessionsExport()
    {
        var root = TempRoot();
        try
        {
            Directory.CreateDirectory(root);
            var rows = new TranscriptRow[]
            {
                new UserRow("问一下"),
                new AssistantRow("答一下"),
                new ThoughtRow("想法先放这"),
                new ErrorRow("出错了"),
            };
            var service = new SessionExportService(root,
                (caller, workerId, cwd) => new SessionExportSnapshot("grok", "sess-1", "标题", rows));
            var result = await service.ExportAsync("primary");
            Assert.True(result.Ok, result.Error);
            Assert.NotNull(result.Path);
            Assert.EndsWith(".md", result.Path);
            Assert.StartsWith("sessions-export/", result.RelativePath);
            Assert.Equal(4, result.Records);

            var text = await File.ReadAllTextAsync(result.Path!);
            Assert.Contains("# Coax session export", text);
            Assert.Contains("- agent: grok", text);
            Assert.Contains("- session_id: sess-1", text);
            Assert.Contains("## 👤 user", text);
            Assert.Contains("## 🤖 assistant", text);
            Assert.Contains("> 💭 thought: 想法先放这", text);
            Assert.Contains("> ⚠️ error: 出错了", text);

            var noThoughts = new SessionExportService(root,
                (caller, workerId, cwd) => new SessionExportSnapshot("grok", null, "标题", rows));
            var lean = await noThoughts.ExportAsync("primary", includeThoughts: false);
            Assert.True(lean.Ok, lean.Error);
            Assert.DoesNotContain("💭", await File.ReadAllTextAsync(lean.Path!));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SessionExport_Reports_Missing_Workspace_And_Session()
    {
        var service = new SessionExportService(Path.Combine(TempRoot(), "missing"),
            (caller, workerId, cwd) => null);
        var none = await service.ExportAsync("primary");
        Assert.False(none.Ok);
        Assert.Equal(SessionExportService.NoWorkspace, none.Error);

        var root = TempRoot();
        try
        {
            Directory.CreateDirectory(root);
            var noSession = new SessionExportService(root, (caller, workerId, cwd) => null);
            var result = await noSession.ExportAsync("primary");
            Assert.False(result.Ok);
            Assert.Equal(SessionExportService.NoSession, result.Error);
        }
        finally { Cleanup(root); }
    }
}
