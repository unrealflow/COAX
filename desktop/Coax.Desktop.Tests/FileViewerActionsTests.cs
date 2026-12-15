using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>文件查看器新增的两个交付入口：一键复制正文、把文件作为引用加入对话草稿。</summary>
public sealed class FileViewerActionsTests
{
    private static (FileViewerViewModel Vm, InMemoryClipboardService Clipboard, string Dir) NewViewer()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-viewer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var clipboard = new InMemoryClipboardService();
        var vm = new FileViewerViewModel(dir, new SynchronousUiDispatcher(), clipboard);
        return (vm, clipboard, dir);
    }

    private static string Write(string dir, string name, string text)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void CopyContent_UsesCachedMarkdown()
    {
        var (vm, clipboard, dir) = NewViewer();
        try
        {
            var path = Write(dir, "note.md", "# 标题\n\n正文");
            var tab = new EditorTab(path) { CachedMarkdown = "# 标题\n\n正文" };
            vm.CopyContent(tab);
            // InMemory 实现的写入是同步完成的；异步等待兜底。
            var text = clipboard.Text;
            Assert.Equal("# 标题\n\n正文", text);
            Assert.True(vm.HasCopiedNotice);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void CopyContent_FallsBackToLinesThenDisk()
    {
        var (vm, clipboard, dir) = NewViewer();
        try
        {
            var path = Write(dir, "code.cs", "line-1\nline-2");
            var tab = new EditorTab(path)
            {
                CachedLines = [new ViewerLine(1, [], "line-1"), new ViewerLine(2, [], "line-2")],
            };
            vm.CopyContent(tab);
            Assert.Equal("line-1\nline-2", clipboard.Text);

            // 缓存被预算丢掉时读盘（内容以磁盘为准）。
            tab.Invalidate();
            vm.CopyContent(tab);
            Assert.Equal("line-1\nline-2", clipboard.Text);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task CopyContent_EmptyFileDoesNotTouchClipboard()
    {
        var (vm, clipboard, dir) = NewViewer();
        try
        {
            await clipboard.SetTextAsync("未变");
            var path = Write(dir, "empty.txt", "");
            vm.CopyContent(new EditorTab(path));
            Assert.Equal("未变", clipboard.Text);
            Assert.False(vm.HasCopiedNotice);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void RequestAddToChat_RaisesPathOfGivenOrActiveTab()
    {
        var (vm, _, dir) = NewViewer();
        try
        {
            var first = Write(dir, "a.cs", "a");
            var second = Write(dir, "b.cs", "b");
            var seen = new System.Collections.Generic.List<string>();
            vm.AddToChatRequested += seen.Add;

            vm.RequestAddToChat(new EditorTab(first));
            Assert.Equal([first], seen);

            // 不给参数时用活动页签；没有活动页签则什么都不发。
            vm.RequestAddToChat(null);
            Assert.Single(seen);
        }
        finally { Cleanup(dir); }
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 临时目录 */ }
    }
}