#if COAX_PROBE
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// Diff 覆盖层「Open in Files」取证（<c>COAX_PROBE_DIFF_FILES=1</c>）。
/// 两条进入 Diff 的入口（会话流写文件卡片 / 源代码管理行）都要露出该按钮；
/// 点击后右栏落在 Files 页签、文件树选中该文件、查看器打开正文；文件已删除时按钮置灰并给原因。
/// </summary>
public partial class MainWindow
{
    /// <summary>覆盖层标题栏按钮的一次快照（只在 UI 线程取值）。</summary>
    private sealed record DiffFilesButton(
        bool Found, bool Visible, bool EffectiveEnabled, bool CanExecute, string Hint,
        System.Windows.Input.ICommand? Command, object? Parameter);

    private DiffFilesButton SnapshotDiffFilesButton(MainWindowViewModel vm)
    {
        var button = this.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Content as string == "Open in Files");
        // 按钮的可用性由 Command.CanExecute 汇总到 IsEffectivelyEnabled（IsEnabled 只是本地属性）。
        return new DiffFilesButton(button is not null, button?.IsEffectivelyVisible == true,
            button?.IsEffectivelyEnabled == true, vm.OpenDiffInFilesCommand.CanExecute(null),
            vm.DiffOpenInFilesHint, button?.Command, button?.CommandParameter);
    }

    private async Task RunDiffFilesProbeAsync(string dir)
    {
        var lines = new List<string>();
        void Assert(string stage, bool ok, string detail) => lines.Add($"{stage} ok={ok} {detail}");
        // Opened 事件早于视图模型挂上：等 DataContext 就位再取证。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Assert("diffFiles.vm", false, "vm=<null>");
            WriteProbe(dir, "72-diff-files.probe.txt", lines);
            return;
        }

        // 夹具放进工作区（文件树要能定位到它），跑完删除。
        var cwd = await Dispatcher.UIThread.InvokeAsync(() => vm.Cwd);
        var fixtureDir = Path.Combine(cwd, "artifacts", "probe",
            "diff-files-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(fixtureDir);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.CloseOverlaysCommand.Execute(null));

            // ── A. 会话流写文件卡片：ShowDiffCommand → 按钮可用 → 点击落到 Files 页签 ──
            var fileA = Path.Combine(fixtureDir, "diff-files-open.txt");
            await File.WriteAllTextAsync(fileA, "# 新内容\n- 第二行\n- 第三行\n");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var evt = new GrokFileWriteEvent(fileA, "# 旧内容\n- 第二行\n- 第三行\n",
                    "# 新内容\n- 第二行\n- 第三行\n", DateTimeOffset.UtcNow);
                vm.SeedChangeForEvidence(evt);
                vm.ShowDiffCommand.Execute(vm.SelectedDiffFile);
            });
            var openedA = await WaitUntilAsync(() => vm.DiffOpen && vm.SelectedDiffFile?.Path == fileA, 8000);
            await Task.Delay(350); // 覆盖层按需装载：等标题栏按钮进可视树
            var buttonA = await Dispatcher.UIThread.InvokeAsync(() => SnapshotDiffFilesButton(vm));
            Assert("diffFiles.writeCard.openButton",
                openedA && buttonA is { Found: true, Visible: true, EffectiveEnabled: true, CanExecute: true },
                $"opened={openedA} found={buttonA.Found} visible={buttonA.Visible} " +
                $"enabled={buttonA.EffectiveEnabled} canExecute={buttonA.CanExecute} hint='{buttonA.Hint}'");
            await ShotAsync(dir, "72a-diff-files-card");

            // DiffViewToggle 回归：整篇 ↔ 只看改动来回切一次，内容与按钮文案都回来。
            var toggle = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var before = $"{vm.DiffViewToggleText}|full={vm.HasDiffFullRows}|hunks={vm.ShowDiffHunks}";
                vm.ToggleDiffFullFileCommand.Execute(null);
                var only = $"{vm.DiffViewToggleText}|full={vm.HasDiffFullRows}|hunks={vm.ShowDiffHunks}";
                var onlyCount = vm.DiffHunks.Count;
                vm.ToggleDiffFullFileCommand.Execute(null);
                var back = $"{vm.DiffViewToggleText}|full={vm.HasDiffFullRows}|rows={vm.DiffFullRows.Count}";
                return $"before=[{before}] only=[{only}] onlyHunks={onlyCount} back=[{back}]";
            });
            Assert("diffFiles.writeCard.toggle",
                toggle.Contains("before=[Changes only|full=True|hunks=False]")
                && toggle.Contains("only=[Full file|full=False|hunks=True]")
                && toggle.Contains("back=[Changes only|full=True|rows="),
                toggle);

            if (buttonA.Command is { } command)
            {
                await Dispatcher.UIThread.InvokeAsync(() => command.Execute(buttonA.Parameter));
            }
            var landedA = await WaitUntilAsync(() => !vm.DiffOpen && vm.DetailsTab == 1
                && string.Equals(vm.FileViewer.ActiveTab?.Path, fileA, StringComparison.OrdinalIgnoreCase), 8000);
            await WaitUntilAsync(() => string.Equals(vm.FileTree.SelectedNode?.FullPath, fileA,
                StringComparison.OrdinalIgnoreCase), 5000);
            var stateA = await Dispatcher.UIThread.InvokeAsync(() =>
                $"diffOpen={vm.DiffOpen} detailsOpen={vm.DetailsOpen} tab={vm.DetailsTab} " +
                $"viewer={vm.FileViewer.ActiveTab?.Path ?? "-"} lines={vm.FileViewer.Lines.Count} " +
                $"treeSelected={vm.FileTree.SelectedNode?.FullPath ?? "-"}");
            Assert("diffFiles.writeCard.landing",
                buttonA.Command is not null && landedA &&

                await Dispatcher.UIThread.InvokeAsync(() => vm.DetailsOpen && vm.FileViewer.Lines.Count > 0
                    && string.Equals(vm.FileTree.SelectedNode?.FullPath, fileA,
                        StringComparison.OrdinalIgnoreCase)),
                $"executed={buttonA.Command is not null} {stateA}");
            await ShotAsync(dir, "72b-diff-files-card-landed");

            // ── B. 文件已删除：按钮置灰 + 原因文案；命令被直接触发也只给提示，不开文件 ──
            var fileB = Path.Combine(fixtureDir, "diff-files-gone.txt");
            await File.WriteAllTextAsync(fileB, "# 会被删掉\n");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var evt = new GrokFileWriteEvent(fileB, "# 写前\n", "# 会被删掉\n", DateTimeOffset.UtcNow);
                vm.SeedChangeForEvidence(evt);
            });
            File.Delete(fileB);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ShowDiffCommand.Execute(vm.SelectedDiffFile));
            await WaitUntilAsync(() => vm.DiffOpen && vm.SelectedDiffFile?.Path == fileB, 8000);
            await Task.Delay(350);
            var buttonB = await Dispatcher.UIThread.InvokeAsync(() => SnapshotDiffFilesButton(vm));
            Assert("diffFiles.deleted.disabled",
                buttonB is { Found: true, Visible: true, EffectiveEnabled: false, CanExecute: false }
                && buttonB.Hint.Contains("no longer exists"),
                $"found={buttonB.Found} visible={buttonB.Visible} enabled={buttonB.EffectiveEnabled} " +
                $"canExecute={buttonB.CanExecute} hint='{buttonB.Hint}'");
            await ShotAsync(dir, "72c-diff-files-deleted");

            var toastBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.Toasts.Count);
            try
            {
                // 命令面板 / 快捷键能绕过置灰：这条路径也必须给可见提示，不能静默。
                await Dispatcher.UIThread.InvokeAsync(() => vm.OpenDiffInFilesCommand.Execute(null));
            }
            catch (Exception)
            {
                // Execute 被 CanExecute 拦住同样算拒绝；结论看下面的状态。
            }
            await Task.Delay(250);
            var (stillOpen, toastText) = await Dispatcher.UIThread.InvokeAsync(() =>
                (vm.DiffOpen, vm.Toasts.Count > toastBefore ? vm.Toasts.LastOrDefault()?.Text ?? "" : ""));
            Assert("diffFiles.deleted.toast", stillOpen && toastText.Contains("no longer exists"),
                $"diffOpen={stillOpen} toast='{toastText}'");

            // ── C. 源代码管理行：OpenDiffCommand 打开的同一条 diff 也要露出该按钮并可落位 ──
            await Dispatcher.UIThread.InvokeAsync(() => vm.CloseOverlaysCommand.Execute(null));
            var fileC = Path.Combine(fixtureDir, "diff-files-scm.txt");
            await File.WriteAllTextAsync(fileC, "# SCM 行\n");
            // 合成一条 SCM 行（无 git 路径）：走与真实行相同的 DiffRequested 链路，diff 内容退到说明文案。
            var scmEntry = ChangeEntry.Pending(fileC, " M", Path.GetDirectoryName(fileC) ?? "", "");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.SourceControl.Changes.Insert(0, scmEntry);
                vm.SourceControl.OpenDiffCommand.Execute(scmEntry);
            });
            var openedC = await WaitUntilAsync(() => vm.DiffOpen
                && ReferenceEquals(vm.SelectedDiffFile, scmEntry), 8000);
            await Task.Delay(350);
            var buttonC = await Dispatcher.UIThread.InvokeAsync(() => SnapshotDiffFilesButton(vm));
            var pathC = await Dispatcher.UIThread.InvokeAsync(() => vm.SelectedDiffFile?.Path ?? "-");
            Assert("diffFiles.scm.openButton",
                openedC && buttonC is { Found: true, Visible: true, EffectiveEnabled: true, CanExecute: true },
                $"opened={openedC} found={buttonC.Found} visible={buttonC.Visible} " +
                $"enabled={buttonC.EffectiveEnabled} canExecute={buttonC.CanExecute} path={pathC}");
            await ShotAsync(dir, "72d-diff-files-scm");

            await Dispatcher.UIThread.InvokeAsync(() => vm.OpenDiffInFilesCommand.Execute(null));
            var landedC = await WaitUntilAsync(() => !vm.DiffOpen && vm.DetailsTab == 1
                && string.Equals(vm.FileViewer.ActiveTab?.Path, fileC, StringComparison.OrdinalIgnoreCase), 8000);
            await WaitUntilAsync(() => string.Equals(vm.FileTree.SelectedNode?.FullPath, fileC,
                StringComparison.OrdinalIgnoreCase), 5000);
            var stateC = await Dispatcher.UIThread.InvokeAsync(() =>
                $"diffOpen={vm.DiffOpen} tab={vm.DetailsTab} viewer={vm.FileViewer.ActiveTab?.Path ?? "-"} " +
                $"treeSelected={vm.FileTree.SelectedNode?.FullPath ?? "-"}");
            Assert("diffFiles.scm.landing", landedC &&
                await Dispatcher.UIThread.InvokeAsync(() => string.Equals(vm.FileTree.SelectedNode?.FullPath,
                    fileC, StringComparison.OrdinalIgnoreCase)), stateC);
            await ShotAsync(dir, "72e-diff-files-scm-landed");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.SourceControl.Changes.Remove(scmEntry);
                vm.CloseOverlaysCommand.Execute(null);
            });
        }
        catch (Exception ex)
        {
            lines.Add($"diffFiles.crash ok=False {ex.GetType().Name}: {ex.Message}");
            lines.Add(ex.StackTrace ?? "");
        }
        finally
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(fixtureDir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(fixtureDir, true);
            }
            catch (Exception)
            {
                // 夹具残留（查看器仍持有句柄）不影响结论。
            }
            WriteProbe(dir, "72-diff-files.probe.txt", lines);
        }
    }
}
#endif
