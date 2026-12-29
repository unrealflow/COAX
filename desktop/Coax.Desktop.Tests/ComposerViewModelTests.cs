using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>ComposerViewModel 的输入 / 模型下拉 / 图片队列 / 评论合成（plan §2.3 第 3 步）。</summary>
public sealed class ComposerViewModelTests
{
    private sealed class FakeHost : IComposerHost
    {
        public string Cwd { get; set; } = @"C:\ws";
        public bool IsBusy { get; set; }
        public bool IsApplyingState { get; set; }
        public SessionRuntime? ActiveSession { get; set; }
        public GrokSession? Session => ActiveSession?.Session;
        public ContextBudget.LiveUsageGate? LiveUsageGate => ActiveSession?.LiveUsageGate;
        public ObservableCollection<ImageAttachment> IdleImages { get; } = [];
        public IReadOnlyList<SessionRuntime> SessionRuntimes => [];
        public bool IsSuperSurface { get; set; }
        public bool SurfaceCommandsRunLocally { get; set; }
        public string? SuperModelName { get; set; }
        public List<string> SuperModelSelections { get; } = [];
        public List<string> ExecutedSurfaceCommands { get; } = [];
        public void ApplySuperModel(string displayName) => SuperModelSelections.Add(displayName);
        public bool TryExecuteSurfaceCommand(string name)
        {
            if (!SurfaceCommandsRunLocally) return false;
            ExecutedSurfaceCommands.Add(name);
            return true;
        }
        public List<string> TextChanges { get; } = [];
        public int CanSendNotifications { get; private set; }
        public string ModelText { get; private set; } = "";
        public void Post(Action action) => action();
        public void PostLoaded(Action action) => action();
        public void ShowToast(string text) { }
        public void AddLog(string text, string category) { }
        public void SetModelText(string value) => ModelText = value;
        public void OnComposerTextChanged(string value) => TextChanges.Add(value);
        public void NotifyCanSendChanged() => CanSendNotifications++;
    }

    /// <summary>临时文件可能仍被缩略图读取占用，重试几次再放弃。</summary>
    private static void DeleteWithRetry(string path)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static GrokModelInfo Model(string id, string? name = null) => new(
        id, name, null, null, null, false, null,
        Array.Empty<GrokReasoningEffort>(), Array.Empty<int>());

    [Fact]
    public void InputText_DrivesCanSendHasDraftAndDraftForwarding()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);

        composer.InputText = "  ";
        Assert.False(composer.CanSend);
        Assert.False(composer.HasDraft);
        Assert.Contains("  ", host.TextChanges);

        composer.InputText = "hello";
        Assert.True(composer.CanSend);
        Assert.True(composer.HasDraft);
        Assert.Equal("hello", host.TextChanges[^1]);
        Assert.True(host.CanSendNotifications >= 2);
    }

    [Fact]
    public void ReplaceModels_FillsOptionsAndSelectsFirstWhenSessionMissing()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);

        composer.ReplaceModels([Model("grok-4", "grok-4"), Model("grok-4-fast", "grok-4-fast")], null);

        Assert.Equal(["grok-4", "grok-4-fast"], composer.Models);
        Assert.Equal("grok-4", composer.SelectedModel);
        Assert.False(composer.HasReasoningEffort);

        composer.ClearModels();
        Assert.Empty(composer.Models);
        Assert.Empty(composer.ReasoningEfforts);
    }

    [Fact]
    public async Task Images_AttachThenRemove_TracksDerivedText()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        var path = Path.Combine(Path.GetTempPath(), "coax-composer-" + Guid.NewGuid().ToString("N") + ".png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="));
        try
        {
            await composer.AddImageAttachmentAsync(path);
            Assert.Single(composer.PendingImages);
            Assert.True(composer.HasPendingImages);
            Assert.Equal("1 image", composer.ImageCountText);
            Assert.True(composer.CanSend);

            composer.RemoveImageCommand.Execute(composer.PendingImages[0]);
            Assert.Empty(composer.PendingImages);
            Assert.False(composer.HasPendingImages);
            Assert.Equal("", composer.ImageCountText);
            Assert.False(composer.CanSend);
        }
        finally
        {
            DeleteWithRetry(path);
        }
    }

    [Fact]
    public async Task Image_Path_In_Input_Shows_A_ReadOnly_Preview()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        var path = Path.Combine(Path.GetTempPath(), "coax-preview-" + Guid.NewGuid().ToString("N") + ".png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="));
        try
        {
            var token = "@" + path.Replace('\\', '/');
            composer.InputText = "看看 " + token + " 这张";
            var preview = Assert.Single(composer.PathPreviews);
            Assert.Equal(path, preview.FilePath);
            Assert.True(composer.HasPathPreviews);
            // 发送语义不变：@路径 留在文本里，且没有进待发附件。
            Assert.Contains(token, composer.InputText);
            Assert.Empty(composer.PendingImages);

            // 同一路径作为附件排队时不再重复出预览 chip；移除附件后预览恢复。
            await composer.AddImageAttachmentAsync(path);
            Assert.Empty(composer.PathPreviews);
            composer.RemoveImageCommand.Execute(composer.PendingImages[0]);
            Assert.Single(composer.PathPreviews);

            composer.InputText = "没有图片";
            Assert.Empty(composer.PathPreviews);
            Assert.False(composer.HasPathPreviews);
        }
        finally
        {
            DeleteWithRetry(path);
        }
    }

    [Fact]
    public void InsertAtCaret_InsertsAtKnownCaretWithSeparators()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);

        composer.InputText = "看这里再看那里";
        composer.CaretIndex = 3;
        composer.InsertAtCaret("@src/a.cs");

        Assert.Equal("看这里 @src/a.cs 再看那里", composer.InputText);
        // 插入后光标停在新插入段之后，连续插入不会互相叠在一起。
        Assert.Equal("看这里 @src/a.cs".Length, composer.CaretIndex);
    }

    [Fact]
    public void InsertAtCaret_UnknownCaretAppendsAtEnd()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);

        composer.InputText = "已有草稿";
        composer.CaretIndex = -1;
        composer.InsertAtCaret("@src/b.cs");

        Assert.Equal("已有草稿 @src/b.cs", composer.InputText);
    }

    [Fact]
    public void InsertAtCaret_EmptyDraftHasNoLeadingSpace()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);

        composer.CaretIndex = 0;
        composer.InsertAtCaret("@src/c.cs");
        Assert.Equal("@src/c.cs", composer.InputText);
    }

    [Fact]
    public void AppendDraftBlock_KeepsExistingDraftAndSeparatesParagraphs()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);

        composer.AppendDraftBlock("第一段");
        Assert.Equal("第一段", composer.InputText);

        composer.AppendDraftBlock("第二段");
        Assert.Equal("第一段\n\n第二段", composer.InputText);
    }

    [Fact]
    public void InsertMention_UsesCaretAndTrimsTrailingSpace()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);

        composer.InputText = "改一下";
        composer.CaretIndex = 0;
        composer.InsertMention(Path.Combine(host.Cwd, "src", "a.cs"));

        Assert.StartsWith("@src/a.cs ", composer.InputText);
        Assert.Contains("改一下", composer.InputText);
    }

    [Fact]
    public void ComposeAnnotationsForSend_GroupsAcrossFilesAndAppendsToDraft()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);

        var linesA = Enumerable.Range(0, 12).Select(i => new DiffLine("add", i == 2 ? "+alpha" : "+line" + i)).ToList();
        var linesB = Enumerable.Range(0, 12).Select(i => new DiffLine("add", i == 8 ? "+beta" : "+line" + i)).ToList();
        var one = composer.CaptureAnnotation(@"C:\ws\src\a.cs", linesA, 3, 3, "这里要判空");
        var two = composer.CaptureAnnotation(@"C:\ws\src\b.cs", linesB, 9, 11, "命名不一致");
        Assert.NotNull(one);
        Assert.NotNull(two);

        composer.InputText = "先看下 diff";
        Assert.True(composer.ComposeAnnotationsForSend());

        Assert.Contains("请处理以下 diff 行内评论（涉及 2 个文件）", composer.InputText);
        Assert.Contains("@src/a.cs", composer.InputText);
        Assert.Contains("@src/b.cs", composer.InputText);
        Assert.Contains("Line 3：这里要判空", composer.InputText);
        Assert.StartsWith("先看下 diff\n\n请处理", composer.InputText);
    }

    [Fact]
    public void CaptureAnnotation_ReusesSameRange()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        var line = new DiffLine("add", "+alpha");

        var first = composer.CaptureAnnotation(@"C:\ws\a.cs", [line], 2, 4, "旧");
        var second = composer.CaptureAnnotation(@"C:\ws\a.cs", [line], 2, 4, "新");

        Assert.Same(first, second);
        Assert.Equal("新", second!.Body);
        Assert.Single(composer.Annotations.Items);
    }

    [Fact]
    public void MarkAnnotationsSent_FlipsState()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        composer.CaptureAnnotation(@"C:\ws\a.cs", [new DiffLine("add", "+alpha")], 1, 1, "x");

        composer.MarkAnnotationsSent();
        Assert.All(composer.Annotations.Items, a => Assert.Equal(DiffAnnotationState.Sent, a.State));
    }

    private static CommandItem AgentCommand(string name, string description) =>
        new(name, description, "agent");

    [Fact]
    public void SlashCommands_ShowAgentCommandsAndFilterByNameOrDescription()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands([
            AgentCommand("compact", "Compact the session history"),
            AgentCommand("/review", "Review recent changes"),
            AgentCommand("plan", "Show the current plan"),
        ]);

        composer.InputText = "/";
        Assert.True(composer.SlashOpen);
        Assert.Equal(["/compact", "/review", "/plan"], composer.SlashHits.Select(h => h.DisplayName));
        Assert.True(composer.SlashHits[0].IsSelected);
        Assert.Equal(0, composer.SlashIndex);

        composer.InputText = "/view";
        Assert.Single(composer.SlashHits);
        Assert.Equal("review", composer.SlashHits[0].Name);

        composer.InputText = "/hist";
        Assert.Single(composer.SlashHits);
        Assert.Equal("compact", composer.SlashHits[0].Name);

        composer.InputText = "/zzz";
        Assert.False(composer.SlashOpen);
        Assert.Empty(composer.SlashHits);
        Assert.False(composer.CommitSlashSelection());

        composer.InputText = "hello /compact";
        Assert.False(composer.SlashOpen);

        composer.InputText = "/compact\nnext";
        Assert.False(composer.SlashOpen);

        composer.InputText = "/";
        composer.SetAgentCommands([]);
        Assert.False(composer.SlashOpen);
        Assert.Empty(composer.SlashHits);
    }

    [Fact]
    public void SlashCommands_StayClosedWhileBusy()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands([AgentCommand("compact", "Compact")]);
        host.IsBusy = true;
        composer.InputText = "/";
        Assert.False(composer.SlashOpen);
        Assert.Empty(composer.SlashHits);

        host.IsBusy = false;
        composer.RefreshSlashCommands();
        Assert.True(composer.SlashOpen);
        Assert.Single(composer.SlashHits);
    }

    [Fact]
    public void SlashCommands_ArrowSelectionClampsAndEnterAppliesSlashedName()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands([
            AgentCommand("compact", "Compact the session history"),
            AgentCommand("review", "Review recent changes"),
            AgentCommand("plan", "Show the current plan"),
        ]);
        composer.InputText = "/";

        composer.MoveSlashSelection(-1);
        Assert.Equal(0, composer.SlashIndex);
        composer.MoveSlashSelection(1);
        composer.MoveSlashSelection(1);
        composer.MoveSlashSelection(1);
        Assert.Equal(2, composer.SlashIndex);
        composer.MoveSlashSelection(-5);
        Assert.Equal(0, composer.SlashIndex);

        composer.InputText = "/pla";
        Assert.Single(composer.SlashHits);
        composer.MoveSlashSelection(1);
        Assert.Equal(0, composer.SlashIndex);
        Assert.True(composer.CommitSlashSelection());

        Assert.Equal("/plan ", composer.InputText);
        Assert.False(composer.SlashOpen);
        Assert.Empty(composer.SlashHits);
    }

    [Fact]
    public void SlashCommands_CapAtTwentyAndEscapeCloses()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands(Enumerable.Range(0, 25)
            .Select(i => AgentCommand("cmd" + i, "desc" + i)).ToList());
        composer.InputText = "/";
        Assert.Equal(20, composer.SlashHits.Count);
        composer.CloseSlash();
        Assert.False(composer.SlashOpen);
        Assert.Equal(-1, composer.SlashIndex);
        Assert.False(composer.CommitSlashSelection());
    }

    [Fact]
    public void SlashCommands_ApplySlashNameNormalizesLeadingSlashAndDoesNotReopen()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands([AgentCommand("compact", "Compact")]);
        composer.InputText = "/comp";
        composer.ApplySlashName("/compact");
        Assert.Equal("/compact ", composer.InputText);
        Assert.False(composer.SlashOpen);
        Assert.Empty(composer.SlashHits);
    }

    [Fact]
    public void SlashCommands_LocalSurfaceExecutesSelectionAndLeavesTextForHostCleanup()
    {
        var host = new FakeHost { SurfaceCommandsRunLocally = true };
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands([
            AgentCommand("compact", "Compact the context now"),
            AgentCommand("new", "Start a new conversation"),
        ]);

        composer.InputText = "/comp";
        Assert.Single(composer.SlashHits);
        Assert.True(composer.CommitSlashSelection());

        Assert.Equal(["compact"], host.ExecutedSurfaceCommands);
        // 命令由本机执行：不插入 "/compact "，输入框原文交给宿主判断是否清空。
        Assert.Equal("/comp", composer.InputText);
        Assert.False(composer.SlashOpen);
        Assert.Empty(composer.SlashHits);
    }

    [Fact]
    public void SlashCommands_AgentSurfaceStillInsertsTextAndNeverExecutes()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands([AgentCommand("compact", "Compact")]);
        composer.InputText = "/comp";
        Assert.True(composer.CommitSlashSelection());
        Assert.Empty(host.ExecutedSurfaceCommands);
        Assert.Equal("/compact ", composer.InputText);
    }

    [Fact]
    public void SlashCommands_LocalSurfaceKeepsPanelOpenWhileBusy()
    {
        var host = new FakeHost { IsBusy = true };
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands([AgentCommand("compact", "Compact"), AgentCommand("stop", "Stop the turn")]);
        composer.InputText = "/";
        Assert.Empty(composer.SlashHits);

        host.SurfaceCommandsRunLocally = true;
        composer.RefreshSlashCommands();
        Assert.Equal(["/compact", "/stop"], composer.SlashHits.Select(h => h.DisplayName));
    }

    [Fact]
    public void SlashCommands_RankNameMatchesAboveDescriptionMatches()
    {
        var host = new FakeHost();
        var composer = new ComposerViewModel(host);
        composer.SetAgentCommands([
            AgentCommand("new", "Start a new conversation"),
            AgentCommand("compact", "Compact the context"),
            AgentCommand("help", "List commands"),
        ]);

        composer.InputText = "/c";
        Assert.Equal(["/compact", "/new", "/help"], composer.SlashHits.Select(h => h.DisplayName));
        Assert.True(composer.SlashHits[0].IsSelected);
    }
}
