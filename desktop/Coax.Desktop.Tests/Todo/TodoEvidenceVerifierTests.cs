using System;
using System.IO;
using System.Threading.Tasks;
using Coax.Desktop.Services.Todo;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>
/// 完成判定的宿主侧复核（设计文档 §9 / §19 第 6 条）：机器检查项优先于自报，
/// 文件必须真存在且在本项开始后被改动，命令由宿主重跑。
/// </summary>
public sealed class TodoEvidenceVerifierTests : IDisposable
{
    private readonly string _dir;

    public TodoEvidenceVerifierTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "coax-todo-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { /* 临时目录被占用 */ }
    }

    private static TodoItem Item(params TodoCheck[] checks) => new()
    {
        Id = "todo-test0001",
        Title = "t",
        Body = "b",
        Checks = [.. checks],
        StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
    };

    [Fact]
    public async Task File_Evidence_Requires_Existing_File_Changed_After_Start()
    {
        var path = Path.Combine(_dir, "out.txt");
        await File.WriteAllTextAsync(path, "hello");
        var verifier = new TodoEvidenceVerifier(_dir);
        var result = await verifier.VerifyAsync(Item(), [new TodoEvidence
        {
            Kind = TodoEvidenceKind.File,
            Path = "out.txt",
            Contains = "hello",
        }]);
        Assert.True(result.Passed);
        Assert.False(result.WeakEvidence);
    }

    [Fact]
    public async Task Missing_File_Fails()
    {
        var verifier = new TodoEvidenceVerifier(_dir);
        var result = await verifier.VerifyAsync(Item(), [new TodoEvidence
        {
            Kind = TodoEvidenceKind.File,
            Path = "nope.txt",
        }]);
        Assert.False(result.Passed);
        Assert.Contains(result.Failures, f => f.Contains("nope.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stale_File_Fails()
    {
        var path = Path.Combine(_dir, "old.txt");
        await File.WriteAllTextAsync(path, "hello");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));
        var verifier = new TodoEvidenceVerifier(_dir);
        var result = await verifier.VerifyAsync(Item(), [new TodoEvidence
        {
            Kind = TodoEvidenceKind.File,
            Path = "old.txt",
        }]);
        Assert.False(result.Passed);
        Assert.Contains(result.Failures, f => f.Contains("mtime", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Checks_Take_Precedence_Over_No_Evidence()
    {
        var verifier = new TodoEvidenceVerifier(_dir);
        // 真命令：能在 Windows 与 *nix 上跑通的只有宿主自身的 shell；用 powershell/cmd 兼容写法反而脆弱。
        // 这里用 fileContains（不需要子进程），验证「Checks 全通过 → 没给 evidence 也算完成」。
        var path = Path.Combine(_dir, "readme.md");
        await File.WriteAllTextAsync(path, "# 部署\nnpm run build");
        var result = await verifier.VerifyAsync(Item(new TodoCheck
        {
            Kind = TodoCheckKind.FileContains,
            Path = "readme.md",
            Pattern = "npm run build",
            Expect = TodoExpectation.Present,
        }), []);
        Assert.True(result.Passed);
        Assert.False(result.WeakEvidence);
    }

    [Fact]
    public async Task Failed_Check_Beats_Agent_Evidence()
    {
        var path = Path.Combine(_dir, "readme.md");
        await File.WriteAllTextAsync(path, "# 部署");
        var changed = Path.Combine(_dir, "out.txt");
        await File.WriteAllTextAsync(changed, "x");
        var verifier = new TodoEvidenceVerifier(_dir);
        var result = await verifier.VerifyAsync(Item(new TodoCheck
        {
            Kind = TodoCheckKind.FileContains,
            Path = "readme.md",
            Pattern = "npm run build",
            Expect = TodoExpectation.Present,
        }), [new TodoEvidence
        {
            Kind = TodoEvidenceKind.File,
            Path = "out.txt",
        }]);
        Assert.False(result.Passed);
        Assert.Contains(result.Checks, c => c.Kind == "check.fileContains" && !c.Ok);
    }

    [Fact]
    public async Task Note_Only_Is_Weak_Evidence()
    {
        var verifier = new TodoEvidenceVerifier(_dir);
        var result = await verifier.VerifyAsync(Item(), [new TodoEvidence
        {
            Kind = TodoEvidenceKind.Note,
            Text = "我觉得做完了",
        }]);
        Assert.True(result.Passed);
        Assert.True(result.WeakEvidence);
    }

    [Fact]
    public async Task Command_Rerun_Toggles_With_Config()
    {
        var path = Path.Combine(_dir, "cmd.txt");
        await File.WriteAllTextAsync(path, "ok");
        var command = "echo ok";
        var enabled = new TodoEvidenceVerifier(_dir, () => TodoSettings.Default with { AllowHostRerunCommands = true });
        var strong = await enabled.VerifyAsync(Item(), [new TodoEvidence
        {
            Kind = TodoEvidenceKind.Command,
            Command = command,
            ExpectExit = 0,
        }]);
        Assert.True(strong.Passed, string.Join(" | ", strong.Checks.Select(c => c.Kind + ":" + c.Ok + ":" + c.Detail))
            + " failures=" + string.Join(" | ", strong.Failures));
        Assert.False(strong.WeakEvidence);

        var disabled = new TodoEvidenceVerifier(_dir, () => TodoSettings.Default with { AllowHostRerunCommands = false });
        var weak = await disabled.VerifyAsync(Item(), [new TodoEvidence
        {
            Kind = TodoEvidenceKind.Command,
            Command = command,
            ExpectExit = 0,
        }]);
        Assert.True(weak.Passed);
        Assert.True(weak.WeakEvidence);
    }

    [Fact]
    public async Task Grep_Evidence_Scans_Workspace()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "a.txt"), "hello world");
        var verifier = new TodoEvidenceVerifier(_dir);
        var result = await verifier.VerifyAsync(Item(), [new TodoEvidence
        {
            Kind = TodoEvidenceKind.Grep,
            Pattern = "hello",
            Paths = ["."],
            Expect = TodoExpectation.Present,
        }]);
        Assert.True(result.Passed);
    }
}
