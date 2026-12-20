using ChatACP.WorkerServer.Core;
using Xunit;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// 5) WritePipeline：5 类错误各触发一次 + 成功路径回读校验 + EOL 归一 + stale-write 基线分叉拒绝。
public class WritePipelineTests : IDisposable
{
    private readonly string _root;
    private readonly FsSnapshotStore _store = new();

    public WritePipelineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "chatacp-wp-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private WritePipelineRequest Req(string duty, string filePath, string content,
        string policy = "off",
        Func<System.Text.Json.Nodes.JsonObject, Task<System.Text.Json.Nodes.JsonObject?>>? dirty = null,
        Func<string, Task<bool>>? confirm = null,
        bool hasClient = true)
        => new()
        {
            WorkspaceId = "ws-test",
            Duty = duty,
            WorkspaceRoots = [_root],
            Cwd = _root,
            FilePath = filePath,
            Content = content,
            SnapshotStore = _store,
            GuardEnabled = true,
            PreserveEol = true,
            DirtyFilePolicy = policy,
            DirtyPathsQuery = dirty,
            ConfirmAsync = confirm,
            HasConfirmClient = hasClient,
            ConfirmTimeoutMs = 300,
        };

    [Fact]
    public async Task DutyGate_BlocksNonDeveloper()
    {
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            WritePipeline.WriteAsync(Req(WorkerDutyId.Designer, "a.md", "x")));
        Assert.Equal(ErrorCodes.WriteForbidden, err.Code);

        err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            WritePipeline.WriteAsync(Req(WorkerDutyId.DesignerReviewer, "a.md", "x")));
        Assert.Equal(ErrorCodes.WriteForbidden, err.Code);
    }

    [Fact]
    public async Task WorkspaceBoundary_BlocksOutside()
    {
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, @"C:\Windows\evil.txt", "x")));
        Assert.Equal(ErrorCodes.WriteOutsideWorkspace, err.Code);
    }

    [Fact]
    public async Task DirtyPolicy_Block_Rejects()
    {
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, "dirty.md", "x", policy: "block",
                dirty: _ => Task.FromResult<System.Text.Json.Nodes.JsonObject?>(new System.Text.Json.Nodes.JsonObject
                {
                    ["dirty"] = new System.Text.Json.Nodes.JsonArray(Path.Combine(_root, "dirty.md")),
                }))));
        Assert.Equal(ErrorCodes.DirtyFileConflict, err.Code);
        Assert.Contains("pending Primary Keep/Undo edits: dirty.md", err.Message);
    }

    [Fact]
    public async Task DirtyPolicy_Confirm_NoClient_Rejects()
    {
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, "dirty.md", "x", policy: "confirm",
                dirty: _ => Task.FromResult<System.Text.Json.Nodes.JsonObject?>(new System.Text.Json.Nodes.JsonObject
                {
                    ["dirty"] = new System.Text.Json.Nodes.JsonArray(Path.Combine(_root, "dirty.md")),
                }),
                confirm: _ => Task.FromResult(true),
                hasClient: false))); // 无 SSE 客户端 → 视为拒绝
        Assert.Equal(ErrorCodes.DirtyFileConflict, err.Code);
        Assert.Contains("User blocked worker write on dirty Primary path", err.Message);
    }

    [Fact]
    public async Task DirtyPolicy_Confirm_Approved_Writes()
    {
        var confirmCalls = 0;
        var abs = await WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, "dirty.md", "approved", policy: "confirm",
            dirty: _ => Task.FromResult<System.Text.Json.Nodes.JsonObject?>(new System.Text.Json.Nodes.JsonObject
            {
                ["dirty"] = new System.Text.Json.Nodes.JsonArray(Path.Combine(_root, "DIRTY.md")), // 大小写不同也能归一命中
            }),
            confirm: _ => { confirmCalls++; return Task.FromResult(true); },
            hasClient: true));
        Assert.Equal(1, confirmCalls);
        Assert.Equal("approved", File.ReadAllText(abs));
    }

    [Fact]
    public async Task DirtyPolicy_BridgeUnavailable_TreatedAsClean()
    {
        var abs = await WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, "ok.md", "data", policy: "block",
            dirty: _ => Task.FromResult<System.Text.Json.Nodes.JsonObject?>(null)));
        Assert.Equal("data", File.ReadAllText(abs));
    }

    [Fact]
    public async Task StaleWrite_BaselineDiverged_RejectedAndBaselineReset()
    {
        var rel = "code/app.cs";
        var abs = Path.Combine(_root, "code", "app.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        // agent 读到的基线 v0
        await File.WriteAllTextAsync(abs, "v0");
        _store.Set(abs, "v0");
        // 外部把磁盘改成 v1（agent 视图之外）
        await File.WriteAllTextAsync(abs, "v1");

        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, rel, "v2 from agent")));
        Assert.Equal(ErrorCodes.StaleWrite, err.Code);
        // 拒绝信息附当前行号开头
        Assert.Contains("[stale-write]", err.Message);
        Assert.Contains("1: v1", err.Message);
        // 基线重设为磁盘当前（防重试死循环）→ 重读后原样写入放行
        var abs2 = await WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, rel, "v1"));
        Assert.Equal("v1", File.ReadAllText(abs2));
    }

    [Fact]
    public async Task WriteFailed_DirectoryConflict()
    {
        // 目标路径被同名目录占用 → WRITE_FAILED
        Directory.CreateDirectory(Path.Combine(_root, "occupied"));
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, "occupied", "x")));
        Assert.Equal(ErrorCodes.WriteFailed, err.Code);
    }

    [Fact]
    public async Task Success_CreatesParentDirsAndVerifies()
    {
        var written = new List<string>();
        var abs = await WritePipeline.WriteAsync(new WritePipelineRequest
        {
            WorkspaceId = "ws",
            Duty = WorkerDutyId.Developer,
            WorkspaceRoots = [_root],
            Cwd = _root,
            FilePath = @"deep\nested\dir\out.txt",
            Content = "payload",
            SnapshotStore = _store,
            DirtyFilePolicy = "off",
            OnWritten = written.Add,
        });
        Assert.Equal(Path.Combine(_root, "deep", "nested", "dir", "out.txt"), abs);
        Assert.Equal("payload", File.ReadAllText(abs));
        Assert.Equal([abs], written);
        // 写后播种快照
        Assert.Equal("payload", _store.Get(abs));
    }

    [Fact]
    public async Task PreserveEol_ConformsIncomingToCurrentFile()
    {
        var rel = "crlf.md";
        var abs = Path.Combine(_root, rel);
        await File.WriteAllTextAsync(abs, "line1\r\nline2\r\n");
        _store.Set(abs, "line1\r\nline2\r\n");

        // agent 以 LF 全量重写 → 写前规整到 CRLF
        var result = await WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, rel, "line1\nline2-edit\n"));
        var raw = await File.ReadAllBytesAsync(abs);
        var text = System.Text.Encoding.UTF8.GetString(raw);
        Assert.Contains("line1\r\nline2-edit\r\n", text);
        Assert.False(text.Contains("line2-edit\n") && !text.Contains("line2-edit\r\n"));

        // BOM 保留：现有文件带 BOM → 新内容也带 BOM
        var bomRel = "bom.md";
        var bomAbs = Path.Combine(_root, bomRel);
        await File.WriteAllBytesAsync(bomAbs, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes("hello\r\n")).ToArray());
        _store.Set(bomAbs, "\uFEFFhello\r\n");
        await WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, bomRel, "hello2\n"));
        var bomRaw = await File.ReadAllBytesAsync(bomAbs);
        Assert.Equal(0xEF, bomRaw[0]);
        Assert.Equal(0xBB, bomRaw[1]);
        Assert.Equal(0xBF, bomRaw[2]);
    }

    [Fact]
    public async Task PreserveEncoding_Gb18030FileStaysGb18030()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var gb = System.Text.Encoding.GetEncoding(54936,
            System.Text.EncoderFallback.ExceptionFallback, System.Text.DecoderFallback.ExceptionFallback);
        var rel = "gbk.md";
        var abs = Path.Combine(_root, rel);
        var original = gb.GetBytes("第一行\r\n第二行\r\n");
        await File.WriteAllBytesAsync(abs, original);
        _store.Set(abs, ChatACP.WorkerServer.Core.Text.TextCodec.Decode(original).Text);

        // agent 以 LF 提交全量内容 → 写回仍是 GB18030 + CRLF，而不是整份改成 UTF-8。
        await WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, rel, "第一行\n第二行（改）\n"));
        var raw = await File.ReadAllBytesAsync(abs);
        var text = gb.GetString(raw);
        Assert.Contains("第二行（改）", text);
        Assert.Contains("\r\n", text);
        Assert.Contains('\uFFFD', System.Text.Encoding.UTF8.GetString(raw));
    }

    [Fact]
    public void DirtyCompareKey_RelativeWhenUnderRoot()
    {
        var key = WritePipeline.DirtyCompareKey(Path.Combine(_root, "src", "A.cs"), _root);
        Assert.Equal("src/a.cs", key);
        var absKey = WritePipeline.DirtyCompareKey(@"C:\other\B.cs", _root);
        Assert.Equal("c:/other/b.cs", absKey);
    }

    [Fact]
    public async Task AtomicWrite_Failure_Keeps_Old_Content_And_Cleans_Temp()
    {
        var rel = "atomic.txt";
        var abs = Path.Combine(_root, rel);
        await File.WriteAllTextAsync(abs, "old");
        _store.Set(abs, "old");
        try
        {
            ChatACP.WorkerServer.Core.Fs.AtomicFile.BeforeMoveAttemptForTest =
                _ => throw new IOException("injected move failure");
            var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
                WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, rel, "new")));
            Assert.Equal(ErrorCodes.WriteFailed, err.Code);
            Assert.Contains("injected", err.Message);
        }
        finally
        {
            ChatACP.WorkerServer.Core.Fs.AtomicFile.BeforeMoveAttemptForTest = null;
        }
        Assert.Equal("old", File.ReadAllText(abs));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
    }

    [Fact]
    public async Task Readback_Mismatch_Throws_WriteVerifyFailed()
    {
        var rel = "tampered.txt";
        try
        {
            // 换名成功后模拟非协作写入者把目标改坏：回读校验必须失败。
            ChatACP.WorkerServer.Core.Fs.AtomicFile.AfterWriteForTest = path => File.WriteAllText(path, "tampered");
            var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
                WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, rel, "expected")));
            Assert.Equal(ErrorCodes.WriteVerifyFailed, err.Code);
        }
        finally
        {
            ChatACP.WorkerServer.Core.Fs.AtomicFile.AfterWriteForTest = null;
        }
    }

    [Fact]
    public async Task LargeFile_Uses_Hash_Verify_Path_And_Writes_Intact()
    {
        var rel = "large.txt";
        var content = new string('a', 8 * 1024 * 1024 + 1024);
        var abs = await WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, rel, content));
        Assert.Equal(content.Length, new FileInfo(abs).Length);
        Assert.Equal(content, File.ReadAllText(abs));
        Assert.Equal(content, _store.Get(abs));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
    }

    [Fact]
    public async Task LargeFile_Encoding_Detection_Uses_Sampled_HeadAndTail()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var gb = System.Text.Encoding.GetEncoding(54936,
            System.Text.EncoderFallback.ExceptionFallback, System.Text.DecoderFallback.ExceptionFallback);
        var rel = "large-gbk.txt";
        var abs = Path.Combine(_root, rel);
        var head = gb.GetBytes("第一行中文内容\r\n");
        var pad = Enumerable.Repeat((byte)'x', 200_000).ToArray();
        var original = head.Concat(pad).Concat(head).ToArray();
        await File.WriteAllBytesAsync(abs, original);
        _store.Set(abs, ChatACP.WorkerServer.Core.Text.TextCodec.Decode(original).Text);

        var content = "新内容中文\r\n" + new string('y', 4096) + "\r\n";
        await WritePipeline.WriteAsync(Req(WorkerDutyId.Developer, rel, content.Replace("\r\n", "\n")));
        var raw = await File.ReadAllBytesAsync(abs);
        var text = gb.GetString(raw);
        Assert.Contains("新内容中文", text);
        Assert.Contains("\r\n", text);
        Assert.Contains('\uFFFD', System.Text.Encoding.UTF8.GetString(raw));
    }

    [Fact]
    public void ReadTextFile_HasNoWorkspaceGate_KnownGapPinned()
    {
        // B4-6：读路径只做 ResolveAbsolute、不做工作区边界的现状钉住（不是期望行为，缺口留待后续）。
        var outsideDir = Path.Combine(Path.GetTempPath(), "chatacp-wp-outside", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        var outside = Path.Combine(outsideDir, "outside.txt");
        File.WriteAllText(outside, "outside");
        try
        {
            var gate = WorkerDuty.AssertWorkerWriteInWorkspace(outside, [_root]);
            Assert.False(gate.Ok);
            Assert.Equal(ErrorCodes.WriteOutsideWorkspace, gate.Code);
            Assert.Equal("outside", WritePipeline.ReadTextFile(_root, outside));
            Assert.False(WorkspacePolicy.TryResolveInWorkspace(_root, outside, allowAbsolute: true,
                requireExists: false, out _, out _));
        }
        finally
        {
            try { File.Delete(outside); } catch { /* ignore */ }
            try { Directory.Delete(outsideDir, recursive: true); } catch { /* ignore */ }
        }
    }
}
