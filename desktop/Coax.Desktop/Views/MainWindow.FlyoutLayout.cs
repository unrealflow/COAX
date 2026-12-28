using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    /// <summary>
    /// 把覆盖层整带挂上 DataContext（模板由 XAML 的 OverlayHost 持有）。
    /// 幂等：首帧后的 Background 任务与 VM 晚到时各调一次都安全。
    /// </summary>
    private void InflateOverlays()
    {
        if (_vm is null) return;
        var clock = Stopwatch.StartNew();
        if (this.FindControl<ContentControl>("OverlayHost") is not { } host || ReferenceEquals(host.Content, _vm))
        {
            RecordSettingsOpenInflate(0, 0, clock.Elapsed.TotalMilliseconds);
            return;
        }
        // 这一拍要实例化整条覆盖层（命令面板 / 设置 / 历史 / 主题菜单）。它落在揭幕之后，
        // 单段耗时一旦长起来就是「刚能操作时卡一下」的来源，所以分段记进 trace。
        host.Content = _vm;
        var inflated = clock.Elapsed.TotalMilliseconds;
        // 浮层定位挂在它们自己的 IsVisible 上，实例化后才找得到这些控件。
        HookFlyouts();
        var hooked = clock.Elapsed.TotalMilliseconds;
        // G7：浮层里的按钮名延到本帧渲染之后补，首开不再同步扫整棵树。
        ScheduleAccessibilityNames();

        var total = clock.Elapsed.TotalMilliseconds;
        StartTrace.Mark($"overlays.loaded inflate={inflated:0.0} total={total:0.0}");
        RecordSettingsOpenInflate(inflated, hooked - inflated, total);
    }


    /// <summary>取证：到点把背景艺术层 / 模糊从运行时关掉，留一条前后可比的 trace。</summary>
    private void ScheduleRuntimeAb(string target, int atSec)
    {
        StartTrace.Mark($"ab.runtime.schedule target={target} at={atSec}");
        DispatcherTimer.RunOnce(() =>
        {
            BackdropGlass.SetRuntimeAb(target == "art", target == "blur");
            StartTrace.Mark($"ab.runtime target={target} at={atSec} " +
                            $"pwsp={MemoryGuard.PwspMb} private={MemoryGuard.PrivateMb} ws={MemoryGuard.WorkingSetMb}");
        }, TimeSpan.FromSeconds(atSec));
    }

    /// <summary>取证：到点最小化，4 s 后还原；最小化期间由系统回收工作集，MemoryGuard 只记录最小化标记。</summary>
    private void ScheduleMinimizeProbe(int atSec)
    {
        StartTrace.Mark($"memory.probe.minimize.schedule at={atSec}");
        DispatcherTimer.RunOnce(() =>
        {
            StartTrace.Mark($"memory.probe.minimize.before pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb} " +
                            $"private={MemoryGuard.PrivateMb}");
            WindowState = WindowState.Minimized;
            DispatcherTimer.RunOnce(() =>
            {
                StartTrace.Mark($"memory.probe.minimize.during pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb}");
                WindowState = WindowState.Normal;
                StartTrace.Mark($"memory.probe.restore pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb}");
            }, TimeSpan.FromSeconds(4));
        }, TimeSpan.FromSeconds(atSec));
    }

    /// <summary>
    /// 取证（<c>--mem-soak-images</c>）：把目录里的图片依次走共享缓存与查看器页签，
    /// 再快速滚动会话流（正文图片在解码完成前离屏）、最小化 / 还原，覆盖多图驻留与离屏解码。
    /// </summary>
    private async Task RunImageSoakAsync(string dir)
    {
        try
        {
            var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico" };
            var files = Directory.EnumerateFiles(dir)
                .Where(f => exts.Contains(Path.GetExtension(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(64)
                .ToList();
            StartTrace.Mark($"memory.soak.images.begin n={files.Count}");
            Avalonia.Media.Imaging.Bitmap? hero = null;
            for (var i = 0; i < files.Count; i++)
            {
                var path = files[i];
                // 正文缩略图路径：共享缓存按 16 MB / 10 条自行淘汰，租约在用时不淘汰。
                var (_, warm) = await ImageDecoder.AcquireSharedToWidthAsync(path, 960).ConfigureAwait(true);
                warm?.Dispose();
                // 查看器路径：新图换入时旧位图在 LoadFile 里释放。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.FileViewer.Open(path));
                await Task.Delay(120);
                if (i == 0)
                {
                    // 灯箱按住第一张：后续 63 张的淘汰必须绕开这份租约。
                    hero = new Avalonia.Media.Imaging.Bitmap(path);
                    ImageLightbox.Show(this, hero, path);
                }
                var cache = ImageDecoder.DescribeSharedCache();
                StartTrace.Mark($"memory.soak.images i={i + 1} entries={cache.Entries} " +
                                $"cacheMB={cache.Bytes / (1024 * 1024)}");
            }
            // 正文图片：把图片写成块级图片行注入会话流，再快速上下滚动。
            // 图片块会在解码完成前离开可视树、随后重新进入视口，覆盖两条路径。
            // 配合 COAX_IMAGE_DECODE_DELAY_MS 控制「解码先完成 / 后离屏」的竞态窗口。
            if (_vm is { } vm)
            {
                // 回放还在跑时先等它收尾，避免图片行混进回放窗口。
                for (var wait = 0; wait < 120 && vm.ActiveSessionRuntime?.Replaying == true; wait++)
                    await Task.Delay(100);
                // 每行两张图：块级图片各占一段，覆盖「多图行」的布局与分批解码。
                var imageRows = Enumerable.Range(0, 12)
                    .Select(idx =>
                    {
                        var first = files[idx * 2 % files.Count];
                        var second = files[(idx * 2 + 1) % files.Count];
                        return (TranscriptRow)new AssistantRow(
                            $"图片行 {idx + 1}\n\n![img{idx * 2 + 1}]({first})\n\n![img{idx * 2 + 2}]({second})");
                    })
                    .ToList();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var row in imageRows) vm.Rows.Add(row);
                });
                await Task.Delay(800);
            }
            var scroll = _scroll;
            StartTrace.Mark($"memory.soak.images.scroll.geom scroll={(scroll is null ? 0 : 1)} " +
                            $"extent={(scroll is null ? 0 : scroll.Extent.Height):0} " +
                            $"viewport={(scroll is null ? 0 : scroll.Viewport.Height):0}");
            if (scroll is not null && scroll.Extent.Height > scroll.Viewport.Height + 1)
            {
                var ownBefore = ImageDecoder.DescribeOwnership();
                var bottom = scroll.Extent.Height - scroll.Viewport.Height;
                var jump = Math.Max(200, scroll.Viewport.Height * 2);
                for (var k = 0; k < 40; k++)
                {
                    var band = k / 2;
                    var y = k % 2 == 0
                        ? Math.Min(bottom, jump * band)
                        : Math.Max(0, bottom - jump * band);
                    scroll.Offset = new Vector(0, y);
                    await Task.Delay(60);
                }
                var ownAfter = ImageDecoder.DescribeOwnership();
                StartTrace.Mark($"memory.soak.images.scroll decodes={ownAfter.Decodes - ownBefore.Decodes} " +
                                $"offscreen={ownAfter.OffscreenDecodes - ownBefore.OffscreenDecodes} " +
                                $"evictions={ownAfter.CacheEvictions - ownBefore.CacheEvictions} " +
                                $"deferred={ownAfter.EvictionBlocked - ownBefore.EvictionBlocked}");
            }

            // 灯箱按住 + 缓存驻留下的最小化 / 还原：位图租约跨窗口状态保持。
            if (hero is not null)
            {
                var beforeMin = ImageDecoder.DescribeOwnership();
                StartTrace.Mark($"memory.soak.images.minimize pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb} " +
                                $"lightbox={beforeMin.LightboxHolds} " +
                                $"cacheMB={ImageDecoder.DescribeSharedCache().Bytes / (1024 * 1024)}");
                WindowState = WindowState.Minimized;
                await Task.Delay(4000);
                WindowState = WindowState.Normal;
                await Task.Delay(600);
                var afterMin = ImageDecoder.DescribeOwnership();
                StartTrace.Mark($"memory.soak.images.restore pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb} " +
                                $"lightbox={afterMin.LightboxHolds} " +
                                $"cacheMB={ImageDecoder.DescribeSharedCache().Bytes / (1024 * 1024)}");
            }

            var own = ImageDecoder.DescribeOwnership();
            var cacheEnd = ImageDecoder.DescribeSharedCache();
            StartTrace.Mark($"memory.soak.images.end decodes={own.Decodes} offscreen={own.OffscreenDecodes} " +
                            $"evictions={own.CacheEvictions} deferred={own.EvictionBlocked} " +
                            $"lightbox={own.LightboxHolds} entries={cacheEnd.Entries} bytes={cacheEnd.Bytes}");
            ImageLightbox.CloseTop(this);
            StartTrace.Mark("memory.soak.images.release");
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"memory.soak.images.fail {ex.GetType().Name}");
        }
    }

    // 浮层是窗口里固定的四枚（模板作用域，`FindControl` 找不到时得整棵可视树扫一遍）：
    // 解出来的实例按名字缓存，切工作区只重新订阅，不再重复扫树（首刀 4.5 ms 的来处）。
    private readonly Dictionary<string, Border> _flyouts = new(StringComparer.Ordinal);

    private Border? Flyout(string name)
    {
        if (_flyouts.TryGetValue(name, out var cached) && cached.IsAttachedToVisualTree()) return cached;
        var found = FindNamed<Border>(name);
        if (found is null) _flyouts.Remove(name);
        else _flyouts[name] = found;
        return found;
    }

    private void HookFlyouts()
    {
        foreach (var name in new[]
                 {
                     "CreateWorkerPopover", "WorkerHeadMenu", "HistoryPopover", "ThemeMenuPopover",
                     "ContextUsagePopover", "LeaderSessionsPopover",
                 })
        {
            if (Flyout(name) is not { } flyout) continue;
            flyout.PropertyChanged -= OnFlyoutPropertyChanged;
            flyout.PropertyChanged += OnFlyoutPropertyChanged;
        }
        // 可见期间每次布局收尾都重新对位，见 `OnWindowLayoutUpdated`。
        LayoutUpdated -= OnWindowLayoutUpdated;
        LayoutUpdated += OnWindowLayoutUpdated;
        HookDetailsTabDrag();
    }

    private void OnFlyoutPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Visual.IsVisibleProperty || e.NewValue is not true) return;
        PlaceFlyouts();
    }

    /// <summary>
    /// 布局收尾时补一次对位。浮层变可见的那一帧，锚点所在的栏（工作台导航）还没落到真实位置：
    /// 实测只对一次位会让「新建 Worker」弹层停在 [4,132]（锚点那会儿还在 [8,~136]），
    /// 应在 [582,628]。布局结束后锚点坐标才可用，这里重算；`PlaceFlyout` 只在结果变化时赋值，
    /// 补一次即收敛（不会在「无限约束 ↔ 真实约束」之间反复失效度量）。
    /// </summary>
    private void OnWindowLayoutUpdated(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        _vm.NoteRealizedTranscriptRows(CountRealizedTranscriptRows());
        if (_vm.IsCreateWorkerOpen || _vm.IsWorkerMenuOpen || _vm.HistoryOpen || _vm.ThemeMenuOpen
            || _vm.LeaderPanelOpen)
            PlaceFlyouts();
        if (_vm.ContextPanelOpen) PlaceContextPanel();
        OnSettingsDeferredLayoutUpdated();
    }

    private TranscriptVirtualizingPanel? _transcriptPanel;

    /// <summary>主会话流实际实现渲染的行数（CacheLength=0：只有视口内的行带布局树）。</summary>
    private int CountRealizedTranscriptRows()
    {
        _transcriptPanel ??= TranscriptList?.GetVisualDescendants()
            .OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
        if (_transcriptPanel is not { } panel) return 0;
        var first = panel.FirstRealizedIndex;
        var last = panel.LastRealizedIndex;
        return first < 0 || last < first ? 0 : last - first + 1;
    }

    /// <summary>弹系统文件选择器，返回本地路径（非本地 provider 返回 null，VM 会提示）。</summary>
    private async Task<string?> PickAttachmentPathAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose attachment",
            AllowMultiple = false,
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickWorkspacePathAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose workspace folder",
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickThemeZipAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose theme pack (.zip)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Theme packs") { Patterns = ["*.zip"] },
            ],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickThemeFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose theme pack folder (with theme.json)",
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    /// <summary>
    /// 进程内切换工作区：把窗口视图换成该目录的运行时（同一窗口 / 同一进程）。
    /// 驻留工作区的会话 / 终端 / 后台回合继续运行，切走只换当前视图（见 <see cref="WorkspaceHost"/>）。
    /// 布局清单只保留全局一份，切回时列宽 / 页签 / 窗口 bounds 不变。
    /// </summary>
    private void OnWorkspaceOpenRequested(string path) => _ = OpenWorkspaceInProcessAsync(path, null);

    /// <summary>双击工作区行：切过去（必要时）再起一个新 agent。</summary>
    private async void OnAgentLaunchRequested(string path)
    {
        try
        {
            var vm = await OpenWorkspaceInProcessAsync(path, null).ConfigureAwait(true);
            vm?.StartNewAgent();
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("workspace.agent-launch", ex);
        }
    }

    /// <summary>
    /// 工作区行的双击：在该工作区起一个新 agent。手势挂在树本身而不是行内的 Button 上——
    /// Button 的类处理器会把 PointerPressed 标成 Handled，XAML 上的实例处理器收不到；
    /// 而单击切换工作区会重建整棵行模板，Avalonia 的手势识别按「同一个元素」判双击也会失配。
    /// 所以这里在隧道阶段用平台的 ClickCount 判双击；只认带 <c>workspace-row</c> 标记的主行，
    /// 行尾的「+」与右键菜单不参与。
    /// </summary>
    private void OnWorkspaceTreePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null || e.ClickCount < 2) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is not Visual source) return;
        var button = source as Button ?? source.FindAncestorOfType<Button>();
        if (button is null || button.Tag as string != "workspace-row") return;
        if (button.DataContext is not WorkspaceRow row) return;
        // 第二次按下不再走按钮自己的 Click：这次只负责起 agent。
        e.Handled = true;
        _vm.LaunchAgentCommand.Execute(row);
    }

    /// <summary>点开别的工作区的 agent：切过去再按 LocalId 激活同一个会话。</summary>
    private async void OnAgentOpenRequested(string path, string localId)
    {
        try
        {
            var vm = await OpenWorkspaceInProcessAsync(path, null).ConfigureAwait(true);
            vm?.ActivateAgent(localId);
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("workspace.agent-open", ex);
        }
    }

    /// <summary>关闭别的工作区的 agent：切过去再按 LocalId 关闭。</summary>
    private async void OnAgentCloseRequested(string path, string localId)
    {
        try
        {
            var vm = await OpenWorkspaceInProcessAsync(path, null).ConfigureAwait(true);
            if (vm is not null) await vm.CloseAgentAsync(localId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("workspace.agent-close", ex);
        }
    }

    /// <summary>跨工作区搜索命中：先切到目标工作区，再按 sessionId 载回该会话。</summary>
    private async void OnCrossWorkspaceSessionRequested(string workspacePath, string sessionId)
    {
        try
        {
            if (_vm is null) return;
            var full = WorkspaceLauncher.Normalize(workspacePath);
            if (full is null) return;
            if (string.Equals(full, _vm.Cwd, StringComparison.OrdinalIgnoreCase))
            {
                await _vm.OpenSessionByIdAsync(sessionId).ConfigureAwait(true);
                return;
            }
            _ = OpenWorkspaceInProcessAsync(full, null, sessionId);
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("workspace.cross-session", ex);
        }
    }

    private async Task<MainWindowViewModel?> OpenWorkspaceInProcessAsync(
        string path, string? openFile, string? sessionId = null)
    {
        if (_vm is null) return null;
        var full = WorkspaceLauncher.Normalize(path);
        if (full is null)
        {
            _vm.ReportWorkspaceProblem($"Workspace directory does not exist: {path}");
            return null;
        }
        if (string.Equals(full, _vm.Cwd, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(openFile)) OpenFile(openFile);
            if (!string.IsNullOrWhiteSpace(sessionId))
                await _vm.OpenSessionByIdAsync(sessionId).ConfigureAwait(true);
            return _vm;
        }

        // 布局按工作区记：切走前把当前工作区的右栏状态落盘。
        // 旧 VM 与它的会话 / 终端 / 后台回合继续运行，不在这里 Shutdown。
        StartTrace.Mark($"workspace.switch.begin {full}");
        // TraceSink 的时基是 TickCount64（本机 15.6 ms 一档），毫秒级结论要用 QPC 现算，
        // 因此每个阶段把自 begin 起的真实耗时写进阶段名。
        var switchClock = Stopwatch.StartNew();
        // 每次超过一帧的切换都对得上一次 GC 暂停（实测 hook.end 41 ms 时 gen2 计数跳档）。
        // 临界区只有十几毫秒、分配量小，用 no-GC 区把收集挡在切换之外；冷路径要建 VM 与主题，
        // 首次 TryStartNoGCRegion 会为凑预算做一次阻塞收集（实测 167 ms），所以只保护热切换。
        var warmSwitch = _workspaces.Residents.ContainsKey(full);
        var noGc = false;
        // 高堆 / 上次预占过贵时直接让路：TryStartNoGCRegion 会先做一次阻塞收集，
        // 那一下正是它想避免的暂停，不能每次都压在切工作区的关键路径上。
        if (_noGcCooldown > 0) _noGcCooldown--;
        var heapBytes = GC.GetTotalMemory(forceFullCollection: false);
        var tryNoGc = warmSwitch && _noGcCooldown == 0 && heapBytes < NoGcHeapLimitBytes;
        if (tryNoGc)
        {
            // 单独计时：堆较大时 TryStartNoGCRegion 会为凑预算做一次阻塞收集（实测 620 ms），
            // 它可能比它想避免的那次 GC 贵一个数量级，必须能从 trace 里读出来。
            var noGcClock = Stopwatch.StartNew();
            try { noGc = GC.TryStartNoGCRegion(16L * 1024 * 1024); }
            catch (InvalidOperationException) { /* 已在 no-GC 区里（重入）：沿用外层 */ }
            _noGcLastCostMs = noGcClock.Elapsed.TotalMilliseconds;
            if (_noGcLastCostMs > NoGcCostLimitMs)
            {
                // 预占比它要挡的收集还贵：立刻退出并跳闸若干次热切换，让收集在空闲时发生。
                if (noGc) { try { GC.EndNoGCRegion(); } catch (InvalidOperationException) { /* 预算失效 */ } }
                noGc = false;
                _noGcCooldown = NoGcCooldownSwitches;
            }
            StartTrace.Mark($"workspace.switch.nogc {_noGcLastCostMs:0.0} ok={noGc} heapMB={heapBytes / (1024 * 1024)} cooldown={_noGcCooldown}");
        }
        else if (warmSwitch)
        {
            StartTrace.Mark($"workspace.switch.nogc skip heapMB={heapBytes / (1024 * 1024)} cooldown={_noGcCooldown}");
        }
        try
        {
            // 切走前只改内存里的布局快照，落盘推到本帧之后：同步 tmp+rename 会在切换里占几毫秒。
            SaveLayout(persist: false);
            StartTrace.Mark($"workspace.switch.save {switchClock.Elapsed.TotalMilliseconds:0.0}");
            WorkspaceState state;
            try
            {
                state = _workspaces.Ensure(full);
            }
            catch (Exception ex)
            {
                _vm.ReportWorkspaceProblem($"Workspace unavailable: {full} ({ex.Message})");
                return null;
            }
            StartTrace.Mark($"workspace.switch.ensure {switchClock.Elapsed.TotalMilliseconds:0.0}");

            // 窗口的 DataContext 不动：只把目标工作区的状态挂到同一个 VM 上（§九 S4）。
            _vm.AttachWorkspace(state);
            StartTrace.Mark($"workspace.switch.attach {switchClock.Elapsed.TotalMilliseconds:0.0}");
            // 工作台页签 / 检查器用量条是模板实例：换工作区后旧引用作废。
            ResetWorkspaceViewCaches();
            Hook();
            StartTrace.Mark($"workspace.switch.hooked {switchClock.Elapsed.TotalMilliseconds:0.0}");
            // 「最近工作区」登记整段挪到本帧渲染之后（Background 档）：它要读一次注册表并解析 JSON，
            // 与这一帧要画的内容无关（Remember 内部落盘本来就是线程池任务）。
            // 放在这里而不是同步调用，切工作区的首帧不再等注册表。
            Dispatcher.UIThread.Post(() =>
            {
                WorkspaceLauncher.Remember(full);
                StartTrace.Mark($"workspace.switch.remember {switchClock.Elapsed.TotalMilliseconds:0.0}");
            }, DispatcherPriority.Background);
            // 新工作区的首帧后服务（MCP 宿主 / 工具桥 / VPN 调度）：切过去就能建会话。
            _vm.StartDeferredStartup();
            if (!string.IsNullOrWhiteSpace(openFile)) OpenFileIn(_vm, openFile);
            if (!string.IsNullOrWhiteSpace(sessionId))
                await _vm.OpenSessionByIdAsync(sessionId).ConfigureAwait(true);
            StartTrace.Mark($"workspace.switch.end {switchClock.Elapsed.TotalMilliseconds:0.0} " +
                            $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
            // 视觉可感知的上界：Background 回调在本帧渲染之后才跑，切过去的第一帧已经提交。
            Dispatcher.UIThread.Post(() => StartTrace.Mark("workspace.switch.idle"),
                DispatcherPriority.Background);
            return _vm;
        }
        finally
        {
            if (noGc)
            {
                try { GC.EndNoGCRegion(); } catch (InvalidOperationException) { /* 区域已被预算终止 */ }
            }
        }
    }
    /// <summary>
    /// 第二个实例转发过来：还原 / 聚焦窗口，切工作区并打开文件。
    /// 调用方保证已在 UI 线程（<see cref="Program.Deliver"/> 统一 Post；启动前挂起请求由 Hook 在 UI 线程取走）。
    /// </summary>
    private void OnForwarded(Program.ForwardRequest request)
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (!string.IsNullOrWhiteSpace(request.Cwd))
        {
            _ = OpenWorkspaceInProcessAsync(request.Cwd, request.File);
            return;
        }
        if (!string.IsNullOrWhiteSpace(request.File)) OpenFile(request.File);
    }

    // ── S7：后台会话完成时闪任务栏（窗口在前台或开关关闭时不动） ──

    private static AvaloniaWindowService Windows => AvaloniaWindowService.Shared;

    private void OnSessionAttention(SessionRuntime runtime, string kind)
    {
        // 静默取证：后台跑回合时不闪任务栏，不打搅正在用机器的人。
        if (AttentionDecision(IsActive, Program.ShotQuiet) != "flash") return;
        // F3：任务栏与侧栏徽标读同一个收件箱计数；在屏已读的条目不会触发提示。
        if (_vm is { AttentionCount: > 0 }) FlashTaskbar();
    }

    private void OnTranscriptSelectionClearRequested() => _transcriptSelection?.Clear();

    /// <summary>提示决策拆出来：探针可按入参断言四种分支，不必为了取证去抢窗口焦点。</summary>
    private string AttentionDecision(bool focused, bool quiet, bool? enabled = null)
    {
        if (quiet) return "skip-quiet";
        if (!(enabled ?? _vm?.FlashTaskbarEnabled ?? false)) return "skip-off";
        if (focused) return "skip-focused";
        return "flash";
    }

    /// <summary>S7 取证：走一遍「后台会话需要提示」的判断，返回是否真的闪了。</summary>
    internal string ProbeAttention(bool focused, bool quiet = true, bool? enabled = null)
    {
        var before = Windows.FlashCount;
        var decision = AttentionDecision(focused, quiet, enabled);
        if (decision == "flash") FlashTaskbar();
        return $"decision={decision} flashed={Windows.FlashCount - before}";
    }

    private void FlashTaskbar() => Windows.FlashTaskbar();

    private void OpenFile(string file)
    {
        if (_vm is null) return;
        OpenFileIn(_vm, file);
    }

    /// <summary>
    /// 正文文件引用（<c>path:line[-line]</c>）：去掉行号后按工作区根解析，交给文件查看器打开。
    /// 引用指向不存在的文件时什么也不做（参考端也只是链接失效）。
    /// </summary>
    /// <summary>相对路径拼绝对路径；非法路径返回空串（交给后续回退链）。</summary>
    private static string SafeCombine(string baseDir, string relative)
    {
        try { return Path.GetFullPath(Path.Combine(baseDir, relative)); }
        catch (Exception) { return ""; }
    }

    private void OnMarkdownFileRef(object? sender, FileRefEventArgs e)
    {
        if (e.Reference.Length == 0) return;
        OpenFileReference(e.Reference);
    }

    /// <summary>终端行内 <c>path:line[:col]</c> 链接：与正文文件引用走同一条解析 / 打开链。</summary>
    private void OnTerminalFileRefRequested(string reference)
    {
        if (reference.Length == 0) return;
        OpenFileReference(reference);
    }

    private async void OpenFileReference(string reference)
    {
        try
        {
            // 方法里有 await：字段 _vm 在每个 await 之后都算「可能被改过」，先取本地快照。
            if (_vm is not { } vm || reference.Length == 0) return;
            var parsed = FileRefParser.TryParse(reference, out var fileRef)
                ? fileRef
                : new FileRef(reference.Trim(), null, null, null, reference.Trim());
            var raw = parsed.Path;
            if (raw.Length == 0) return;

            var baseDir = vm.Cwd is { Length: > 0 } cwd ? cwd : Environment.CurrentDirectory;
            string? path = null;
            if (Path.IsPathRooted(raw))
            {
                if (File.Exists(raw)) path = raw;
            }
            else
            {
                try
                {
                    var candidate = Path.GetFullPath(Path.Combine(baseDir, raw));
                    if (File.Exists(candidate)) path = candidate;
                }
                catch (Exception)
                {
                    // 非法路径交给回退搜索。
                }
            }

            // 目录链接（[docs](docs/)）：侧栏文件树展开到该目录，不当成文件去打开。
            // dsh 0.2.3-alpha.4 的同类修复；此前这类链接 100% 落到「找不到」。
            if (path is null && vm.TryRevealDirectoryLink(
                    Path.IsPathRooted(raw) ? raw : SafeCombine(baseDir, raw)))
            {
                return;
            }

            // 直接路径不存在：按工作区索引做「路径后缀 → 文件名」回退（对齐 ChatACP 的 Go to File）。
            path ??= await QuickOpenService.ResolveAsync(baseDir, raw);
            if (path is null)
            {
                vm.ShowToast($"Could not find {reference}");
                return;
            }

            QuickOpenService.Touch(baseDir, path);
            OpenFileIn(vm, path, parsed.StartLine, parsed.EndLine, parsed.Column);
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("window.open-file-reference", ex);
        }
    }

    /// <summary>
    /// 打开一个文件到右栏文件页。已在文件页时只换查看器内容（不重算列宽、不重实例化面板、不写布局）；
    /// 从别的页签切过来时把两条属性变更合并成一次重排，布局落盘推到本帧之后。
    /// </summary>
    private void OpenFileIn(MainWindowViewModel vm, string file) => OpenFileIn(vm, file, null, null, null);

    private void OpenFileIn(MainWindowViewModel vm, string file, int? startLine, int? endLine, int? column)
    {
        var onFilesTab = vm.DetailsOpen && vm.DetailsTab == 1 && vm.ShowFilesPanel;
        // 先让查看器拿到内容，再让面板可见：切页签的那一帧不会先画一块空面板。
        if (startLine is > 0) vm.FileViewer.OpenAt(file, startLine, endLine, column);
        else vm.FileViewer.Open(file);
        if (onFilesTab) return;
        _panelApplyBatch = true;
        try
        {
            vm.DetailsOpen = true;
            vm.DetailsTab = 1;
        }
        finally
        {
            _panelApplyBatch = false;
        }
        SyncNarrowChrome();
        ApplyLayoutColumns();
        MaterializePaneHosts();
        ScheduleLayoutSave();
    }

    /// <summary>批量落位期间为 true：详情页的几条属性变更先不各自重排列，由调用方一次做完。</summary>
    private bool _panelApplyBatch;

    private void OnInsUsageBarSized(object? sender, SizeChangedEventArgs e)
    {
        if (_vm is not null) _vm.InsUsageTrackWidth = e.NewSize.Width;
    }


    /// <summary>
    /// 恢复状态时的重排列：属性通知已经在发，逐条重排列会把同一件事做十几遍。
    /// 这里合并成一拍（Background，切工作区那一步结束后）一次做完；不写盘——布局在切走时已存过。
    /// </summary>
    private void QueueLayoutRestore()
    {
        if (_layoutRestoreQueued) return;
        _layoutRestoreQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _layoutRestoreQueued = false;
            if (_vm is not { } vm) return;
            var clock = Stopwatch.StartNew();
            // 这里不按「偏好是展开的」推断窄窗手动展开：切工作区会把这几个属性重发一遍，
            // 推一次就等于每次切换都把 auto-rail 抬成覆盖层，窄窗 chrome 在切换前后不一致。
            // 手动展开只由用户手势（点 rail / 拖中缝 / 切侧栏）置位。
            SyncNarrowChrome();
            ApplyLayoutColumns();
            MaterializePaneHosts();
            HookInspectorUsage();
            if (StartTrace.Enabled)
                StartTrace.Mark($"workspace.layout.restore {clock.Elapsed.TotalMilliseconds:0.0}");
        }, DispatcherPriority.Render);
    }

    // 换主题时把新的工作台主题包挂到面板上（nx 改 `theme.workersUiTheme` 后 Workers 面板整体换色）。
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 字体 / 主题版本变化后设置卡高度缓存失效，未挂卡占位按新度量重算。
        if (e.PropertyName is nameof(MainWindowViewModel.UiFont)
            or nameof(MainWindowViewModel.ChatFontSize)
            or nameof(MainWindowViewModel.InputFontSize)
            or nameof(MainWindowViewModel.ChromeFontSize)
            or nameof(MainWindowViewModel.MonoFontSize)
            or nameof(MainWindowViewModel.ThoughtFontSize))
            InvalidateSettingsDeferredHeights();

        // X-10：切会话后 DisplayRows 换实例，重新挂行集合的名称补全订阅。
        if (e.PropertyName is nameof(MainWindowViewModel.DisplayRows))
        {
            HookDisplayRows();
            return;
        }

        // 设置打开路径分段计时（仅诊断，不改行为）：先复位，再让 InflateOverlays / band 等写值。
        if (e.PropertyName is nameof(MainWindowViewModel.SettingsOpen))
            BeginSettingsOpenProbe();

        // 覆盖层整带按需装载：任一浮层 / 锚定弹层要打开时先实例化模板，再走下面的定位与布局。
        // 启动不再预装这 660 行隐藏 XAML，真实会话回放的常驻与峰值都少一段。
        if (e.PropertyName is nameof(MainWindowViewModel.PaletteOpen)
            or nameof(MainWindowViewModel.HistoryOpen)
            or nameof(MainWindowViewModel.SettingsOpen)
            or nameof(MainWindowViewModel.DiffOpen)
            or nameof(MainWindowViewModel.AgentConfigOpen)
            or nameof(MainWindowViewModel.ShortcutsOpen)
            or nameof(MainWindowViewModel.ThemeMenuOpen)
            or nameof(MainWindowViewModel.IsCreateWorkerOpen)
            or nameof(MainWindowViewModel.IsWorkerMenuOpen)
            or nameof(MainWindowViewModel.LeaderPanelOpen)
            or nameof(MainWindowViewModel.AnyOverlayOpen)
            or nameof(MainWindowViewModel.OverlayHostInteractive))
        {
            InflateOverlays();
        }
        if (e.PropertyName is nameof(MainWindowViewModel.SettingsOpen))
            OnSettingsDeferredOpenChanged();
        else if (e.PropertyName is nameof(MainWindowViewModel.SettingsFilter))
            OnSettingsDeferredFilterChanged();
        else if (e.PropertyName is nameof(MainWindowViewModel.DiagnosticsExpanded))
            OnSettingsDeferredDiagnosticsChanged();

        // 两枚锚定浮层的定位见 `HookFlyouts`（挂在浮层自己的 IsVisible 上）。这里只作兜底：
        // 两个标志都开着时再翻一次 VM 属性（例如切换标签页重建可视树），兜底会补齐 Margin。
        if (e.PropertyName is nameof(MainWindowViewModel.IsCreateWorkerOpen)
            or nameof(MainWindowViewModel.IsWorkerMenuOpen)
            or nameof(MainWindowViewModel.HistoryOpen)
            or nameof(MainWindowViewModel.LeaderPanelOpen)
            or nameof(MainWindowViewModel.ThemeMenuOpen))
        {
            PlaceFlyouts();
            return;
        }

        if (e.PropertyName is nameof(MainWindowViewModel.MainPanelActive))
        {
            // 顶层页释放 / 恢复右栏列宽：只重排列，不写盘（DetailsOpen 偏好原样保留）。
            SyncNarrowChrome();
            ApplyLayoutColumns();
            return;
        }

        if (e.PropertyName is nameof(MainWindowViewModel.DetailsOpen)
            or nameof(MainWindowViewModel.DetailsTab)
            or nameof(MainWindowViewModel.DetailsMaximized)
            or nameof(MainWindowViewModel.SidebarCollapsed))
        {
            // 恢复状态期间这四条会连着发好几遍：重排列 + 存盘推迟到装完后一次做完（S4 切换耗时）。
            if (_vm is { RestoringState: true })
            {
                QueueLayoutRestore();
                return;
            }
            // 窄窗里手动展开侧栏（SidebarCollapsed 翻转）才是用户意图；右栏开合 / 切页签与侧栏无关，
            // 不能因为在窄窗里点了右栏页签就把 rail 抬成 280 覆盖层。
            if (e.PropertyName is nameof(MainWindowViewModel.SidebarCollapsed))
                _narrowExpanded = _vm is { SidebarCollapsed: false } && ClientSize.Width < AutoCollapseBelow;
            // 打开文件这条链把 DetailsOpen / DetailsTab 合并成一次落位（见 OpenFileIn）：
            // 批内不各自重排列，由调用方一次算完再落盘。
            if (_panelApplyBatch) return;
            SyncNarrowChrome();
            ApplyLayoutColumns();
            SaveLayout();
            // 切页签可能第一次打开某面板：先把它的内容实例化，再交给布局。
            MaterializePaneHosts();
            return;
        }

        // D1：主 / 副组分屏尺寸与内容切换。HasSecondaryTabs 是列宽生效的最后一环：
        // 拆组时 GroupSplit 先翻、副组集合在 RefreshDetailsTabs 里才填好，漏听它列宽会一直是 0。
        if (e.PropertyName is "GroupSplit" or "GroupRatio" or "SecondaryActiveKind"
            or nameof(MainWindowViewModel.HasSecondaryTabs))
        {
            ApplyDetailsGroupColumns();
            MaterializePaneHosts();
            if (e.PropertyName == "GroupRatio") SaveLayout();
            return;
        }

        // 懒加载面板的内容在第一次可见时才实例化；名字作用域属于模板，等一帧后按可视树补找。
        if (e.PropertyName is nameof(MainWindowViewModel.ShowInspectorPanel)
            or nameof(MainWindowViewModel.ShowWorkbenchPanel)
            or nameof(MainWindowViewModel.ShowFilesPanel)
            or nameof(MainWindowViewModel.ShowSourceControlPanel)
            or nameof(MainWindowViewModel.ShowVpnPanel)
            or nameof(MainWindowViewModel.VpnPanel)
            or nameof(MainWindowViewModel.FileTree)
            or nameof(MainWindowViewModel.FileViewer)
            or nameof(MainWindowViewModel.SourceControl)
            or nameof(MainWindowViewModel.ShowTerminalPanel)
            or nameof(MainWindowViewModel.Terminal)
            or nameof(MainWindowViewModel.ActiveTerminalId)
            or nameof(MainWindowViewModel.Terminals))
        {
            if (_vm is { RestoringState: true })
            {
                QueueLayoutRestore();
                return;
            }
            MaterializePaneHosts();
            Dispatcher.UIThread.Post(() =>
            {
                MaterializePaneHosts();
                HookInspectorUsage();
                _ = WorkbenchContent;
            }, DispatcherPriority.Loaded);
            return;
        }

        // 顶部 Goal/Plan 留白翻转：浏览态补偿内容整体位移，详见 QueueGoalSpacerShift。
        if (e.PropertyName is nameof(MainWindowViewModel.HasPlan)) QueueGoalSpacerShift();

        if (e.PropertyName != nameof(MainWindowViewModel.WorkersResources)) return;
        if (_vm is not null) ApplyWorkersResources(_vm);
    }

    /// <summary>
    /// nx 的 `NavPopover` / `.ch-menu` 都是 portal 到 body 的 `position:fixed` 浮层（见 MainWindow.axaml
    /// 浮层带注释）。Coax 把它们放在浮层带的 Canvas 里，位置在这里按锚点算：
    /// `left = clamp(锚点 right − 浮层宽, 4, 视口宽 − 浮层宽 − 4)`、`top = 锚点 bottom + 6`，
    /// 即 nx `Gs` 的式子，与 `.ch-menu{right:0}` 的右缘对齐等效。
    /// </summary>
    private void PlaceFlyouts()
    {
        if (_vm is null) return;
        FlyoutPlacements++;
        if (_vm.IsCreateWorkerOpen)
        {
            // 展开 / 收起两态各有一枚「新建 Worker」键，互斥可见；隐藏那一枚从未排布过（bounds 恒为 0×0）。
            PlaceFlyout(Flyout("CreateWorkerPopover"),
                PickAnchor("NewWorkerButton", "RailNewButton"));
        }
        if (_vm.IsWorkerMenuOpen)
        {
            PlaceFlyout(Flyout("WorkerHeadMenu"),
                PickAnchor("WorkerMoreButton"));
        }
        // 会话历史：右缘贴历史键（宽 480），落在它正下方 6px（原先钉在窗口右上）。
        if (_vm.HistoryOpen)
        {
            PlaceFlyout(Flyout("HistoryPopover"),
                // 右栏最大化时 Chat 顶栏压到 0 宽、历史键被裁掉：直接用右栏收起键当锚点，
                // 弹层贴右缘落在右栏顶栏下（按 Ctrl+H 打开历史时右栏一定是开着的）。
                _vm.DetailsMaximized
                    ? PickAnchor("DetailsCollapseButton")
                    : PickAnchor("HistoryButton", "DetailsCollapseButton"));
        }
        // 主题包：在 rail 主题键的右侧展开、顶边对齐（浮层由触发键决定位置）。
        if (_vm.ThemeMenuOpen)
        {
            PlaceFlyoutBeside(Flyout("ThemeMenuPopover"),
                PickAnchor("ThemeButton"));
        }
        if (_vm.LeaderPanelOpen) PlaceLeaderSessionsPanel();
        if (_vm.ContextPanelOpen) PlaceContextPanel();
    }

    // ── 输入栏上下文用量 hover 面板 ──
    //
    // ChatACP 的 `.donut-wrap` 在鼠标进入时立即开、移出立即关；这里给开启加 140 ms 的
    // 「停留」延迟，指针只是掠过时不弹层。面板本身 IsHitTestVisible=False，不开新窗口、
    // 不抢焦点，也不会让 donut 收到假的 PointerExited。
    private DispatcherTimer? _contextPanelTimer;
    private Border? _contextDonutAnchor;
    private bool _contextDonutHovered;

    private void OnContextDonutPointerEntered(object? sender, PointerEventArgs e)
    {
        _contextDonutHovered = true;
        _contextPanelTimer?.Stop();
        _contextPanelTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(140), DispatcherPriority.Input,
            (_, _) =>
            {
                _contextPanelTimer?.Stop();
                _contextPanelTimer = null;
                if (_vm is null || !_contextDonutHovered) return;
                _vm.ContextPanelOpen = true;
                PlaceContextPanel();
            });
        _contextPanelTimer.Start();
    }

    private void OnContextDonutPointerExited(object? sender, PointerEventArgs e)
    {
        _contextDonutHovered = false;
        StopContextPanelTimer();
        if (_vm is not null) _vm.ContextPanelOpen = false;
    }

    /// <summary>C-13：停掉悬停延时计时器并清字段（指针移出 / 关窗共用）。</summary>
    private void StopContextPanelTimer()
    {
        _contextPanelTimer?.Stop();
        _contextPanelTimer = null;
    }

    /// <summary>
    /// 面板贴着环的水平中心 / 右缘、落在环上方 6px；上方不够时翻到环下方。
    /// 宽度夹到视口内（340 上限），left 也夹在 4..视口−宽−4，窄窗不会横向溢出。
    /// </summary>
    private void PlaceContextPanel()
    {
        if (_vm is null) return;
        if (Flyout("ContextUsagePopover") is not { } panel) return;
        if (_contextDonutAnchor is null || !_contextDonutAnchor.IsAttachedToVisualTree())
            _contextDonutAnchor = FindNamed<Border>("ContextDonutHit");
        if (_contextDonutAnchor is not { IsEffectivelyVisible: true } anchor)
        {
            _vm.ContextPanelOpen = false;
            return;
        }
        if (anchor.Bounds.Width <= 0) return;

        var width = Math.Min(340, Math.Max(240, Bounds.Width - 8));
        if (Math.Abs(panel.Width - width) > 0.5) panel.Width = width;
        var at = anchor.TranslatePoint(new Point(anchor.Bounds.Width, 0), this);
        if (at is null) return;
        var left = Math.Clamp(at.Value.X - width, 4, Math.Max(4, Bounds.Width - width - 4));

        var height = panel.Bounds.Height;
        double top;
        if (height > 0)
        {
            var above = at.Value.Y - height - 6;
            top = above >= 4
                ? above
                : Math.Clamp(at.Value.Y + anchor.Bounds.Height + 6, 4,
                    Math.Max(4, Bounds.Height - height - 4));
        }
        else
        {
            // 首次打开还没量到高度：先落在上方，LayoutUpdated 再夹一次。
            top = at.Value.Y;
        }

        var curLeft = Canvas.GetLeft(panel);
        var curTop = Canvas.GetTop(panel);
        if (double.IsNaN(curLeft) || Math.Abs(curLeft - left) > 0.5) Canvas.SetLeft(panel, left);
        if (double.IsNaN(curTop) || Math.Abs(curTop - top) > 0.5) Canvas.SetTop(panel, top);
    }

    /// <summary>
    /// 浮层贴着锚点右侧展开：`left = 锚点 right + 6`，`top` 与锚点顶对齐并夹在视口内。
    /// 与 <see cref="PlaceFlyout"/>（右缘对齐、向下展开）互补，覆盖 rail 上这类竖向入口。
    /// </summary>
    private void PlaceFlyoutBeside(Control? flyout, Control? anchor)
    {
        if (flyout is null || anchor is null) return;
        var at = anchor.TranslatePoint(new Point(anchor.Bounds.Width, 0), this);
        if (at is null) return;
        double width = flyout.Width > 0 ? flyout.Width : flyout.Bounds.Width;
        double height = flyout.Bounds.Height;
        double left = Math.Clamp(at.Value.X + 6, 4, Math.Max(4, Bounds.Width - width - 4));
        double top = height > 0
            ? Math.Clamp(at.Value.Y, 4, Math.Max(4, Bounds.Height - height - 4))
            : at.Value.Y;
        double curLeft = Canvas.GetLeft(flyout);
        double curTop = Canvas.GetTop(flyout);
        if (double.IsNaN(curLeft) || Math.Abs(curLeft - left) > 0.5) Canvas.SetLeft(flyout, left);
        if (double.IsNaN(curTop) || Math.Abs(curTop - top) > 0.5) Canvas.SetTop(flyout, top);
    }

    /// <summary>
    /// 右栏状态栏 leader 面板：右缘贴状态栏按钮右缘、落在按钮上方 6px；上方不够时翻到下方，
    /// 横向与纵向都夹在视口内。锚点从状态栏模板里按 AutomationId（statusBar:leader）取。
    /// </summary>
    private void PlaceLeaderSessionsPanel()
    {
        if (_vm is null) return;
        if (Flyout("LeaderSessionsPopover") is not { } panel) return;
        var anchor = PickAnchor("statusBar:leader");
        if (anchor is null || !anchor.IsAttachedToVisualTree()) return;
        var at = anchor.TranslatePoint(new Point(anchor.Bounds.Width, 0), this);
        if (at is null) return;
        double width = panel.Width > 0 ? panel.Width : panel.Bounds.Width;
        if (width <= 0) width = 380;
        var left = Math.Clamp(at.Value.X - width, 4, Math.Max(4, Bounds.Width - width - 4));
        double height = panel.Bounds.Height;
        double top;
        if (height > 0)
        {
            var above = at.Value.Y - height - 6;
            top = above >= 4
                ? above
                : Math.Clamp(at.Value.Y + anchor.Bounds.Height + 6, 4,
                    Math.Max(4, Bounds.Height - height - 4));
        }
        else
        {
            top = Math.Max(4, at.Value.Y - 6);
        }
        var curLeft = Canvas.GetLeft(panel);
        var curTop = Canvas.GetTop(panel);
        if (double.IsNaN(curLeft) || Math.Abs(curLeft - left) > 0.5) Canvas.SetLeft(panel, left);
        if (double.IsNaN(curTop) || Math.Abs(curTop - top) > 0.5) Canvas.SetTop(panel, top);
    }

    /// <summary>
    /// 按候选顺序取第一个真正可见且已排布（宽度非零）的锚点。
    /// 结果按名字缓存：这几个键有一半不在窗口 namescope 里（在页签 / 工作台模板里），
    /// 每次落空都要扫一遍整棵可视树；浮层开着时每次布局收尾都会问一遍。
    /// 缓存项脱离可视树（切工作区 / 页签模板重建）或转成不可见时自动失效。
    /// </summary>
    private Button? PickAnchor(params string[] names)
    {
        foreach (var name in names)
        {
            if (_anchorCache.TryGetValue(name, out var cached))
            {
                if (cached.IsAttachedToVisualTree() && cached.IsEffectivelyVisible && cached.Bounds.Width > 0)
                    return cached;
                _anchorCache.Remove(name);
            }
            if (FindVisibleNamed<Button>(name) is { } b)
            {
                _anchorCache[name] = b;
                return b;
            }
        }
        return null;
    }

    /// <summary>X-01：入口清单两态由 DataTemplate 渲染，锚点可能不在窗口 namescope；按 Name 或 AutomationId 找第一个可见实排布控件。</summary>
    private T? FindVisibleNamed<T>(string name) where T : Control
    {
        foreach (var visual in this.GetVisualDescendants())
        {
            if (visual is not T match || !match.IsEffectivelyVisible || match.Bounds.Width <= 0) continue;
            if (string.Equals(match.Name, name, StringComparison.Ordinal) ||
                string.Equals(Avalonia.Automation.AutomationProperties.GetAutomationId(match), name, StringComparison.Ordinal))
                return match;
        }
        return null;
    }

    /// <summary>浮层锚点缓存（名字 → 已解出的按钮）；切工作区时清空。</summary>
    private readonly Dictionary<string, Button> _anchorCache = new(StringComparer.Ordinal);

    /// <summary>按名字找控件：先走窗口自己的名字作用域，再扫可视树。
    /// 懒加载面板的内容属于 DataTemplate 的名字作用域，窗口级 FindControl 找不到。
    /// 计数只服务 `<c>--shot</c>` 的 UI 报告：可视树回退是每次布局都可能踩到的热点。</summary>
    private T? FindNamed<T>(string name) where T : Control
    {
        if (this.FindControl<T>(name) is { } direct) return direct;
        VisualTreeLookups++;
        foreach (var visual in this.GetVisualDescendants())
        {
            VisualNodesScanned++;
            if (visual is not T match) continue;
            if (string.Equals(match.Name, name, StringComparison.Ordinal) ||
                string.Equals(Avalonia.Automation.AutomationProperties.GetAutomationId(match), name, StringComparison.Ordinal))
                return match;
        }
        return null;
    }

    /// <summary>可视树回退扫描的节点数（`--shot` 的 UI 报告用；正常路径只是自增）。</summary>
    internal static long VisualNodesScanned;

    /// <summary>命名查找命中可视树回退的次数（`--shot` 的 UI 报告用）。</summary>
    internal static long VisualTreeLookups;

    /// <summary>列宽重排（ApplyLayoutColumns）的执行次数。</summary>
    internal static long LayoutApplies;

    /// <summary>
    /// D2 同帧同步：列宽写入后立刻跑一次布局，让右栏里的终端（与其它按像素测量的面板）
    /// 在本帧内拿到新尺寸并 resize，不会先按旧宽度画一帧。拖动期每帧一次，重入保护。
    /// </summary>
    internal static long PaneSyncs;
    private bool _syncingPanes;

    private void SyncFittedPanes(Grid shell)
    {
        if (_syncingPanes) return;
        _syncingPanes = true;
        try
        {
            shell.UpdateLayout();
            PaneSyncs++;
        }
        finally
        {
            _syncingPanes = false;
        }
    }


    /// <summary>浮层对位（PlaceFlyouts）的执行次数。</summary>
    internal static long FlyoutPlacements;

    private Border? _insUsageBar;

    // 文件 / 工作台 / 检查器的宿主 Content 由 XAML 绑到当前工作区，切工作区自动换内容。

    // 终端是唯一可多实例的页签：每条页签一个常驻 ContentControl，切换只改可见性，
    // 因此其它终端的输出、滚动位置与 PTY 都不受影响。
    // 缓存键带工作区（页签 id 在不同工作区都会是 `term-1`）：切走再切回时挂回同一个控件，
    // 右栏控件树仍然只有一份，终端视图实例不重建（§九 X4）。
    private readonly Dictionary<string, ContentControl> _terminalViews = new(StringComparer.Ordinal);

    private static string TerminalViewKey(string workspace, string id) =>
        workspace.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                 .ToLowerInvariant() + "\u001f" + id;

    /// <summary>
    /// 面板宿主的收尾：终端页签按 VM 的集合挂宿主；文件 / 查看器 / 源代码管理的内容
    /// 在第一次可见时才赋值（XAML 不再直接绑定），隐藏面板不会在启动时被迫构造视图模型。
    /// </summary>
    private void MaterializePaneHosts()
    {
        if (_vm is null) return;
        if (FindNamed<ContentControl>("FilesTreeHost") is { } treeHost)
        {
            if (_vm.ShowFilesPanel && !ReferenceEquals(treeHost.Content, _vm.FileTree))
                treeHost.Content = _vm.FileTree;
        }
        if (FindNamed<ContentControl>("FilesViewerHost") is { } viewerHost)
        {
            if (_vm.ShowFilesPanel && !ReferenceEquals(viewerHost.Content, _vm.FileViewer))
                viewerHost.Content = _vm.FileViewer;
        }
        if (FindNamed<ContentControl>("SourceControlHost") is { } sourceHost)
        {
            if (_vm.ShowSourceControlPanel && !ReferenceEquals(sourceHost.Content, _vm.SourceControl))
                sourceHost.Content = _vm.SourceControl;
        }
        if (FindNamed<ContentControl>("VpnHost") is { } vpnHost)
        {
            if (_vm.ShowVpnPanel && !ReferenceEquals(vpnHost.Content, _vm.VpnPanel))
                vpnHost.Content = _vm.VpnPanel;
        }
        // D1：副组内容按活动 kind 挂载（与主组不同料；终端复用同一视图实例）。
        // 必须先于 SyncTerminalHosts：并组时这里先把副组宿主清空（摘下终端视图），
        // 主组随后才能把同一实例挂回去，否则会撞「already has a visual parent」。
        MaterializeSecondaryPane();
        // 终端页签的宿主按页签增删，不依赖当前是否可见（新页签要能被创建出来）。
        SyncTerminalHosts();
        // 启动时间线：workbench 内容模板在第一次可见时才展开，就绪标记打在挂载这一拍；
        // files 区域的就绪标记由 RunRegion 负责，这里不再重复。
        if (_vm.ShowWorkbenchPanel && _regionReady.Add("workbench"))
            StartTrace.Mark("region.ready:workbench");
        Dispatcher.UIThread.Post(BringActiveTabIntoView, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 切工作区时清窗口级的懒加载视图缓存：终端宿主按「工作区 + 页签 id」记，切走时只脱离面板、
    /// 切回来原样挂回（§九 X4），因此这里不再清终端视图；工作台页签 / 检查器用量条是模板每次
    /// 重建给出新实例，缓存必须清掉，否则宽度回读会写进上一个工作区的控件。
    /// </summary>
    private void ResetWorkspaceViewCaches()
    {
        _workbenchContent = null;
        _insUsageBar = null;
        // 浮层锚点跟着页签 / 工作台模板走：切工作区后旧实例可能还在（只是不可见），
        // 名字相同但角色不同，缓存一律作废，按需重解。
        _anchorCache.Clear();
    }

    /// <summary>页签条的滚轮横向滚动：38px 高的条放不下滚动条，改成滚轮平移。</summary>
    private void OnDetailsTabWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer strip) return;
        var delta = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
        if (Math.Abs(delta) < 0.01) return;
        strip.Offset = new Vector(Math.Max(0, strip.Offset.X - delta * 48), strip.Offset.Y);
        e.Handled = true;
    }

    /// <summary>切页签 / 新建终端后把当前页签滚进视野（滚动条已隐藏，不滚就看不见新页签）。
    /// 只在页签条子树里找：整窗扫一遍要走上千个节点，而页签按钮只可能在这条里。</summary>
    private void BringActiveTabIntoView()
    {
        if (_vm is null) return;
        var active = _vm.DetailsTabs.FirstOrDefault(tab => tab.IsActive);
        if (active is null) return;
        if (this.FindControl<ScrollViewer>("DetailsTabScroll") is not { } strip) return;
        foreach (var tab in strip.GetVisualDescendants().OfType<Button>())
        {
            if (!ReferenceEquals(tab.DataContext, active) || !tab.Classes.Contains("detailsTab")) continue;
            tab.BringIntoView();
            return;
        }
    }

    /// <summary>
    /// D1：副组内容宿主。按副组活动 kind 选模板；终端复用主组缓存的同一份视图实例
    /// （从主组宿主摘下挂过来，PTY 与输出不重建）。活动项不变时不碰控件树。
    /// </summary>
    private string _secondaryPaneKey = "";

    /// <summary>
    /// D1: a terminal View must have exactly one visual parent. Detach from the old panel
    /// before attaching to the new one so PTY / view identity survives the move.
    /// </summary>
    private static void AttachExclusive(Panel host, Control view)
    {
        if (view.Parent is Panel previous && !ReferenceEquals(previous, host))
            previous.Children.Remove(view);
        if (!host.Children.Contains(view)) host.Children.Add(view);
    }

    private void MaterializeSecondaryPane()
    {
        if (_vm is null) return;
        if (FindNamed<Panel>("SecondaryPaneHost") is not { } host) return;
        var terminal = _vm.ShowSecondaryTerminalPanel ? _vm.Details.SecondaryTerminalTab() : null;
        var key = !_vm.Details.GroupSplit ? ""
            : terminal is not null ? "terminal:" + terminal.Id
            : _vm.ShowSecondaryFilesPanel ? "files"
            : _vm.ShowSecondarySourceControlPanel ? "scm"
            : _vm.ShowSecondaryAgentRunsPanel ? "agentruns"
            : "none";
        if (string.Equals(key, _secondaryPaneKey, StringComparison.Ordinal) && host.Children.Count > 0) return;
        _secondaryPaneKey = key;
        host.Children.Clear();
        if (key.Length == 0 || key == "none") return;

        if (terminal is not null)
        {
            var viewKey = TerminalViewKey(_vm.Cwd, terminal.Id);
            if (!_terminalViews.TryGetValue(viewKey, out var view))
            {
                view = new ContentControl
                {
                    Content = terminal.Terminal,
                    ContentTemplate = this.Resources["TerminalPaneTemplate"] as IDataTemplate,
                };
                _terminalViews[viewKey] = view;
            }
            // 同一份控件实例：先从主组宿主摘下，再挂到副组。
            AttachExclusive(host, view);
            view.IsVisible = true;
            terminal.Terminal.Visible = true;
            terminal.Terminal.EnsureStartedAsync();
            if (view.GetVisualDescendants().OfType<TerminalPanel>().FirstOrDefault() is { } panel)
                panel.Visible = true;
            return;
        }

        var templateKey = _vm.ShowSecondaryFilesPanel ? "SecondaryFilesTemplate"
            : _vm.ShowSecondarySourceControlPanel ? "SecondarySourceControlTemplate"
            : _vm.ShowSecondaryAgentRunsPanel ? "SecondaryAgentRunsTemplate"
            : null;
        if (templateKey is not null && this.Resources[templateKey] is IDataTemplate template)
            host.Children.Add(new ContentControl { Content = _vm, ContentTemplate = template });
    }

    /// <summary>
    /// 按 VM 的终端页签集合增删内容宿主：新页签挂一个 <see cref="TerminalPanel"/>，
    /// 只有当前页签可见，关掉的页签连同视图一起移出。
    /// </summary>
    private void SyncTerminalHosts()
    {
        if (_vm is null) return;
        if (FindNamed<Panel>("TerminalPaneHosts") is not { } host) return;
        var template = this.Resources["TerminalPaneTemplate"] as IDataTemplate;
        var workspace = TerminalViewKey(_vm.Cwd, "");
        var current = new HashSet<ContentControl>();
        var secondaryTerms = _vm.Details.SecondaryTerminalIds;
        foreach (var row in _vm.Terminals)
        {
            var key = TerminalViewKey(_vm.Cwd, row.Id);
            if (!_terminalViews.TryGetValue(key, out var view))
            {
                view = new ContentControl { Content = row.Terminal, ContentTemplate = template };
                _terminalViews[key] = view;
            }
            // D1：拆到副组的终端由副组宿主接管，主组不重复挂载。
            if (secondaryTerms.Contains(row.Id, StringComparer.Ordinal))
            {
                host.Children.Remove(view);
                continue;
            }
            current.Add(view);
            if (!host.Children.Contains(view)) host.Children.Add(view);
            var active = _vm.ShowTerminalPanel                && string.Equals(row.Id, _vm.ActiveTerminalId, StringComparison.Ordinal);
            view.IsVisible = active;
            // 不可见页签只解析 VT、行集合按 4 Hz 同步（R7 节流）；切回时 VM 自己补齐。
            row.Terminal.Visible = active;
            // 控件模式：隐藏页签停光标动画与重绘，切回立即 Refresh 补齐（§11-12）。
            if (view.GetVisualDescendants().OfType<TerminalPanel>().FirstOrDefault() is { } panel)
                panel.Visible = active;
            // PTY 等页签真正显示再起：右栏关着或在别的页签上时，不该在后台拉起 shell。
            if (active) row.Terminal.EnsureStartedAsync();
        }
        // 别的工作区的页签视图留在缓存里（切回去要原样挂回），但先脱离当前可见的面板。
        foreach (var child in host.Children.OfType<ContentControl>().ToList())
        {
            if (!current.Contains(child)) host.Children.Remove(child);
        }
        // 本工作区已关闭的页签：视图和缓存一起丢。
        foreach (var key in _terminalViews.Keys.ToList())
        {
            if (!key.StartsWith(workspace, StringComparison.Ordinal)) continue;
            if (_vm.Terminals.Any(t => string.Equals(TerminalViewKey(_vm.Cwd, t.Id), key, StringComparison.Ordinal)))
                continue;
            if (_terminalViews.Remove(key, out var stale)) host.Children.Remove(stale);
        }
    }


    /// <summary>检查器用量条也是懒加载的：第一次可见时挂上 SizeChanged，之后的宽度回读才有源。</summary>
    private void HookInspectorUsage()
    {
        if (FindNamed<Border>("InsUsageBar") is not { } bar || ReferenceEquals(bar, _insUsageBar)) return;
        if (_insUsageBar is not null) _insUsageBar.SizeChanged -= OnInsUsageBarSized;
        _insUsageBar = bar;
        bar.SizeChanged += OnInsUsageBarSized;
    }

    private void PlaceFlyout(Control? flyout, Control? anchor)
    {
        if (flyout is null || anchor is null) return;
        // 宽度取显式值（`CreateWorkerPopover` 写死 280），否则用已排布宽度；都拿不到说明这一帧还没
        // 排布，留给下一次 `LayoutUpdated`。现量（Measure(Infinity)）会让度量在无限与真实约束之间
        // 来回失效，触发布局抖动。
        double width = flyout.Width > 0 ? flyout.Width : flyout.Bounds.Width;
        if (width <= 0) return;
        var at = anchor.TranslatePoint(new Point(anchor.Bounds.Width, anchor.Bounds.Height), this);
        if (at is null) return;
        double left = Math.Clamp(at.Value.X - width, 4, Math.Max(4, Bounds.Width - width - 4));
        // 高度排布后才知道：已量到就夹在视口内，没量到就等 LayoutUpdated 的那次补位再夹。
        double height = flyout.Bounds.Height;
        double top = height > 0
            ? Math.Clamp(at.Value.Y + 6, 4, Math.Max(4, Bounds.Height - height - 4))
            : at.Value.Y + 6;
        // 定位落在浮层带的 Canvas 上（`Canvas.Left/Top`），不用 Margin：见 MainWindow.axaml 里
        // 「浮层撑大 Auto 行」的注释。只在结果变化时赋值，避免每次布局都再排一次。
        double curLeft = Canvas.GetLeft(flyout);
        double curTop = Canvas.GetTop(flyout);
        if (double.IsNaN(curLeft) || Math.Abs(curLeft - left) > 0.5) Canvas.SetLeft(flyout, left);
        if (double.IsNaN(curTop) || Math.Abs(curTop - top) > 0.5) Canvas.SetTop(flyout, top);
    }

    // 滚动位置回读给 VM：决定「滚动到底 / 未读」按钮是否出现（nx `.jump-bottom`）。
    // 只把「用户主动滚动」当作离开底部；内容变高触发的 ScrollChanged 不能算未读。
    /// <summary>nx 的 <c>atBottomThreshold: 48</c>：底距小于它就算「停在底部」，继续跟随新内容。</summary>
    private const double FollowThreshold = 48;

    private void OnTranscriptScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_vm is null || _scroll is null) return;
        RefreshStickyPromptIfMoved(_scroll);
        // 状态只有一个写者：挂上 TranscriptAutoScroll 后由它的 StateChanged 投影（三态比几何更准，
        // 也覆盖「内容变长但用户没动」的情形）。这里只在行为还没挂上（模板未就绪）时用几何兜底，
        // 避免两条路径对同一个 AtBottom 各写一次。
        if (TranscriptAutoScroll.Of(_scroll) is not null) return;
        var remaining = _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height);
        if (remaining < FollowThreshold)
        {
            if (!_vm.AtBottom) _vm.ReportAtBottom(true);
            return;
        }
        // 只有向上滚动才算「离开底部」；内容变长导致的相对位移不改变用户的阅读位置。
        if (e.OffsetDelta.Y < -0.5 && _vm.AtBottom) _vm.ReportAtBottom(false);
    }

    /// <summary>
    /// 粘性提示头：取「首个可见行之前的最后一条用户输入」，滚动到该提示本身时隐藏。
    /// 用已实现容器的位置推首个可见行，提示行本身不在视口里（长回合）也能显示。
    /// </summary>
    private void RefreshStickyPromptIfMoved(ScrollViewer scroll)
    {
        if (!StickyGeometryChanged(scroll.Offset.Y, scroll.Extent.Height, scroll.Viewport.Height,
                _stickyOffset, _stickyExtent, _stickyViewport)) return;
        UpdateStickyPrompt();
    }

    internal static bool StickyGeometryChanged(double offset, double extent, double viewport,
        double lastOffset, double lastExtent, double lastViewport) =>
        AxisChanged(offset, lastOffset) || AxisChanged(extent, lastExtent) || AxisChanged(viewport, lastViewport);

    private static bool AxisChanged(double current, double last) =>
        double.IsNaN(current) || double.IsNaN(last)
            ? !(double.IsNaN(current) && double.IsNaN(last))
            : Math.Abs(current - last) > 0.5;

    private void UpdateStickyPrompt()
    {
        if (_vm is null || _scroll is null || TranscriptList is null) return;
        if (TranscriptList.ItemsSource is not System.Collections.IList rows || rows.Count == 0)
        {
            StickyPrompt.IsVisible = false;
            return;
        }
        var scroll = _scroll;
        _stickyOffset = scroll.Offset.Y;
        _stickyExtent = scroll.Extent.Height;
        _stickyViewport = scroll.Viewport.Height;
        _stickyUpdatesForTest++;

        var firstIndex = int.MaxValue;
        var firstY = 0d;
        if (TranscriptPanel is { } panel)
        {
            foreach (var (index, _, container) in panel.RealizedRowSnapshot)
            {
                if (index < 0 || index >= rows.Count) continue;
                var point = container.TranslatePoint(default, scroll);
                if (point is null || point.Value.Y + container.Bounds.Height <= 1) continue;
                if (index < firstIndex)
                {
                    firstIndex = index;
                    firstY = point.Value.Y;
                }
            }
        }
        else
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (TranscriptList.ContainerFromIndex(i) is not Control container) continue;
                if (!container.IsEffectivelyVisible) continue;
                var point = container.TranslatePoint(default, scroll);
                if (point is null || point.Value.Y + container.Bounds.Height <= 1) continue;
                firstIndex = i;
                firstY = point.Value.Y;
                break;
            }
        }
        if (firstIndex == int.MaxValue)
        {
            StickyPrompt.IsVisible = false;
            return;
        }

        var stickyIndex = -1;
        for (var i = Math.Min(firstIndex, rows.Count - 1); i >= 0; i--)
        {
            if (rows[i] is not UserRow) continue;
            stickyIndex = i;
            break;
        }
        if (stickyIndex < 0 || (stickyIndex == firstIndex && firstY >= -1))
        {
            StickyPrompt.IsVisible = false;
            return;
        }

        var text = StickyText((UserRow)rows[stickyIndex]!);
        if (text.Length == 0)
        {
            StickyPrompt.IsVisible = false;
            return;
        }
        if (!string.Equals(StickyPromptText.Text, text, StringComparison.Ordinal))
            StickyPromptText.Text = text;
        StickyPrompt.IsVisible = true;
    }

    private static string StickyText(UserRow row)
    {
        var text = row.Text;
        if (text.Length == 0) return "";
        var sb = new System.Text.StringBuilder(64);
        var pos = 0;
        for (var lineNo = 0; lineNo < 2 && pos <= text.Length; lineNo++)
        {
            var end = text.IndexOf('\n', pos);
            if (end < 0) end = text.Length;
            var span = text.AsSpan(pos, end - pos);
            if (span.Length > 0 && span[^1] == '\r') span = span[..^1];
            if (span.IndexOf('\r') >= 0)
                AppendStickyPart(sb, span.ToString().Replace("\r", "").AsSpan());
            else
                AppendStickyPart(sb, span);
            if (end >= text.Length || sb.Length > 160) break;
            pos = end + 1;
        }
        var head = sb.ToString();
        return head.Length > 160 ? head[..160] + "…" : head;
    }

    private static void AppendStickyPart(System.Text.StringBuilder sb, ReadOnlySpan<char> span)
    {
        var trimmed = span.Trim();
        if (trimmed.IsEmpty || sb.Length > 160) return;
        if (sb.Length > 0) sb.Append(' ');
        var room = 161 - sb.Length;
        sb.Append(trimmed.Length <= room ? trimmed : trimmed[..room]);
    }

    internal static string StickyTextForTest(UserRow row) => StickyText(row);

    /// <summary>
    /// 跟随行为的三态迁移投影给 VM：只有 browsing 算松开钉底（ChatACP <c>stickToBottom</c>），
    /// 未读浮标 / 「回到底部」按钮都以它为准，避免 VM 与控件各算一套状态。
    /// </summary>
    private void OnTranscriptScrollStateChanged(ScrollViewer host, TranscriptAutoScroll.Mode mode)
    {
        if (_vm is null || !ReferenceEquals(host, _scroll)) return;
        _vm.ReportAtBottom(mode != TranscriptAutoScroll.Mode.Browsing);
    }

    /// <summary>
    /// 用户自己滚了（滚轮 / 导航键 / 拖动超过阈值）：布局锚定立刻让路。
    /// 锚点每 16ms 把偏移写回点击时的位置，不结束时会把用户刚滚到的位置拽回去。
    /// </summary>
    private void OnTranscriptScrollIntent(ScrollViewer host, TranscriptAutoScroll.IntentKind kind)
    {
        if (!ReferenceEquals(host, _scroll)) return;
        EndTranscriptAnchor();
    }

    /// <summary>
    /// 活动会话换了一条（切标签 / 切工作区）：离场会话先收下自己的滚动偏移，再清掉上一条会话的
    /// 文本选区，最后按目标会话的贴底状态恢复会话流。少了这一步，切换后滚动条停在上一块内容的
    /// 位置，选中范围还会指向已经不在屏幕上的行。
    /// </summary>
    private void OnSessionViewChanged(SessionRuntime? runtime)
    {
        if (_scroll is null) return;
        // 离场会话的 AtBottom 已被 ActivateSession 换成目标会话的，偏移也只能在这里补存。
        if (_scrollOwner is { } leaving && !ReferenceEquals(leaving, runtime))
        {
            leaving.ScrollOffset = _scroll.Offset.Y;
            _vm?.Stream.ForgetUnreadPendingFor(leaving);
        }
        _scrollOwner = runtime;
        _transcriptSelection?.Clear();
        // 换会话先隐藏上一条会话的粘性提示头，滚动恢复后再按新视口重算。
        if (StickyPrompt is not null) StickyPrompt.IsVisible = false;
        RestoreTranscriptScroll(runtime);
    }

    /// <summary>按目标会话自己的阅读位置恢复会话流：贴底的重新钉底，浏览中的回到保存的偏移。</summary>
    private void RestoreTranscriptScroll(SessionRuntime? runtime)
    {
        if (StartTrace.Enabled)
            StartTrace.Mark($"scroll.restore.request atBottom={runtime?.AtBottom} offset={runtime?.ScrollOffset:0}");
        // 版面量完再定位：虚拟化面板这一拍的 Extent 还没定，直接写偏移会被夹到 0。
        Dispatcher.UIThread.Post(() =>
        {
            if (_scroll is null || !ReferenceEquals(_scrollOwner, runtime)) return;   // 又切了一次：由后一次恢复
            if (runtime is null || runtime.AtBottom) TranscriptAutoScroll.Rehydrate(_scroll);
            else TranscriptAutoScroll.RestoreBrowsing(_scroll, runtime.ScrollOffset);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 会话流顶部的 Goal/Plan 留白（`MainWindow.axaml` 的 40px Border）随 `HasPlan` 出现或消失时，
    /// 内容在视口上方增减 40px。浏览态按差值等量挪偏移，让正在阅读的行停在原屏幕位置
    /// （与虚拟化测高补偿同一入口）；跟随态交给贴底逻辑自己收敛。
    /// 换会话 / 切工作区也会翻 `HasPlan`，但那边由 `RestoreTranscriptScroll` 自己定位，这里跳过。
    /// </summary>
    private void QueueGoalSpacerShift()
    {
        var visible = _vm?.HasPlan == true;
        if (visible == _goalSpacerVisible) return;
        if (_goalSpacerShiftPending == 0) _goalSpacerOwner = _scrollOwner;
        _goalSpacerShiftPending += visible ? GoalSpacerHeight : -GoalSpacerHeight;
        _goalSpacerVisible = visible;
        LayoutUpdated -= OnGoalSpacerLayoutUpdated;
        LayoutUpdated += OnGoalSpacerLayoutUpdated;
    }

    private void OnGoalSpacerLayoutUpdated(object? sender, EventArgs e)
    {
        LayoutUpdated -= OnGoalSpacerLayoutUpdated;
        var shift = _goalSpacerShiftPending;
        _goalSpacerShiftPending = 0;
        // 同帧换了宿主（换会话）：目标偏移已经在恢复回调里写过，这里不能再挪 40px。
        if (!ReferenceEquals(_scrollOwner, _goalSpacerOwner)) return;
        TranscriptAutoScroll.CompensateContentShift(_scroll, shift);
    }

    private void OnCopyRequested(string text) =>
        Dispatcher.UIThread.Post(() => _ = CopyToClipboardAsync(text));

    /// <summary>最近一次写剪贴板的异常（空串表示成功）；取证读回失败时用它区分「命令没跑」与「剪贴板占用」。</summary>
    internal string LastClipboardError { get; private set; } = "";

    private async Task CopyToClipboardAsync(string text)
    {
        // 剪贴板是跨进程单锁：别的进程短暂占用时 SetTextAsync 会抛 CLIPBRD_E_CANT_OPEN。
        // 重试与服务实现统一走 UiDefaults.CopyPaste（AvaloniaClipboardService 内部按拍重试 6 次）；
        // 全部失败才把错误留在 LastClipboardError 供取证区分，探针可换进程内实现验证写入链路。
        try
        {
            if (await UiDefaults.CopyPaste.TrySetTextAsync(text))
            {
                LastClipboardError = "";
                return;
            }
            LastClipboardError = "Clipboard write failed (retries exhausted)";
        }
        catch (Exception ex)
        {
            LastClipboardError = ex.GetType().Name + ": " + ex.Message;
        }
    }

    // 钉底 / 平滑跟随统一走 Controls.TranscriptAutoScroll（参数对齐 ChatACP useScrollLifecycle.ts）：
    // 48 px 底距、每帧吃掉 25 % 剩余距离、连续 2 帧收敛自停、上滚即 browsing、
    // 动效关闭时瞬时落底。这里只保留「同一轮窗口内合并请求」的批处理。
    private bool _followQueued;
    private bool _followForced;
    private bool _followNewTail;

    private void OnScrollRequested() => QueueFollow(force: true, newTail: false);

    /// <summary>
    /// 「显示更早」真的插入了更早的行：主会话继续使用逐行高度缓存面板，偏移交给头部补行锚点。
    /// <para>
    /// 旧实现会把面板换回系统 <c>VirtualizingStackPanel</c> 再回顶重测，那是为了绕开系统面板
    /// 「已实现行均值」在翻页时的巨大 extent；换成按行缓存的面板后该前提消失，回顶反而会把
    /// 读者从原来的位置拽走。
    /// </para>
    /// </summary>
    private void OnHistoryRevealed()
    {
        var list = TranscriptList;
        var scroll = _scroll;
        if (list is null || scroll is null) return;

        // 指针按下「显示更早」时已经建了 prepend 锚点；程序化触发（探针 / 快捷键）没有按下
        // 事件，就在这里补建同一锚点：以当前 extent 为基线，插入后测出的增量同量补到偏移上。
        if (!_anchorActive || !_anchorPrepend)
        {
            if (_anchorActive) EndTranscriptAnchor();
            BeginTranscriptAnchor(null, prepend: true);
        }
        scroll.UpdateLayout();
    }

    /// <summary>流式追加：只在跟随态滚动；浏览位置不动（未读浮标负责提示）。</summary>
    private void OnFollowRequested()
    {
        if (_vm is null || !_vm.AtBottom) return;
        QueueFollow(force: false, newTail: false);
    }

    /// <summary>新尾行（新气泡 / 工具卡 / 计划卡）：同样只在跟随态滚，但按 12 帧门槛追。</summary>
    private void OnNewTailRequested()
    {
        if (_vm is null || !_vm.AtBottom) return;
        QueueFollow(force: false, newTail: true);
    }

    /// <summary>
    /// 同一轮窗口内合并成一个跟随请求：批量入列（一次 200 行）会连发几百个「滚到底」。
    /// 跟随压到 Background：让排队的实排先跑完再改偏移——若先跳到新底部再实排，
    /// 虚拟化面板要在同一拍里首次实现整页新行（实测 63–110 ms）。强制回到底部仍走 Normal。
    /// 同一轮里既有流式分片又有新尾行时按更强的 12 帧门槛走。
    /// </summary>
    private void QueueFollow(bool force, bool newTail)
    {
        if (StartTrace.Enabled)
            StartTrace.Mark($"follow.queue force={force} tail={newTail} atBottom={_vm?.AtBottom} " +
                             $"state={TranscriptAutoScroll.Of(_scroll)?.State}");
        _followForced |= force;
        _followNewTail |= newTail;
        if (_followQueued) return;
        _followQueued = true;
        var priority = force ? DispatcherPriority.Normal : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            _followQueued = false;
            var forced = _followForced;
            var tail = _followNewTail;
            _followForced = false;
            _followNewTail = false;
            if (_scroll is null) return;
            if (forced) TranscriptAutoScroll.Follow(_scroll);
            else if (tail) TranscriptAutoScroll.NotifyNewTail(_scroll);
            else TranscriptAutoScroll.NotifyStreaming(_scroll);
        }, priority);
    }

    private Grid? _appShell;

    /// <summary>
    /// 中缝拖动的读写路径诊断：设置 <c>COAX_LAYOUT_TRACE=&lt;文件&gt;</c> 时逐行记
    /// 「按下 / 松手 / 丢失捕获 / 采纳 / 落列」与实际列宽，用来回答「松手为什么弹回」。
    /// 未设置时每次调用只是一次字段判空。
    /// </summary>
    private static readonly string? LayoutTracePath = ReadLayoutTracePath();
    private static readonly object LayoutTraceGate = new();

    private static string? ReadLayoutTracePath()
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("COAX_LAYOUT_TRACE");
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static void TraceLayout(string text)
    {
        if (LayoutTracePath is null) return;
        var line = $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}";
        lock (LayoutTraceGate)
        {
            try { File.AppendAllText(LayoutTracePath, line); }
            catch { /* 诊断文件不可写不影响布局 */ }
        }
    }

    private double _detailsWidth = 720;
    private double _sidebarWidth = SidebarDefault;
    private TranslateTransform? _sidebarSlide;
    private bool _sidebarAnimating;
    private double _lastSidebarAnimMs;
    private Window? _detailsWindow;
    private bool _detailsDetached;
    /// <summary>中缝正在被拖：只有拖动造成的列宽变化才采纳为偏好（见 AdoptDetailsWidthFromLayout）。</summary>
    private bool _detailsDragging;
    private double _effectiveDetailsWidth = 720;
    // 上一次 ApplyLayoutColumns 写下去的列宽 / 当时的窗口宽：用来判断
    // 「列宽变了而窗口没变」= 用户拖了中缝，从而把新宽度采纳为偏好。
    private double _appliedDetailsWidth = -1;
    private double _appliedWindowWidth = -1;
    /// <summary>PF4：上一次实际应用的布局签名；相同入参的重复调用只收敛不重写。</summary>
    private LayoutSignature? _appliedLayoutSignature;

    /// <summary>列宽应用的全部可观察入参（窗口宽 / 三列 / 最大化 / 覆盖层 / 折叠态 / 顶层页）。</summary>
    private readonly record struct LayoutSignature(double Width, double Sidebar, double Details, double DetailsMax,
        bool Maximized, bool Overlay, double SidebarPreference, bool Collapsed, bool Narrow, bool NarrowExpanded,
        bool MainPanelActive);
    /// <summary>当前手势里 LayoutUpdated 采纳过多少次列宽（松手提交时一次性写进 trace）。</summary>
    private int _dragFrames;

    /// <summary>上一次提交的 details 列宽：松手与丢失捕获重复触发时用它去重。</summary>
    private double _lastCommittedDetailsWidth = double.NaN;
    private bool _narrowExpanded;
    // 窄右栏自动收起工作台导航后，用户从窄轨点「展开导航」表示这次要盖过自动位；
    // 右栏重新拉到 640 以上才复位，否则下一次 ApplyLayoutColumns 会把他刚展开的导航再收回去。
    private bool _navAutoSuppressed;
    // 切工作区恢复状态时，重排列合并成一拍（见 QueueLayoutRestore）。
    private bool _layoutRestoreQueued;
    // 揭幕后把首刀切换的冷路径空跑一次（见 QueueSwitchPrewarm）。
    private bool _switchPrewarmed;
    // 热切换的 no-GC 预占是「便宜才做」：高堆或上次预占过贵时让路，避免阻塞收集压在切换关键路径上。
    private const long NoGcHeapLimitBytes = 256L * 1024 * 1024;
    private const double NoGcCostLimitMs = 4;
    private const int NoGcCooldownSwitches = 20;
    private int _noGcCooldown;
    private double _noGcLastCostMs;

    private const double RailWidth = 56;
    /// <summary>侧栏内容的最小宽度（dsh 的会话行 264）。展开态这一列直接是内容，图标 rail 不再常驻。</summary>
    private const double SidebarContentMin = 264;
    private const double SidebarMin = SidebarContentMin;
    /// <summary>侧栏默认宽度（dsh 实测 280）；面板行 264 + 两侧各 8。</summary>
    private const double SidebarDefault = 280;
    /// <summary>窄窗下的侧栏上限；宽窗按窗口宽度求值（见 <see cref="SidebarMaxFor"/>）。</summary>
    private const double SidebarMaxFloor = 420;
    /// <summary>侧栏在宽屏下的绝对上限，避免 4K 全屏把中栏挤成一条。</summary>
    private const double SidebarMaxCeiling = 720;
    /// <summary>拖过这个宽度就收起为 rail（拖动中允许越过，释放即折叠）。</summary>
    private const double SidebarCollapseBelow = 140;
    /// <summary>中栏最小宽度：右栏打开时先由 details 让位，中栏保底到这里（dsh 的 400）。</summary>
    private const double CenterMin = 400;
    /// <summary>details 打开时的列下限：够放页签条（5 颗 × 30）+ 窗口钮（144）。</summary>
    private const double DetailsMin = 300;
    /// <summary>details 的默认宽度（双击中缝回到这里）：与 dsh 右栏同宽，容得下文件树 + 查看器。</summary>
    private const double DetailsDefault = 720;
    /// <summary>输入卡的最大宽度基数：dsh 安装版在宽栏里封顶 952（正文列 920 + 两侧各 16），居中显示。</summary>
    private const double ComposerMaxWidthBase = 952;
    /// <summary>会话流正文列的最大宽度基数：dsh 安装版实测 920；输入卡比它宽 32（两侧各 16）。</summary>
    private const double ChatColumnMaxWidthBase = 920;
    /// <summary>输入卡与中栏左右缘的留白基数（16 + 16）。</summary>
    private const double ComposerSideInsetBase = 32;
    /// <summary>
    /// 内容列随系统「文字大小」一起放大：Chromium（dsh）把 Windows 的 125% 文字缩放当成
    /// 设备缩放系数，整列排版放大 1.25（920 CSS 列 → 1150 物理 px、16px 字 → 20px）。
    /// COAX 的 Avalonia RenderScaling 仍是 1.0、只放大字号，列宽与留白必须按同一系数跟随，
    /// 否则同一块最大化屏幕上 COAX 的列会比 dsh 窄一截（952 vs 1150 物理 px）。
    /// </summary>
    private static double WidthZoom => TextScale.Factor;
    private static double ComposerMaxWidth => ComposerMaxWidthBase * WidthZoom;
    private static double ChatColumnMaxWidth => ChatColumnMaxWidthBase * WidthZoom;
    private static double ComposerSideInset => ComposerSideInsetBase * WidthZoom;
    /// <summary>输入卡窄于这个宽度就收掉工具条的微标签（只留下拉）。</summary>
    private const double CompactComposerBelow = 520;
    /// <summary>拖过这个宽度就整列收起（子树保持挂载）。</summary>
    private const double DetailsCollapseBelow = 240;
    private const double SplitterWidth = 4;
    /// <summary>文件面板树列的可拖范围（下拉到 View 里由 ApplyFilesTreeWidth 再按右栏宽收紧）。</summary>
    private const double FilesTreeMin = 180;
    private const double FilesTreeMax = 560;
    /// <summary>文件查看器列的保底宽：树列让不出的部分由它承接。</summary>
    private const double FilesViewerMin = 240;
    private const double AutoCollapseBelow = 1024;

    /// <summary>侧栏上限按窗口求值：宽屏最多 720，同时保证中栏至少 <see cref="CenterMin"/>。</summary>
    private static double SidebarMaxFor(double width, double details) =>
        Math.Min(SidebarMaxCeiling,
            Math.Max(SidebarMaxFloor, width - CenterMin - details - SplitterWidth));

}
