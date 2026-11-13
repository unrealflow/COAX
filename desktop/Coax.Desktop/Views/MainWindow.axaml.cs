using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    private ScrollViewer? _scroll;
    private TabControl? _workbenchTabs;
    private MainWindowViewModel? _vm;
    private bool _shutdownStarted;

    // 窗口缩放取证用：无边框窗口只有真实鼠标按下才会进入 Win32 缩放循环。
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) SyncResizeHandles();
        };
        PositionChanged += (_, _) => TraceTitlebar($"position {Position}");
        DataContextChanged += (_, _) => Hook();
        Opened += (_, _) =>
        {
            Hook();
            // 启动目录即工作区：记进「最近工作区」，下次可直接从文件菜单打开。
            WorkspaceLauncher.Remember(_vm?.Cwd);
        };
        // 窗口缩放后浮层要对位；壁纸视口由两层壁纸各自的 SizeChanged 驱动（见 HookWallpapers）。
        SizeChanged += (_, _) =>
        {
            PlaceFlyouts();
            SyncNarrowChrome();
        };
        Opened += async (_, _) => await CaptureEvidenceAsync();
        Closing += OnClosing;
    }

    // ─────────────── 界面取证（--shot）：逐页签渲染 PNG ───────────────

    // WALLPAPER-VIEWPORTS: 按层各自 SizeChanged 驱动。

    private void HookWallpapers()
    {
        if (_vm is null) return;
        if (this.FindControl<Border>("ChatWallpaperLayer") is { } chat)
        {
            chat.SizeChanged -= OnChatLayerSized;
            chat.SizeChanged += OnChatLayerSized;
            _vm.UpdateChatWallpaperGeometry(chat.Bounds.Size);
        }
        if (this.FindControl<Border>("MainWallpaperLayer") is { } main)
        {
            main.SizeChanged -= OnMainLayerSized;
            main.SizeChanged += OnMainLayerSized;
            _vm.UpdateMainWallpaperGeometry(main.Bounds.Size);
        }
    }

    private void OnChatLayerSized(object? sender, SizeChangedEventArgs e) =>
        _vm?.UpdateChatWallpaperGeometry(e.NewSize);

    private void OnMainLayerSized(object? sender, SizeChangedEventArgs e) =>
        _vm?.UpdateMainWallpaperGeometry(e.NewSize);

    // 主区四个面板共用同一份 workersUiTheme 主题包字典；换主题（WorkersResources 变化）时重挂。
    // 注意：Avalonia 的 ResourceDictionary 只允许一个 Owner，四份挂载要各自克隆。
    private void ApplyWorkersResources(MainWindowViewModel vm)
    {
        if (vm.WorkersResources is ResourceDictionary res)
        {
            foreach (var name in new[] { "FilesPane", "TerminalPane", "InspectorPane", "WorkbenchPane" })
            {
                if (this.FindControl<Border>(name) is { } pane) pane.Resources = (IResourceDictionary)CloneResources(res);
            }
        }
    }

    private static IResourceProvider CloneResources(IResourceProvider src)
    {
        if (src is ResourceDictionary rd)
        {
            var dst = new ResourceDictionary();
            foreach (var (key, value) in rd) dst[key] = value;
            foreach (var merged in rd.MergedDictionaries) dst.MergedDictionaries.Add(CloneResources(merged));
            return dst;
        }
        return src;
    }

    // TITLEBAR: 系统 chrome 关闭后的拖拽 / 双击最大化 / 三钮。

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    // 页头空白区按住可拖动窗口；指在 Button/ComboBox/TextBox 上时交给控件（快捷键 / 下拉 / 输入优先）。
    //
    // TITLEBAR-GESTURE：按下瞬间不立刻起拖 —— Win32 的模态移动循环会把第一次释放和第二次按压
    // 一并吞掉，Avalonia 的 DoubleTapped 就永远凑不齐。以前用「固定等 220ms 再起拖」，代价是
    // 每次拖窗口都有肉眼可见的起步延迟。现在改成「位移超过 4px 才起拖」：
    // 双击不位移 → 不进移动循环，DoubleTapped 照常触发；要拖时手指一动就进入窗口移动循环，没有等待。
    private Point? _headerPressPoint;
    private PointerPressedEventArgs? _headerDragArgs;

    /// <summary>标题栏手势诊断口：<c>COAX_TITLEBAR_TRACE=&lt;文件&gt;</c> 时逐行记录按下 / 起拖 / 释放时刻。</summary>
    private static void TraceTitlebar(string message)
    {
        var path = Environment.GetEnvironmentVariable("COAX_TITLEBAR_TRACE");
        if (string.IsNullOrEmpty(path)) return;
        try { File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {message}\n"); }
        catch { /* 诊断日志失败不影响手势 */ }
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _headerPressPoint = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (HitInteractiveControl(e.Source as Visual)) return;
        if (e.ClickCount >= 2) return; // 双击交给 OnHeaderDoubleTapped 切换最大化 / 还原。
        _headerPressPoint = e.GetPosition(this);
        _headerDragArgs = e;
        TraceTitlebar($"press cc={e.ClickCount} at={_headerPressPoint}");
    }

    private void OnHeaderPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_headerPressPoint is not { } start || _headerDragArgs is not { } pressArgs) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _headerPressPoint = null;
            _headerDragArgs = null;
            return;
        }
        var now = e.GetPosition(this);
        if (Math.Abs(now.X - start.X) < 4 && Math.Abs(now.Y - start.Y) < 4) return;

        _headerPressPoint = null;
        _headerDragArgs = null;
        TraceTitlebar($"drag-start from={start} now={now}");
        // 默认走 Window.BeginMoveDrag（实测起拖 32ms、双击仍走 DoubleTapped）。
        // COAX_TITLEBAR_DRAG=native 可切到 Win32 标题栏循环（供对比手感），该分支尚未实测。
        if (string.Equals(Environment.GetEnvironmentVariable("COAX_TITLEBAR_DRAG"), "native", StringComparison.OrdinalIgnoreCase))
        {
            BeginNativeWindowMove();
        }
        else
        {
            try { BeginMoveDrag(pressArgs); }
            catch { /* 指针已释放：移动循环未建立 */ }
        }
        TraceTitlebar("drag-end");
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;

    /// <summary>
    /// 直接向系统要标题栏移动循环：进入后由 DefWindowProc 跟手移动窗口，
    /// 双击 / 贴边 / 最大化拖动还原都由系统处理。调用期间 UI 线程在原生循环里，
    /// 与 VS Code 的 app-region 拖动同一条路径。
    /// </summary>
    private void BeginNativeWindowMove()
    {
        var handle = TryGetPlatformHandle();
        if (handle is null || handle.Handle == IntPtr.Zero) return;
        ReleaseCapture();
        SendMessage(handle.Handle, WmNcLButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
    }

    private void OnHeaderPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_headerPressPoint is not null) TraceTitlebar($"release at={e.GetPosition(this)}");
        _headerPressPoint = null;
        _headerDragArgs = null;
    }


    /// <summary>最大化时隐藏缩放边的命中与光标反馈；普通态恢复。</summary>
    private void SyncResizeHandles()
    {
        if (this.FindControl<Panel>("ResizeHandles") is { } handles)
            handles.IsHitTestVisible = WindowState == WindowState.Normal;
    }

    /// <summary>窗口收窄时收起额度胶囊，把页头宽度让给主区页签；窗口按钮始终保留。</summary>
    private void SyncNarrowChrome()
    {
        if (this.FindControl<Border>("UsagePill") is { } pill)
            pill.IsVisible = Bounds.Width >= 1340;
    }

    /// <summary>
    /// 自绘缩放边：无边框窗口没有原生 WS_THICKFRAME，按下边条时显式进入 Win32 缩放循环。
    /// 边条只覆盖窗口最外 5px（角 10px），不参与内容命中。
    /// </summary>
    private void OnResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Program.ShotDirectory is { Length: > 0 } shotDir)
        {
            try
            {
                File.AppendAllText(Path.Combine(shotDir, "41d-resize-events.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} tag={(sender as Control)?.Tag} state={WindowState} " +
                    $"left={e.GetCurrentPoint(this).Properties.IsLeftButtonPressed}\n");
            }
            catch (Exception) { /* 取证日志失败不影响缩放 */ }
        }
        if (WindowState != WindowState.Normal) return;
        if (sender is not Control { Tag: string edgeName } ||
            !Enum.TryParse<WindowEdge>(edgeName, out var edge)) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        try { BeginResizeDrag(edge, e); }
        catch { /* 指针已释放：缩放循环未建立 */ }
    }

    private void OnHeaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        TraceTitlebar("doubletapped");
        if (HitInteractiveControl(e.Source as Visual)) return;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private static bool HitInteractiveControl(Visual? source)
    {
        while (source is not null && source is not MainWindow)
        {
            if (source is Button or ComboBox or TextBox or Menu or MenuItem) return true;
            source = source.GetVisualParent();
        }
        return false;
    }

    // ───────────────── 文件菜单：打开工作区 / 最近工作区 ─────────────────

    private async void OnOpenWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "打开工作区",
                AllowMultiple = false,
            });
            var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(path)) return;
            OpenWorkspaceInNewWindow(path);
        }
        catch (Exception ex)
        {
            _vm?.NoteUi("选择工作区失败：" + ex.Message);
        }
    }

    /// <summary>「最近工作区」子菜单在展开时重建：清单可能被另一个 Coax 窗口改过。</summary>
    private void OnRecentSubmenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem root) return;
        root.Items.Clear();
        var recent = WorkspaceLauncher.Recent();
        if (recent.Count == 0)
        {
            root.Items.Add(new MenuItem { Header = "（暂无）", IsEnabled = false });
            return;
        }
        foreach (var path in recent)
        {
            var item = new MenuItem { Header = RecentWorkspaceHeader(path) };
            ToolTip.SetTip(item, path);
            var target = path;
            item.Click += (_, _) => OpenWorkspaceInNewWindow(target);
            root.Items.Add(item);
        }
    }

    /// <summary>菜单行：末级目录名 + 弱化的完整路径（路径过长时省略，完整值在悬停提示里）。</summary>
    private static Control RecentWorkspaceHeader(string path)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new TextBlock
        {
            Text = WorkspaceLauncher.DisplayName(path),
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = path,
            FontSize = 11,
            Opacity = 0.55,
            MaxWidth = 280,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }

    private void OpenWorkspaceInNewWindow(string path)
    {
        var full = WorkspaceLauncher.Normalize(path);
        if (full is null)
        {
            _vm?.NoteUi("工作区不存在：" + path);
            return;
        }
        WorkspaceLauncher.Remember(full);
        if (WorkspaceLauncher.TryOpenNewWindow(full, out var error))
            _vm?.NoteUi("已在新窗口打开工作区：" + full);
        else
            _vm?.NoteUi("打开工作区失败：" + error);
    }

    /// <summary>
    /// 取证模式：等待 <c>--shot-wait</c> 秒（外部探针可先经 MCP 造状态），
    /// 然后把会话主界面与工作台每个页签各渲染一张 PNG 落到 <c>--shot</c> 目录。
    /// </summary>
    private async Task CaptureEvidenceAsync()
    {
        if (Program.ShotDirectory is not { Length: > 0 } dir) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, Program.ShotWaitSeconds)));
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Directory.CreateDirectory(dir);
                _vm?.NoteUi("界面取证开始：" + dir);
            });

            await ShotAsync(dir, "00-main");
            await DumpTreeAsync(dir, "00-main");
            await DumpStylesAsync(dir, "00-main");

            // 造态：复制首条助手消息（触发 .msg-copy.copied + toast），再截一张。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var row = _vm?.DisplayRows.OfType<AssistantRow>().FirstOrDefault();
                if (row is not null && _vm is not null)
                {
                    _vm.CopyMessageCommand.Execute(row);
                    _vm.ReportAtBottom(false);
                }
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00b-copy-toast");
            await DumpTreeAsync(dir, "00b-copy-toast");
            await DumpStylesAsync(dir, "00b-copy-toast");
            // 提问表单（nx `.card.elicitation-card`）：mock agent 的两字段 form 会停在第 5 步等作答
            // （取证跑用 `--auto-elicit` 把自动提交推迟到取证之后），逐题截图核对题号点 / 进度胶囊 / 选项态。
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.ReportAtBottom(false));
            await Task.Delay(300);
            await ShotAsync(dir, "00c-elicit-q1");
            await DumpTreeAsync(dir, "00c-elicit-q1");
            await DumpStylesAsync(dir, "00c-elicit-q1");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault() is { } card)
                {
                    card.GoToCommand.Execute(1);
                }
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00d-elicit-q2");
            await DumpTreeAsync(dir, "00d-elicit-q2");
            await DumpStylesAsync(dir, "00d-elicit-q2");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault() is not { } card) return;
                var field = card.Fields.ElementAtOrDefault(card.CurrentIndex);
                field?.ChooseCommand.Execute(field.Options.ElementAtOrDefault(1));
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00e-elicit-option");
            await DumpTreeAsync(dir, "00e-elicit-option");
            await DumpStylesAsync(dir, "00e-elicit-option");

            await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault()?.PrevCommand.Execute(null));
            await Task.Delay(300);
            await ShotAsync(dir, "00f-elicit-answered");
            await DumpTreeAsync(dir, "00f-elicit-answered");
            await DumpStylesAsync(dir, "00f-elicit-answered");

            // 工具批（nx `.tool-row--batch`）：连续同类工具合并成一行，折叠态与展开态各留一份证据。
            var batchRows = new List<ToolBatchRow>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is not null) batchRows.AddRange(_vm.DisplayRows.OfType<ToolBatchRow>());
            });
            var batchShots = new[]
            {
                ("00g-tool-batch", 0, false), ("00h-tool-batch-open", 0, true),
                ("00i-exec-batch", 1, true),
            };
            foreach (var (shotName, index, open) in batchShots)
            {
                if (index >= batchRows.Count) continue;
                var target = batchRows[index];
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    target.IsOpen = open;
                    ScrollRowIntoView(target);
                });
                await Task.Delay(400);
                await ShotAsync(dir, shotName);
                await DumpTreeAsync(dir, shotName);
                await DumpStylesAsync(dir, shotName);
            }

            await Dispatcher.UIThread.InvokeAsync(() => _vm?.ReportAtBottom(true));
            if (_vm is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => _vm.WorkbenchOpen = true);

                // 造态（仅 --shot 路径）：起两个 mock worker（designer / developer，零额度），
                // 让左栏的 duty 药丸 / 头像 / 状态珠 / duty 徽标 / 选中色轨都有真实数据。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkerLabel = "UI 取证";
                    _vm.WorkerPrompt = "UI 取证用提示";
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CreateWorkerCommand.Execute(null));
                await Task.Delay(2500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.PickDutyCommand.Execute("developer"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CreateWorkerCommand.Execute(null));
                await Task.Delay(2500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.PickDutyCommand.Execute("designer"));

                // 造 workflow 运行态（引擎派发给 mock agent，零额度）：「运行中」与「已停止」两态各留一份证据。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.RefreshWorkflowsCommand.Execute(null);
                    _vm.SelectedWorkflow = _vm.Workflows.FirstOrDefault();
                    _vm.WorkbenchTab = 0;
                    // 右栏主视图切到 workflow 编辑器（nx `setMainMode("editor")`）。
                    _vm.WorkflowMainMode = true;
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.RunWorkflowCommand.Execute(null));
                await Task.Delay(4000);
                await ShotAsync(dir, "01b-wf-running");
                await DumpTreeAsync(dir, "01b-wf-running");
                await DumpStylesAsync(dir, "01b-wf-running");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.StopWorkflowCommand.Execute(null));
                await Task.Delay(1500);
                await ShotAsync(dir, "01c-wf-stopped");
                await DumpTreeAsync(dir, "01c-wf-stopped");
                await DumpStylesAsync(dir, "01c-wf-stopped");

                var tabs = 0;
                await Dispatcher.UIThread.InvokeAsync(() => tabs = _workbenchTabs?.ItemCount ?? 0);
                for (var i = 0; i < tabs; i++)
                {
                    var index = i;
                    var name = "tab";
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _vm.WorkbenchTab = index;
                        name = (_workbenchTabs?.ContainerFromIndex(index) as TabItem)?.Header?.ToString() ?? $"tab{index}";
                        // 取证前置：等价于手点该页签上的按钮，把内容造出来（仅 --shot 路径）。
                        switch (index)
                        {
                            case 0:
                                _vm.RefreshWorkersCommand.Execute(null);
                                _vm.RefreshWorkflowsCommand.Execute(null);
                                break;
                            case 1:
                                _vm.WciQuery = "GrokSession";
                                _vm.WciSearchCommand.Execute(null);
                                _vm.WciOutlineCommand.Execute(null);
                                break;
                            case 3:
                                _vm.VpnPanel.RefreshCommand.Execute(null);
                                break;
                            case 4:
                                _vm.AutomationPanel.RefreshAutoContinue();
                                _vm.AutomationPanel.ReloadTasksCommand.Execute(null);
                                _vm.AutomationPanel.GitSnapshotCommand.Execute(null);
                                break;
                        }
                    });
                    await Task.Delay(420);
                    var shotName = $"{index + 1:00}-{Sanitize(name)}";
                    await ShotAsync(dir, shotName);
                    await DumpTreeAsync(dir, shotName);
                    await DumpStylesAsync(dir, shotName);
                }
                // 「新建 Worker」弹层（nx `Gs` portal）：等价于手点导航栏那枚主键，
                // 取证弹层的落点（按钮下 6px、右缘对齐、min-width 280）与各字段类名。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkbenchOpen = true;
                    _vm.WorkbenchTab = 0;
                    _vm.CreateForceNew = false;
                    _vm.ToggleCreateWorkerCommand.Execute(null);
                });
                await Task.Delay(420);
                await ShotAsync(dir, "00m-create-worker-popover");
                await DumpTreeAsync(dir, "00m-create-worker-popover");
                await DumpStylesAsync(dir, "00m-create-worker-popover");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CloseCreateWorkerCommand.Execute(null));
                await Task.Delay(200);

                // worker 会话标签页（nx `.ch-row2` / `.session-tabs` / `.session-tab`）：
                // 选中 worker → 列出它的 ACP 会话 → 新开一个会话 → 焦点切回第一个。
                // 选 worker 会把右栏切到会话视图，所以下面几拍同时取证会话流。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkbenchOpen = true;
                    _vm.WorkbenchTab = 0;
                    _vm.SelectWorkerCommand.Execute(_vm.Workers.FirstOrDefault());
                });
                await Task.Delay(700);
                await ShotAsync(dir, "00j-session-tabs");
                await DumpTreeAsync(dir, "00j-session-tabs");
                await DumpStylesAsync(dir, "00j-session-tabs");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.NewWorkerProcessTabCommand.Execute(null));
                await Task.Delay(2000);
                await ShotAsync(dir, "00k-session-tabs-new");
                await DumpTreeAsync(dir, "00k-session-tabs-new");
                await DumpStylesAsync(dir, "00k-session-tabs-new");

                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.FocusWorkerSessionCommand.Execute(_vm.WorkerSessionTabs.FirstOrDefault()));
                await Task.Delay(500);
                await ShotAsync(dir, "00l-session-tab-focus");
                await DumpTreeAsync(dir, "00l-session-tab-focus");
                await DumpStylesAsync(dir, "00l-session-tab-focus");

                // worker 会话流（nx `.worker-view`：头 → 标签 → transcript → composer）：
                // 给焦点会话发一条（mock，零额度）→ 让 transcript 长出思考/计划/工具/回复行；
                // 再切到空会话看 `.empty-state`，最后切回来确认真是按会话分流。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkerPrompt = "UI 取证：跑一个 mock 回合";
                    _vm.SendWorkerCommand.Execute(null);
                });
                await Task.Delay(4000);
                await ShotAsync(dir, "00m-worker-transcript");
                await DumpTreeAsync(dir, "00m-worker-transcript");
                await DumpStylesAsync(dir, "00m-worker-transcript");

                // 切到空会话看 `.empty-state`，再切回原会话确认真是按会话分流。
                // 注意：焦点切换会重建标签集合，所以要先把原标签对象留住。
                WorkerSessionTabRow? transcriptTab = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    transcriptTab = _vm.WorkerSessionTabs.FirstOrDefault(t => t.IsActive);
                    _vm.FocusWorkerSessionCommand.Execute(_vm.WorkerSessionTabs.FirstOrDefault(t => !t.IsActive));
                });
                await Task.Delay(700);
                await ShotAsync(dir, "00n-worker-session-empty");
                await DumpTreeAsync(dir, "00n-worker-session-empty");
                await DumpStylesAsync(dir, "00n-worker-session-empty");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.FocusWorkerSessionCommand.Execute(transcriptTab));
                await Task.Delay(700);
                await ShotAsync(dir, "00o-worker-session-back");
                await DumpTreeAsync(dir, "00o-worker-session-back");
                await DumpStylesAsync(dir, "00o-worker-session-back");

                // worker 头 ⋮ 菜单（nx `.ch-menu`）：
                // 会话历史 / 导出 Markdown / 新建对话 / 复制当前会话 / ─ /
                // 等待下一个通知 / 停止进程 / 删除 Worker。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.ToggleWorkerMenuCommand.Execute(null));
                await Task.Delay(420);
                await ShotAsync(dir, "00r-worker-head-menu");
                await DumpTreeAsync(dir, "00r-worker-head-menu");
                await DumpStylesAsync(dir, "00r-worker-head-menu");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CloseWorkerMenuCommand.Execute(null));
                await Task.Delay(250);

                // A22：worker 头 `.notify-select` 三态语义——Primary / Next / 关闭；切换要落到 WorkerPool，
                // 并回写到列表行的 P/N 徽标（merged duty 下 Next 置灰）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var worker = _vm.SelectedWorker;
                    var options = _vm.WorkerNotifyOptions.ToList();
                    var before = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var badgeBefore = worker is null
                        ? "<no-worker>"
                        : _vm.Workers.FirstOrDefault(w => w.Id == worker.Id)?.NotifyBadgeText ?? "<none>";
                    var next = options.FirstOrDefault(o => o.Value == "next");
                    _vm.SelectedWorkerNotify = next;
                    var row = worker is null ? null : _vm.Workers.FirstOrDefault(w => w.Id == worker.Id);
                    var afterNext = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var rowModeNext = row?.NotifyMode ?? "<none>";
                    var badgeNext = row?.NotifyBadgeText ?? "<none>";
                    var primary = options.FirstOrDefault(o => o.Value == "primary");
                    _vm.SelectedWorkerNotify = primary;
                    var afterRestore = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var rowModeRestore = (_vm.SelectedWorker is null
                        ? null
                        : _vm.Workers.FirstOrDefault(w => w.Id == worker!.Id))?.NotifyMode ?? "<none>";
                    File.WriteAllText(Path.Combine(dir, "00r-worker-notify.probe.txt"),
                        $"worker={worker?.Id ?? "<none>"}\n" +
                        $"options={options.Count}:{string.Join(",", options.Select(o => $"{o.Label}={o.Value}:{(o.Enabled ? "on" : "off")}"))}\n" +
                        $"before={before}\nbadgeBefore={badgeBefore}\n" +
                        $"afterNext={afterNext}\nrowModeNext={rowModeNext}\nbadgeNext={badgeNext}\n" +
                        $"afterRestore={afterRestore}\nrowModeRestore={rowModeRestore}\n" +
                        $"assert={((options.Count == 3 && afterNext == "next" && rowModeNext == "next" && badgeNext == "N"
                                  && afterRestore == "primary" && rowModeRestore == "primary") ? "OK" : "FAIL")}\n");
                });

                // 头部的模型下拉（nx `.worker-head .ch-select`）：切到最后一个候选，
                // 走 ACP `session/set_model`（mock 会回 `_x.ai/session_notification` + model_changed）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.SelectedWorkerModel = _vm.WorkerModelOptions.LastOrDefault());
                await Task.Delay(900);
                await ShotAsync(dir, "00p-worker-model-switch");
                await DumpTreeAsync(dir, "00p-worker-model-switch");
                await DumpStylesAsync(dir, "00p-worker-model-switch");

                // 清掉选中：`.worker-head` 整体不渲染（nx 没有选中会话就没有头）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.SelectedWorker = null);
                await Task.Delay(400);
                await ShotAsync(dir, "00q-worker-head-none");
                await DumpTreeAsync(dir, "00q-worker-head-none");
                await DumpStylesAsync(dir, "00q-worker-head-none");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.WorkbenchOpen = false);

                // Inspector（nx `#ins-root` / `.ins-*`）：通道导航 + 详情卡 + 用量条 + 时间线 + 状态点。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InspectorOpen = true);
                await Task.Delay(600);
                await Task.Delay(350);
                await ShotAsync(dir, "06-ins-empty");
                await DumpTreeAsync(dir, "06-ins-empty");
                await DumpStylesAsync(dir, "06-ins-empty");

                // 造态：逐通道点火（mock worker 有真实报文流，主会话有 autorun 回合的报文）。
                var insPicks = new[]
                {
                    ("07-ins-worker", "worker"), ("08-ins-session", "session"), ("09-ins-log", "app"),
                };
                foreach (var (shotName, kind) in insPicks)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => _vm.SelectInsChannelCommand.Execute(
                        _vm.InsChannels.FirstOrDefault(c => c.Kind == kind)));
                    await Task.Delay(350);
                    await ShotAsync(dir, shotName);
                    await DumpTreeAsync(dir, shotName);
                    await DumpStylesAsync(dir, shotName);
                }
                // 空通道：清掉当前通道的报文，让 `.ins-timeline-empty` 与底部反馈都可取证。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.ClearInsChannelCommand.Execute(null));
                await Task.Delay(300);
                await ShotAsync(dir, "10-ins-cleared");
                await DumpTreeAsync(dir, "10-ins-cleared");
                await DumpStylesAsync(dir, "10-ins-cleared");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InspectorOpen = false);

                // ── 主区面板取证：文件栏（树 + 查看器）/ 终端 / Diff 文件列表 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 幂等打开：无条件 Toggle 会在「已打开」时反把侧栏关掉（取证曾因此拍到隐形查看器）。
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileTree.RefreshCommand.Execute(null); // LoadRoots + Git 状态
                });
                await Task.Delay(500);
                await ShotAsync(dir, "11-filetree");
                await DumpTreeAsync(dir, "11-filetree");
                await DumpStylesAsync(dir, "11-filetree");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 固定开一个含大量关键字的 .cs，保证代码高亮取证可复现；
                    // 找不到再退回「第一个 .cs」/「第一个文件」。
                    var pinned = Path.Combine(_vm.Cwd, "desktop", "Coax.Desktop", "Services", "TerminalHost.cs");
                    var probe = (File.Exists(pinned) ? pinned : null)
                        ?? _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir && r.FullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))?.FullPath
                        ?? _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir)?.FullPath;
                    if (probe is not null) _vm.FileViewer.Open(probe);
                    File.WriteAllText(Path.Combine(dir, "12-fileviewer.probe.txt"),
                        $"path={probe}\nkind={_vm.FileViewer.Kind}\nlines={_vm.FileViewer.Lines.Count}\n" +
                        $"tokens={_vm.FileViewer.Lines.Sum(l => l.Tokens.Count)}\n" +
                        $"keywords={_vm.FileViewer.Lines.Sum(l => l.Tokens.Count(t => t.IsKeyword))}\n" +
                        $"showText={_vm.FileViewer.ShowText} showMd={_vm.FileViewer.ShowMarkdown}\n" +
                        $"showFiles={_vm.ShowFilesPanel}\n" +
                        "viewers=" + string.Join("; ", this.GetVisualDescendants()
                            .OfType<Views.FileViewerPanel>()
                            .SelectMany(p => p.GetVisualDescendants().OfType<ScrollViewer>())
                            .Select(sv => $"{sv.Bounds} vis={sv.IsVisible} eff={sv.IsEffectivelyVisible}")) + "\n");
                });
                await Task.Delay(400);
                await ShotAsync(dir, "12-fileviewer");
                await DumpTreeAsync(dir, "12-fileviewer");
                await DumpStylesAsync(dir, "12-fileviewer");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 走命令而不是直接赋标志：主区四选一，命令会先收起文件面板。
                    _vm.ToggleTerminalCommand.Execute(null);
                    _vm.Terminal.EnsureStarted();
                    _vm.Terminal.Input = "Write-Host 'coax-terminal-evidence'";
                    _vm.Terminal.SendCommand.Execute(null);
                });
                await Task.Delay(2500);
                await ShotAsync(dir, "13-terminal");
                await DumpTreeAsync(dir, "13-terminal");
                await DumpStylesAsync(dir, "13-terminal");
                // 终端输出文本旁证（OCR 对浅底小字易漏读）：把 Lines 原文落盘。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var text = string.Join("\n", _vm.Terminal.Lines.Select(l => l.Text));
                    File.WriteAllText(Path.Combine(dir, "13-terminal.output.txt"), text);
                    // 搜索条走真实按钮的 Click 通路（与 Ctrl+Shift+F 同一个入口）。
                    var searchBtn = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => (ToolTip.GetTip(b) as string)?.Contains("搜索") == true
                            && b.IsEffectivelyVisible);
                    searchBtn?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    // 尺寸回流 / 选区 / 搜索的数值旁证。
                    _vm.Terminal.SearchText = "terminal";
                    var hits = _vm.Terminal.MatchCount;
                    var jump = _vm.Terminal.FindNext();
                    _vm.Terminal.SelectLines(0, Math.Min(2, _vm.Terminal.Lines.Count - 1));
                    File.WriteAllText(Path.Combine(dir, "13-terminal.probe.txt"),
                        $"grid={_vm.Terminal.GridText}\nlines={_vm.Terminal.Lines.Count}\n" +
                        $"panel={_vm.TerminalOpen}\nsearchHits={hits}\nfindNext={jump}\n" +
                        $"selection={_vm.Terminal.HasSelection} selectedLen={_vm.Terminal.SelectedText.Length}\n" +
                        $"selectedFirst='{_vm.Terminal.SelectedText.Split('\n')[0]}'\n" +
                        $"searchBarVisible={this.GetVisualDescendants().OfType<Grid>().Any(g => g.Name == "TermSearchBar" && g.IsEffectivelyVisible)}\n");
                });
                await Task.Delay(350);
                await ShotAsync(dir, "13b-terminal-select");
                await DumpStylesAsync(dir, "13b-terminal-select");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 收起搜索条再跑 live：搜索条占一行会让面板 56→53 行，先回到基线网格。
                    var close = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.IsEffectivelyVisible
                            && (ToolTip.GetTip(b) as string)?.Contains("关闭搜索") == true);
                    close?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    _vm.Terminal.SearchText = "";
                    _vm.Terminal.ClearSelection();
                });
                await Task.Delay(700);

                // ── 终端 live：Tab 补全 / ↑ 历史（真实 ConPTY 会话内按键直通）──
                // Tab 后只跑一条短命令（-Name README.md），避免长列表把提示行滚出可见网格。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendControl("\u0003"));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\r"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live-before.txt"),
                        $"diag0={_vm.Terminal.HostDiagnostics}\n" +
                        $"nonEmpty={_vm.Terminal.Lines.Count(l => l.Text.Trim().Length > 0)}\n" +
                        "tail=" + string.Join(" | ", _vm.Terminal.Lines.Select(l => l.Text.TrimEnd())
                            .Where(s => s.Length > 0).TakeLast(6)) + "\n"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("Get-Chi"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live-steps.txt"),
                        $"diag={_vm.Terminal.HostDiagnostics}\n" +
                        $"afterTyped='{string.Join("\\n", _vm.Terminal.Lines.TakeLast(2).Select(l => l.Text.TrimEnd()))}'\n"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\t"));
                await Task.Delay(1000);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.AppendAllText(Path.Combine(dir, "13-terminal.live-steps.txt"),
                        $"diag2={_vm.Terminal.HostDiagnostics}\n" +
                        $"afterTab='{string.Join("\\n", _vm.Terminal.Lines.TakeLast(2).Select(l => l.Text.TrimEnd()))}'\n"));
                var tabTail = "";
                var tabCount = 0;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 整屏检查：命令回显在顶部，光标下方是大片空白，不能只取尾部几行。
                    var all = string.Join("\n", _vm.Terminal.Lines.Select(l => l.Text));
                    tabCount = all.Split("Get-ChildItem").Length - 1;
                    tabTail = string.Join(" | ", _vm.Terminal.Lines.Select(l => l.Text.TrimEnd())
                        .Where(s => s.Length > 0).TakeLast(4));
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw(" -Name README.md\r"));
                await Task.Delay(1800);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\u001b[A"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var all = string.Join("\n", _vm.Terminal.Lines.Select(l => l.Text));
                    var historyCount = all.Split("Get-ChildItem").Length - 1;
                    var historyTail = string.Join(" | ", _vm.Terminal.Lines.Select(l => l.Text.TrimEnd())
                        .Where(s => s.Length > 0).TakeLast(4));
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live.txt"),
                        $"running={_vm.Terminal.Running}\n" +
                        $"tabCompleted={tabCount >= 1}\ntabCount={tabCount}\n" +
                        $"tabTail='{tabTail}'\n" +
                        $"historyRecalled={historyCount > tabCount}\nhistoryCount={historyCount}\n" +
                        $"historyTail='{historyTail}'\n" +
                        $"grid={_vm.Terminal.GridText}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\u0003"));
                await ShotAsync(dir, "13c-terminal-live");
                await DumpStylesAsync(dir, "13c-terminal-live");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.TerminalOpen = false);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probeFile = Path.Combine(dir, "14-hunk-revert-demo.md");
                    File.WriteAllText(probeFile, "# 新内容\n");
                    var evt = new Coax.Acp.GrokFileWriteEvent(probeFile, "# 旧内容\n", "# 新内容\n", DateTimeOffset.UtcNow);
                    _vm.SeedChangeForEvidence(evt);
                    _vm.ShowDiffCommand.Execute(_vm.Changes.FirstOrDefault());
                });
                await Task.Delay(400);
                await ShotAsync(dir, "14-diff-view");
                await DumpTreeAsync(dir, "14-diff-view");
                await DumpStylesAsync(dir, "14-diff-view");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var first = _vm.DiffHunks.FirstOrDefault();
                    if (first is not null) _vm.StageDiffHunkCommand.Execute(first);
                    File.WriteAllText(Path.Combine(dir, "14-hunks.probe.txt"),
                        $"hasHunks={_vm.HasDiffHunks}\nhunks={_vm.DiffHunks.Count}\n" +
                        "headers=" + string.Join(" | ", _vm.DiffHunks.Select(h => h.Header)) + "\n" +
                        $"lines={_vm.DiffHunks.Sum(h => h.Lines.Count)}\n" +
                        $"stagedFirst={first?.IsStaged}\nstatusText='{first?.StatusText}'\n" +
                        $"hasStatus={first?.HasStatus}\n");
                });
                await Task.Delay(350);
                await ShotAsync(dir, "14b-hunks");
                await DumpStylesAsync(dir, "14b-hunks");
                // hunk 级还原：把该 hunk 的新内容换回旧内容，落盘后重新读盘比对。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.RevertDiffHunkCommand.Execute(_vm.DiffHunks.FirstOrDefault()));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probeFile = Path.Combine(dir, "14-hunk-revert-demo.md");
                    var text = File.Exists(probeFile) ? File.ReadAllText(probeFile) : "(missing)";
                    File.WriteAllText(Path.Combine(dir, "14c-hunk-reverted.probe.txt"),
                        $"file={probeFile}\nexists={File.Exists(probeFile)}\n" +
                        $"content='{text.Replace("\n", "\\n")}'\n" +
                        $"matchesBefore={text.Trim() == "# 旧内容"}\n" +
                        $"hunksAfter={_vm.DiffHunks.Count}\nhasHunksAfter={_vm.HasDiffHunks}\n" +
                        $"status={_vm.Changes.FirstOrDefault()?.Status}\nnote='{_vm.Changes.FirstOrDefault()?.Note}'\n");
                });
                await ShotAsync(dir, "14c-hunk-reverted");

                // E3：Keep = 一次决策 → 写入宿主记忆；同一改动重复保留只留一条（防重复记忆）。
                var e3Root = Path.Combine(Path.GetTempPath(), "coax-e3-" + Guid.NewGuid().ToString("n")[..8]);
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        Directory.CreateDirectory(e3Root);
                        var store = new Coax.Desktop.Services.MemoryStore(e3Root);
                        var tracker = new Coax.Desktop.Services.ChangeTracker(
                            e3Root, new ChatACP.WorkerServer.Core.Workers.FsSnapshotStore(), store);
                        var file = Path.Combine(e3Root, "keep-note.md");
                        await File.WriteAllTextAsync(file, "after");
                        var entry = tracker.Record(new Coax.Acp.GrokFileWriteEvent(
                            file, "before", "after", DateTimeOffset.UtcNow));
                        await tracker.KeepAsync(entry);
                        await tracker.KeepAsync(entry);
                        var entries = store.All();
                        var summary = entries.FirstOrDefault()?.Summary ?? "";
                        var storeFile = Path.Combine(e3Root, ".vscode", ".wci", "memory", "store.json");
                        var ok = entries.Count == 1 && summary.Contains("keep-note.md", StringComparison.Ordinal) &&
                                 File.Exists(storeFile) && entry.Status.ToString() == "Kept";
                        File.WriteAllText(Path.Combine(dir, "14d-keep-memory.probe.txt"),
                            $"workdir={e3Root}\nentries={entries.Count}\nsummary='{summary}'\n" +
                            $"storeFile={storeFile}\nstoreExists={File.Exists(storeFile)}\n" +
                            $"status={entry.Status}\nnote='{entry.Note}'\nassert={(ok ? "OK" : "FAIL")}\n");
                    });
                }
                finally
                {
                    try { if (Directory.Exists(e3Root)) Directory.Delete(e3Root, true); } catch (Exception) { }
                }

                // @ 文件提及浮层（对标 ZCode composer 的 @ 提及）：输入 “@” 触发异步搜索。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.DiffOpen = false;
                    _vm.InputText = "帮我看看 @mock";
                });
                await Task.Delay(900);
                await ShotAsync(dir, "15-mention");
                await DumpTreeAsync(dir, "15-mention");
                await DumpStylesAsync(dir, "15-mention");

                // A13：fuzzy 排序实证——前缀命中排在最前；纯子序列查询也能命中（旧实现只在 Contains 上搜）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "帮我看看 @view");
                await Task.Delay(900);
                var rankTop = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() => rankTop = _vm.MentionHits.Select(h => h.Path).Take(5).ToList());
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "帮我看看 @mvm");
                await Task.Delay(900);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var fuzzy = _vm.MentionHits.Select(h => h.Path).ToList();
                    var hasViewModel = fuzzy.Any(p => p.EndsWith("MainWindowViewModel.cs", StringComparison.Ordinal));
                    var rankOk = rankTop.Count > 0 &&
                                 (Path.GetFileName(rankTop[0]).StartsWith("view", StringComparison.OrdinalIgnoreCase) ||
                                  rankTop[0].EndsWith("/Views", StringComparison.OrdinalIgnoreCase));
                    File.WriteAllText(Path.Combine(dir, "15-mention.probe.txt"),
                        $"rankQuery=view\nrankTop={string.Join(" | ", rankTop)}\nrankPrefixFirst={rankOk}\n" +
                        $"fuzzyQuery=mvm\nfuzzyCount={fuzzy.Count}\nfuzzyFirst={fuzzy.FirstOrDefault() ?? "<none>"}\n" +
                        $"fuzzyHasMainWindowViewModel={hasViewModel}\nfuzzyTop5={string.Join(" | ", fuzzy.Take(5))}\n" +
                        $"assert={((rankOk && hasViewModel) ? "OK" : "FAIL")}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "");

                // C2 计划审批造态：注入待审批 plan 行，拍 pending → feedback → cancelled → approved
                // 四态（Approve 走真实 SendTextAsync，busy 时按 C10 排队；余为纯状态变更）。
                PlanRow? c2Row = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    c2Row = new PlanRow(new[]
                    {
                        new PlanEntryViewModel("S4 T1：TerminalHost 换 ConPTY 管线", "completed", "high"),
                        new PlanEntryViewModel("VtScreen 网格与 SGR/滚动区解析", "in_progress", "high"),
                        new PlanEntryViewModel("Coax.Spike t1 验收与取证", "pending", "medium"),
                    })
                    { Owner = _vm };
                    _vm.Rows.Add(c2Row);
                    _vm.ReportAtBottom(false);
                });
                await Task.Delay(300);
                await ShotAsync(dir, "16-plan-review");
                await DumpTreeAsync(dir, "16-plan-review");
                await DumpStylesAsync(dir, "16-plan-review");

                // 反馈态：预填「计划反馈：」+ 徽标；随后清空输入。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.FeedbackPlan(c2Row!));
                await Task.Delay(300);
                await ShotAsync(dir, "17-plan-feedback");
                await DumpTreeAsync(dir, "17-plan-feedback");
                await DumpStylesAsync(dir, "17-plan-feedback");

                // 取消态：pending 守卫要求每拍用新行，否则命令被正确拦截。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.InputText = "";
                    c2Row = new PlanRow(new[]
                    {
                        new PlanEntryViewModel("S4 T1：TerminalHost 换 ConPTY 管线", "completed", "high"),
                        new PlanEntryViewModel("VtScreen 网格与 SGR/滚动区解析", "in_progress", "high"),
                    }) { Owner = _vm };
                    _vm.Rows.Add(c2Row);
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CancelPlanReview(c2Row!));
                await Task.Delay(300);
                await ShotAsync(dir, "18-plan-cancelled");
                await DumpTreeAsync(dir, "18-plan-cancelled");
                await DumpStylesAsync(dir, "18-plan-cancelled");

                // 批准态：真实回发「计划已批准，请按此计划执行」。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    c2Row = new PlanRow(new[]
                    {
                        new PlanEntryViewModel("Coax.Spike t1 验收与取证", "pending", "medium"),
                    }) { Owner = _vm };
                    _vm.Rows.Add(c2Row);
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ApprovePlan(c2Row!));
                await Task.Delay(600);
                await ShotAsync(dir, "19-plan-approved");
                await DumpTreeAsync(dir, "19-plan-approved");
                await DumpStylesAsync(dir, "19-plan-approved");

                // ── R3 Markdown 全量渲染：真实 .md 文件（标题/行内样式/列表/任务/表格/引用/围栏/图片）──
                var mdPath = Path.Combine(_vm?.Cwd ?? Directory.GetCurrentDirectory(),
                    "docs", "evidence", "2026-10-20", "markdown-demo.md");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileViewer.Open(mdPath);
                });
                await Task.Delay(600);
                await ShotAsync(dir, "20-markdown");
                await DumpTreeAsync(dir, "20-markdown");
                await DumpStylesAsync(dir, "20-markdown");
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "20-markdown.probe.txt"),
                        $"path={mdPath}\nexists={File.Exists(mdPath)}\nkind={_vm?.FileViewer.Kind}\n" +
                        $"md-chars={(int?)_vm?.FileViewer.MarkdownText?.Length}\n"));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var linkBlocks = this.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.IsEffectivelyVisible && t.Inlines is not null
                            && t.Inlines.OfType<Avalonia.Controls.Documents.Run>().Any(r => r.Classes.Contains("mdLink")))
                        .ToList();
                    var linkRuns = linkBlocks.SelectMany(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>())
                        .Count(r => r.Classes.Contains("mdLink"));
                    var copyButtons = this.GetVisualDescendants().OfType<Button>()
                        .Count(b => b.IsEffectivelyVisible && Equals(b.Content, "复制"));
                    File.WriteAllText(Path.Combine(dir, "20-markdown.links.txt"),
                        $"linkRuns={linkRuns}\nlinkBlocks={linkBlocks.Count}\n" +
                        "linkText=" + string.Join(" | ", linkBlocks.Select(l =>
                            string.Join("", l.Inlines!.OfType<Avalonia.Controls.Documents.Run>()
                                .Where(r => r.Classes.Contains("mdLink")).Select(r => r.Text)))) + "\n" +
                        "cursor=" + string.Join(",", linkBlocks.Select(l =>
                            l.Cursor?.ToString() ?? "null")) + "\n" +
                        $"codeCopyButtons={copyButtons}\n" +
                        $"mdCodeBlocks={this.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("mdCode"))}\n");
                });
                // 代码块复制走真实按钮 Click → 剪贴板，回读剪贴板验证落点。
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var copyBtn = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, "复制"));
                    copyBtn?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(300);
                    // 剪贴板是进程外共享资源：OpenClipboard 偶尔被别的进程占用（CLIPBRD_E_CANT_OPEN），
                    // 不能让一次读失败中断整轮取证。
                    string? text = null;
                    var clipboardError = "";
                    try
                    {
                        var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                        var data = clip is null ? null : await clip.TryGetDataAsync();
                        text = data is null ? null : await data.TryGetTextAsync();
                    }
                    catch (Exception ex)
                    {
                        clipboardError = ex.GetType().Name;
                    }
                    var head = text is null ? "" : text.Replace("\n", "\\n");
                    File.WriteAllText(Path.Combine(dir, "20-markdown.copy.probe.txt"),
                        $"button={(copyBtn is null ? "missing" : "found")}\n" +
                        $"label='{copyBtn?.Content}'\nclipboardLen={text?.Length ?? -1}\n" +
                        $"clipboardError='{clipboardError}'\n" +
                        $"clipboardHead='{(head.Length > 60 ? head[..60] : head)}'\n");
                });

                // ── R5 可拖动布局：改 AppShell 的 Chat 列宽（等价 GridSplitter 拖动结果），
                //    并核对 RootShell 壁纸栅格与 HeaderGrid 页头分段是否同步。 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    _appShell.ColumnDefinitions[1].Width = new GridLength(700);
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    double Col(string name, int idx) =>
                        this.FindControl<Grid>(name)?.ColumnDefinitions.Count > idx
                            ? this.FindControl<Grid>(name)!.ColumnDefinitions[idx].ActualWidth : -1;
                    File.WriteAllText(Path.Combine(dir, "21-splitter-widths.txt"),
                        "after-drag Chat column = 700\n" +
                        $"AppShell[1]  = {Col("AppShell", 1):0.#}\n" +
                        $"RootShell[1] = {Col("RootShell", 1):0.#}\n" +
                        $"HeaderGrid[1]= {Col("HeaderGrid", 1):0.#}\n" +
                        $"splitterBounds = {this.FindControl<GridSplitter>("ChatSplitter")?.Bounds}\n");
                });
                await ShotAsync(dir, "21-splitter");
                await DumpTreeAsync(dir, "21-splitter");

                // ── R5 悬停反馈：给按钮挂 `:pointerover`（与真实悬停同一条伪类通路），
                //    再对比 style.txt 里的底色/前景是否变化。 ──
                var hovered = new List<string>();
                var hoverBase = new List<string>();
                await DumpStylesAsync(dir, "22-hover-base");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var cls in new[] { "miniBtn", "pathBtn", "iconBtn", "sendBtn", "railAdd", "rowBtn" })
                    {
                        var btn = this.GetVisualDescendants().OfType<Button>()
                            .FirstOrDefault(b => b.Classes.Contains(cls) && b.IsEffectivelyVisible && b.Bounds.Width > 0);
                        if (btn is null) continue;
                        var tpl = btn.GetVisualDescendants()
                            .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                        hoverBase.Add($"{cls}: before tpl-bg={BrushText(tpl?.Background)} opacity={btn.Opacity:0.##} bounds={btn.Bounds}");
                        ((Avalonia.Controls.IPseudoClasses)btn.Classes).Add(":pointerover");
                        hovered.Add($"{cls} -> {btn.Bounds}");
                    }
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var cls in new[] { "miniBtn", "pathBtn", "iconBtn", "sendBtn", "railAdd", "rowBtn" })
                    {
                        var btn = this.GetVisualDescendants().OfType<Button>()
                            .FirstOrDefault(b => b.Classes.Contains(":pointerover") && b.Classes.Contains(cls));
                        if (btn is null) continue;
                        var tpl = btn.GetVisualDescendants()
                            .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                        hoverBase.Add($"{cls}: after  tpl-bg={BrushText(tpl?.Background)} opacity={btn.Opacity:0.##} bounds={btn.Bounds}");
                    }
                });
                await ShotAsync(dir, "22-hover");
                await DumpStylesAsync(dir, "22-hover");
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "22-hover.probe.txt"),
                        string.Join("\n", hovered) + "\n" + string.Join("\n", hoverBase) + "\n"));

                // ── R1 粘贴解析：剪贴板纯文本 → composer 原位插入（文件/位图分支走同一入口）──
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (_vm is null) return;
                    var composer = this.FindControl<TextBox>("ComposerInput");
                    if (composer is null) return;
                    _vm.InputText = "前缀 ";
                    composer.CaretIndex = composer.Text?.Length ?? 0;
                    var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clip is null) return;
                    // 剪贴板偶发被其它进程占用：重试几次，仍失败就只记录错误、不中断整轮取证。
                    var clipError = "";
                    for (var attempt = 0; attempt < 5; attempt++)
                    {
                        try
                        {
                            await clip.SetTextAsync("pasted-text");
                            clipError = "";
                            break;
                        }
                        catch (Exception ex)
                        {
                            clipError = ex.GetType().Name;
                            await Task.Delay(150);
                        }
                    }
                    var paste = await PasteIntoComposerAsync(_vm, composer);
                    var clipboardText = _vm.InputText;
                    // 系统剪贴板可能被其它进程独占（CLIPBRD_E_CANT_OPEN），改用内存 DataTransfer
                    // 走同一条粘贴分支，独立验证「文本原位插入」与「文件 → @引用」。
                    _vm.InputText = "前缀 ";
                    composer.CaretIndex = composer.Text?.Length ?? 0;
                    var textTransfer = new DataTransfer();
                    textTransfer.Add(DataTransferItem.CreateText("pasted-text"));
                    var synthetic = await PasteDataIntoComposerAsync(_vm, composer, textTransfer);
                    var syntheticText = _vm.InputText;

                    _vm.InputText = "";
                    var fileTransfer = new DataTransfer();
                    var top = TopLevel.GetTopLevel(this);
                    var readme = top is null
                        ? null
                        : await top.StorageProvider.TryGetFileFromPathAsync(
                            new Uri(Path.Combine(_vm.Cwd, "README.md")));
                    if (readme is not null) fileTransfer.Add(DataTransferItem.CreateFile(readme));
                    var fileStatus = fileTransfer.Items.Count > 0
                        ? await PasteDataIntoComposerAsync(_vm, composer, fileTransfer) : "no-file";
                    var filePasted = _vm.InputText;

                    // 位图分支：同样用内存 DataTransfer，避免依赖系统剪贴板格式。
                    _vm.InputText = "";
                    var bmpTransfer = new DataTransfer();
                    var sampleShot = Path.Combine(dir, "00-main.png");
                    if (File.Exists(sampleShot))
                    {
                        var sample = new Avalonia.Media.Imaging.Bitmap(sampleShot);
                        var bmpItem = new DataTransferItem();
                        bmpItem.SetBitmap(sample);
                        bmpTransfer.Add(bmpItem);
                    }
                    var bmpStatus = bmpTransfer.Items.Count > 0
                        ? await PasteDataIntoComposerAsync(_vm, composer, bmpTransfer) : "no-bitmap";
                    var bmpPasted = _vm.InputText;
                    // 分支落盘的临时 PNG 用完即删，避免取证批次往 TEMP 留垃圾。
                    var bmpTemp = bmpPasted.TrimStart('@').Trim();
                    if (bmpTemp.Contains("coax-paste-", StringComparison.Ordinal) && File.Exists(bmpTemp))
                        File.Delete(bmpTemp);
                    _vm.InputText = "";
                    var ok = synthetic.Length == 0 && syntheticText.Contains("pasted-text") &&
                             fileStatus.Length == 0 && filePasted.Contains("@README.md") &&
                             bmpStatus.Length == 0 && bmpPasted.Contains("coax-paste-");
                    File.WriteAllText(Path.Combine(dir, "23-paste.probe.txt"),
                        $"clipboardText='{clipboardText}'\nclipboardStatus='{paste}'\n" +
                        $"syntheticText='{syntheticText}'\nsyntheticStatus='{synthetic}'\n" +
                        $"fileText='{filePasted}'\nfileStatus='{fileStatus}'\n" +
                        $"bitmapText='{bmpPasted}'\nbitmapStatus='{bmpStatus}'\n" +
                        $"mention(file)={_vm.MentionPath(Path.Combine(_vm.Cwd, "README.md"))}\n" +
                        $"mention(abs) ={_vm.MentionPath("C:\\Windows\\win.ini")}\n" +
                        $"clipboardError='{clipError}'\nassert={(ok ? "OK" : "FAIL")}\n");
                    _vm.InputText = "";
                });
                await ShotAsync(dir, "23-paste");

                // ── R3 资源管理器筛选：输入即筛（文件名/相对路径），清空回树 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileTree.Filter = "TerminalHost";
                });
                await Task.Delay(900);
                await ShotAsync(dir, "24-file-filter");
                await DumpTreeAsync(dir, "24-file-filter");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "24-filter.probe.txt"),
                        $"filtering={_vm.FileTree.Filtering}\nrows={_vm.FileTree.Rows.Count}\n" +
                        $"first={_vm.FileTree.Rows.FirstOrDefault()?.RelPath}\nstatus={_vm.FileTree.StatusLine}\n");
                    _vm.FileTree.Filter = "";
                });
                await Task.Delay(500);

                // ── R1 agent-config 编辑器：预设列表 + env/args/approvalMode/mcpServers 表单回填 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.AgentConfigOpen) _vm.ToggleAgentConfigCommand.Execute(null);
                    _vm.SelectedAgentConfig = _vm.AgentConfigs.FirstOrDefault();
                });
                await Task.Delay(500);
                await ShotAsync(dir, "25-agent-config");
                await DumpTreeAsync(dir, "25-agent-config");
                await DumpStylesAsync(dir, "25-agent-config");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "25-agent-config.probe.txt"),
                        $"open={_vm.AgentConfigOpen}\ncount={_vm.AgentConfigs.Count}\n" +
                        "ids=" + string.Join(",", _vm.AgentConfigs.Select(a => a.Id)) + "\n" +
                        $"selected={_vm.SelectedAgentConfig?.Id}\n" +
                        $"acCommand='{_vm.AcCommand}'\nacArgs='{_vm.AcArgs.Replace("\n", "\\n")}'\n" +
                        $"acEnv='{_vm.AcEnv.Replace("\n", "\\n")}'\n" +
                        $"acMcpServers='{_vm.AcMcpServers.Replace("\n", "\\n")}'\n" +
                        $"acApprovalMode='{_vm.AcApprovalMode}'\n" +
                        $"approvalOptions={string.Join(",", _vm.ApprovalModeOptions)}\n" +
                        $"visibleTextFields={this.GetVisualDescendants().OfType<TextBox>().Count(t => t.IsEffectivelyVisible)}\n" +
                        $"visibleCombos={this.GetVisualDescendants().OfType<ComboBox>().Count(c => c.IsEffectivelyVisible)}\n");
                    _vm.AgentConfigOpen = false;
                });
                await Task.Delay(300);

                // ── R1 会话历史：全量页 + 过滤 + 两步删除确认（只到确认条，不真删）──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleHistoryCommand.Execute(null));
                await Task.Delay(1400);
                await ShotAsync(dir, "26-session-history");
                await DumpTreeAsync(dir, "26-session-history");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26-session-history.probe.txt"),
                        $"open={_vm.HistoryOpen}\ncount={_vm.Sessions.Count}\nhasMore={_vm.HasMoreSessions}\n" +
                        $"countText='{_vm.SessionCountText}'\n" +
                        "ids=" + string.Join(",", _vm.Sessions.Take(5).Select(s => s.SessionId)) + "\n");
                    var needle = _vm.Sessions.FirstOrDefault()?.Title;
                    _vm.SessionFilter = string.IsNullOrWhiteSpace(needle) ? "zzz" : needle[..Math.Min(4, needle.Length)];
                });
                await Task.Delay(400);
                await ShotAsync(dir, "26b-history-filter");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26b-history-filter.probe.txt"),
                        $"filter='{_vm.SessionFilter}'\nfiltered={_vm.Sessions.Count}\n" +
                        $"hasMore={_vm.HasMoreSessions}\nloadMoreVisible={_vm.HasMoreSessions}\n");
                    _vm.SessionFilter = "";
                    var first = _vm.Sessions.FirstOrDefault();
                    if (first is not null) _vm.RequestDeleteSessionCommand.Execute(first);
                });
                await Task.Delay(400);
                await ShotAsync(dir, "26c-history-delete-confirm");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26c-history-delete-confirm.probe.txt"),
                        $"pending={_vm.HasPendingDeleteSession}\ntext='{_vm.PendingDeleteText}'\ncount={_vm.Sessions.Count}\n");
                    _vm.CancelDeleteSessionCommand.Execute(null);
                    _vm.HistoryOpen = false;
                });
                await Task.Delay(300);

                // ── R3 编辑器页签组 + 文件内查找（Ctrl+F 命中计数与跳转）──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileViewer.Open(Path.Combine(_vm.Cwd, "README.md"));
                    _vm.FileViewer.Open(Path.Combine(_vm.Cwd, "desktop", "Coax.Desktop", "Services", "TerminalHost.cs"));
                    if (!_vm.FileViewer.FindOpen) _vm.FileViewer.ToggleFindCommand.Execute(null);
                    _vm.FileViewer.FindText = "Resize";
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var jump = _vm.FileViewer.FindNext();
                    File.WriteAllText(Path.Combine(dir, "27-file-tabs.probe.txt"),
                        $"tabs={_vm.FileViewer.Tabs.Count}\nhasTabs={_vm.FileViewer.HasTabs}\n" +
                        "tabNames=" + string.Join(",", _vm.FileViewer.Tabs.Select(t => t.Name)) + "\n" +
                        $"active={_vm.FileViewer.ActiveTab?.Name}\n" +
                        $"findOpen={_vm.FileViewer.FindOpen}\nfindText='{_vm.FileViewer.FindText}'\n" +
                        $"matchCount={_vm.FileViewer.MatchCount}\nmatchText='{_vm.FileViewer.MatchText}'\n" +
                        $"findNext={jump}\nwatcher={(File.Exists(_vm.FileViewer.ActiveTab?.Path ?? "") ? "armed" : "n/a")}\n");
                });
                await ShotAsync(dir, "27-file-tabs");
                await DumpTreeAsync(dir, "27-file-tabs");
                await DumpStylesAsync(dir, "27-file-tabs");
                // 文件监听：临时 .md 打开后由磁盘改写触发 FileSystemWatcher 重载。
                var watchPath = Path.Combine(Path.GetTempPath(),
                    "coax-watch-" + Guid.NewGuid().ToString("N")[..6] + ".md");
                File.WriteAllText(watchPath, "# before\n");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.FileViewer.Open(watchPath));
                await Task.Delay(700);
                File.WriteAllText(watchPath, "# before\n\nafter-line-from-disk\n");
                await Task.Delay(1300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "27b-watch.probe.txt"),
                        $"path={watchPath}\nkind={_vm.FileViewer.Kind}\n" +
                        $"reloaded={_vm.FileViewer.MarkdownText?.Contains("after-line-from-disk") == true}\n" +
                        $"mdChars={_vm.FileViewer.MarkdownText?.Length ?? -1}\ntabs={_vm.FileViewer.Tabs.Count}\n");
                });
                await ShotAsync(dir, "27b-watch");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var tab = _vm.FileViewer.Tabs.FirstOrDefault(t =>
                        string.Equals(t.Path, watchPath, StringComparison.OrdinalIgnoreCase));
                    if (tab is not null) _vm.FileViewer.CloseTabCommand.Execute(tab);
                });
                await Task.Delay(300);
                try { File.Delete(watchPath); } catch { /* 临时文件清理尽力而为 */ }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.FileViewer.FindText = "";
                    if (_vm.FileViewer.FindOpen) _vm.FileViewer.ToggleFindCommand.Execute(null);
                });

                // ── R1 图片直传：composer 待发送条目 + ACP image block 结构 ──
                var attachPath = Path.Combine(dir, "28-attach-demo.png");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 480×300 渐变占位图：既验证 image block，也让缩略图/灯箱有可辨认内容。
                    var swatch = new Border
                    {
                        Width = 480,
                        Height = 300,
                        Background = new Avalonia.Media.LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                            GradientStops =
                            {
                                new Avalonia.Media.GradientStop(Avalonia.Media.Color.Parse("#1F6FEB"), 0),
                                new Avalonia.Media.GradientStop(Avalonia.Media.Color.Parse("#7B5CFF"), 1),
                            },
                        },
                        Child = new TextBlock
                        {
                            Text = "Coax 图片预览",
                            Foreground = Avalonia.Media.Brushes.White,
                            FontSize = 28,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                    };
                    swatch.Measure(new Size(480, 300));
                    swatch.Arrange(new Rect(0, 0, 480, 300));
                    var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                        new PixelSize(480, 300), new Vector(96, 96));
                    bitmap.Render(swatch);
                    bitmap.Save(attachPath);
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.AddImageAttachment(attachPath);
                    var image = _vm.PendingImages.FirstOrDefault();
                    var block = image?.ToBlock().ToJsonString() ?? "";
                    File.WriteAllText(Path.Combine(dir, "28-image-attach.probe.txt"),
                        $"count={_vm.PendingImages.Count}\nhasPending={_vm.HasPendingImages}\n" +
                        $"countText='{_vm.ImageCountText}'\ncanSendEmptyText={_vm.CanSend}\n" +
                        $"blockType={(block.Contains("\"type\":\"image\"") ? "image" : "missing")}\n" +
                        $"mimeType={image?.MimeType}\nbytes={image?.Bytes}\nbase64Len={image?.Base64.Length}\n" +
                        $"blockHead={block[..Math.Min(48, block.Length)]}\n");
                });
                await Task.Delay(400);
                await ShotAsync(dir, "28-image-attach");
                await DumpStylesAsync(dir, "28-image-attach");

                // ── R2 C8：待发送缩略图 → 灯箱（点背景 / Esc / 关闭都可收起） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var thumb = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("thumbBtn"));
                    File.WriteAllText(Path.Combine(dir, "28b-lightbox.prep.txt"),
                        $"thumbButton={thumb is not null}\n");
                    if (thumb is not null) thumb.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                await Task.Delay(500);
                await ShotAsync(dir, "28b-image-lightbox");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var layer = Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(this);
                    var overlay = layer?.Children.OfType<Border>().LastOrDefault(b => b.ZIndex >= 200);
                    var close = overlay?.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("miniBtn"));
                    close?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    File.WriteAllText(Path.Combine(dir, "28b-lightbox.probe.txt"),
                        $"overlay={overlay is not null}\ncloseButton={close is not null}\n" +
                        $"overlayAfterClose={layer?.Children.OfType<Border>().Any(b => b.ZIndex >= 200)}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    foreach (var image in _vm.PendingImages.ToList()) _vm.RemoveImageCommand.Execute(image);
                });

                // ── C13 轨迹页签：工具调用时间线（无人调用时也要有可判定空态）──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowWorkbenchPanel) _vm.ToggleWorkbenchCommand.Execute(null);
                    _vm.WorkbenchTab = 3;
                    _vm.RefreshTrajectory();
                });
                await Task.Delay(600);
                await ShotAsync(dir, "29-trajectory");
                await DumpTreeAsync(dir, "29-trajectory");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "29-trajectory.probe.txt"),
                        $"tab={_vm.WorkbenchTab}\nrows={_vm.Trajectory.Count}\nhasRows={_vm.HasTrajectory}\n" +
                        $"countText='{_vm.TrajectoryCountText}'\n" +
                        "first=" + (_vm.Trajectory.FirstOrDefault() is { } t ? $"{t.Time}|{t.Title}|{t.Kind}|{t.Status}" : "") + "\n");
                });

                // ── C6 / R1 workflow 库：八个动词的按钮行 + 当前选中脚本 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowWorkbenchPanel) _vm.ToggleWorkbenchCommand.Execute(null);
                    _vm.WorkbenchTab = 0;
                    _vm.WorkflowMainMode = true;
                    _vm.SelectedWorkflow = _vm.Workflows.FirstOrDefault();
                });
                await Task.Delay(700);
                await ShotAsync(dir, "30-workflow-library");
                await DumpStylesAsync(dir, "30-workflow-library");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var verbs = this.GetVisualDescendants().OfType<Button>()
                        .Where(b => b.IsEffectivelyVisible && b.Content is string)
                        .Select(b => (string)b.Content!)
                        .Where(s => s is "新建" or "另存为" or "重命名" or "移动" or "导入" or "导出" or "定位" or "删除")
                        .Distinct().ToList();
                    File.WriteAllText(Path.Combine(dir, "30-workflow-library.probe.txt"),
                        $"workflows={_vm.Workflows.Count}\nhasWorkflows={_vm.HasWorkflows}\n" +
                        $"selected='{_vm.SelectedWorkflow?.Name}'\n" +
                        $"verbs={string.Join(",", verbs)}\n" +
                        $"status='{_vm.WorkflowStatusText}'\n");
                });

                // ── C5 消息操作条：编辑载入 composer / 重放追加一轮 ──
                for (var i = 0; i < 20; i++)
                {
                    var busy = true;
                    await Dispatcher.UIThread.InvokeAsync(() => busy = _vm?.IsBusy ?? false);
                    if (!busy) break;
                    await Task.Delay(500);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Rows.OfType<Coax.Desktop.ViewModels.UserRow>().LastOrDefault();
                    if (row is null) return;
                    var before = _vm.Rows.Count;
                    var queuedBefore = _vm.QueuedMessages.Count;
                    _vm.EditMessageCommand.Execute(row);
                    var loaded = _vm.InputText;
                    _vm.InputText = "";
                    _vm.ReplayMessageCommand.Execute(row);
                    File.WriteAllText(Path.Combine(dir, "31-chat-actions.probe.txt"),
                        $"row='{row.Text.Replace("\n", "\\n")}'\n" +
                        $"editLoaded={loaded == row.Text}\nrowsBefore={before}\nqueuedBefore={queuedBefore}\n");
                });
                await Task.Delay(3500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var lastUser = _vm.Rows.OfType<Coax.Desktop.ViewModels.UserRow>().LastOrDefault();
                    File.WriteAllText(Path.Combine(dir, "31-chat-actions.after.txt"),
                        $"rowsAfter={_vm.Rows.Count}\nlastUser='{lastUser?.Text.Replace("\n", "\\n")}'\n" +
                        $"busy={_vm.IsBusy}\nqueuedAfter={_vm.QueuedMessages.Count}\n" +
                        $"queuedText='{_vm.QueuedMessages.FirstOrDefault()?.Text.Replace("\n", "\\n")}'\n" +
                        $"lastRowType={_vm.Rows.LastOrDefault()?.GetType().Name}\n");
                });
                await ShotAsync(dir, "31-chat-actions");

                // ── A21 Mermaid / TeX：真实 .md 走文件查看器，核对图与公式是否变成控件 ──
                var diagramPath = Path.Combine(_vm?.Cwd ?? Directory.GetCurrentDirectory(),
                    "docs", "evidence", "2026-10-21", "markdown-diagram-math.md");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileViewer.Open(diagramPath);
                });
                await Task.Delay(700);
                await ShotAsync(dir, "32-diagram-math");
                await DumpTreeAsync(dir, "32-diagram-math");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var diagrams = this.GetVisualDescendants().OfType<Coax.Desktop.Controls.MermaidView>()
                        .Where(v => v.IsEffectivelyVisible).ToList();
                    var formulas = this.GetVisualDescendants().OfType<Coax.Desktop.Controls.MathView>()
                        .Where(v => v.IsEffectivelyVisible).ToList();
                    var display = formulas.Where(f => f.Display).ToList();
                    var inlineMath = formulas.Where(f => !f.Display).ToList();
                    var mdRuns = this.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.Inlines is not null)
                        .SelectMany(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>())
                        .Where(r => r.Classes.Contains("mdMath")).ToList();

                    string Detail(Coax.Desktop.Controls.MermaidView v)
                    {
                        var src = (v.Source ?? "").TrimStart();
                        return src.StartsWith("flowchart", StringComparison.Ordinal)
                            ? $"flowchart nodes={v.NodeCount} edges={v.EdgeCount} nodeLabels=[{v.NodeLabels}] edgeLabels=[{v.EdgeLabels}]"
                            : $"sequence participants={v.ParticipantCount} labels=[{v.ParticipantLabels}] messages={v.MessageCount} messageLabels=[{v.MessageLabels}]";
                    }

                    var flow = diagrams.FirstOrDefault(d => (d.Source ?? "").TrimStart().StartsWith("flowchart", StringComparison.Ordinal));
                    var seq = diagrams.FirstOrDefault(d => (d.Source ?? "").TrimStart().StartsWith("sequenceDiagram", StringComparison.Ordinal));
                    var flowOk = flow is not null && flow.NodeCount == 5 && flow.EdgeCount == 4 &&
                                 flow.EdgeLabels.Contains("是") && flow.EdgeLabels.Contains("否") &&
                                 flow.NodeLabels.Contains("已确认?") && flow.NodeLabels.Contains("追问");
                    var seqOk = seq is not null && seq.ParticipantCount == 2 && seq.MessageCount == 3 &&
                                !seq.ParticipantLabels.Contains("R-");

                    var frac = display.FirstOrDefault(m => (m.Latex ?? "").Contains("sqrt", StringComparison.Ordinal));
                    var sum = display.FirstOrDefault(m => (m.Latex ?? "").Contains("sum", StringComparison.Ordinal));
                    var fracOk = frac is not null && frac.Layout.Contains("F(K0.88(") &&
                                 frac.Layout.Contains("Q(K1(") && frac.Layout.Contains("T(ab)") &&
                                 frac.Layout.Contains("T(≥)") && frac.Layout.Contains("/K0.88(R(T(2)))");
                    var sumOk = sum is not null && sum.Layout.Contains("B(T(Σ),^K0.7(R(T(n))),_K0.7(") &&
                                sum.Layout.Contains("T(i),T(=),F(") && sum.Layout.Contains("T(2)))");
                    var inlineOk = inlineMath.Count == 3 && inlineMath.All(m => m.Layout.Length > 0) && mdRuns.Count == 0;

                    File.WriteAllText(Path.Combine(dir, "32-diagram-math.probe.txt"),
                        $"path={diagramPath}\nexists={File.Exists(diagramPath)}\n" +
                        $"mermaid={diagrams.Count}\nmermaidBounds={string.Join(" | ", diagrams.Select(d => d.Bounds.ToString()))}\n" +
                        $"mermaidSource={string.Join(" | ", diagrams.Select(d => (d.Source ?? "").Split('\n')[0]))}\n" +
                        $"mermaidDetail={string.Join(" | ", diagrams.Select(Detail))}\n" +
                        $"mermaidAssert=flowchart:{(flowOk ? "OK" : "FAIL")},sequence:{(seqOk ? "OK" : "FAIL")}\n" +
                        $"math={display.Count}\nmathBounds={string.Join(" | ", display.Select(f => f.Bounds.ToString()))}\n" +
                        $"mathLatex={string.Join(" | ", display.Select(f => (f.Latex ?? "").Replace("\n", " ")))}\n" +
                        $"mathLayout={string.Join(" | ", display.Select(f => f.Layout))}\n" +
                        $"mathMetrics={string.Join(" | ", display.Select(f => f.Metrics))}\n" +
                        $"mathAssert=fraction:{(fracOk ? "OK" : "FAIL")},sum:{(sumOk ? "OK" : "FAIL")}\n" +
                        $"inlineMath={inlineMath.Count}\ninlineMathLayout={string.Join(" | ", inlineMath.Select(m => m.Layout))}\n" +
                        $"inlineMathLatex={string.Join(" | ", inlineMath.Select(m => m.Latex))}\n" +
                        $"mdMathRuns={mdRuns.Count}\ninlineAssert={(inlineOk ? "OK" : "FAIL")}\n");
                });

                // 行内公式在文档末尾：滚到底再拍一张，肉眼可核对上下标不是「点」。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (this.GetVisualDescendants().OfType<ScrollViewer>()
                        .FirstOrDefault(s => s.Name == "MarkdownScroll") is { } sv)
                        sv.ScrollToEnd();
                });
                await Task.Delay(500);
                await ShotAsync(dir, "32b-diagram-math-inline");

                // ── B3 预设 mcpServers：隔离 home 写真 agents.json → 选中 demo 预设 → 核对真实 session/new 下发清单 ──
                var b3Home = Coax.Desktop.Services.SharedConfig.Home;
                var b3Isolated = Environment.GetEnvironmentVariable("CHATACP_HOME") is { Length: > 0 };
                var b3Agents = Path.Combine(b3Home, "agents.json");
                var b3Command = Program.AgentPath;
                if (b3Command is null && Program.UseMockAgent)
                {
                    try { b3Command = Program.ResolveMockAgent(); }
                    catch (Exception) { b3Command = null; }
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!b3Isolated)
                    {
                        // 没有隔离 home 时绝不改写用户 ~/.chatacp/agents.json。
                        File.WriteAllText(Path.Combine(dir, "33-mcp-servers.probe.txt"),
                            $"isolatedHome=false\nhome={b3Home}\nresult=SKIPPED（未设置 CHATACP_HOME，拒绝写用户配置）\n");
                        return;
                    }

                    Directory.CreateDirectory(b3Home);
                    var fixture = new JsonObject
                    {
                        ["defaultAgent"] = "demo",
                        ["mcpServers"] = new JsonObject
                        {
                            ["shared-kb"] = new JsonObject
                            {
                                ["type"] = "http",
                                ["url"] = "https://kb.example/mcp",
                                ["headers"] = new JsonObject { ["Authorization"] = "Bearer t" },
                            },
                        },
                        ["agents"] = new JsonObject
                        {
                            ["demo"] = new JsonObject
                            {
                                ["command"] = b3Command ?? "demo",
                                ["args"] = new JsonArray(),
                                ["mcpServers"] = new JsonObject
                                {
                                    ["local-fs"] = new JsonObject
                                    {
                                        ["command"] = "node",
                                        ["args"] = new JsonArray("fs.js", "--root", "."),
                                        ["env"] = new JsonObject { ["ROOT"] = "." },
                                    },
                                    ["shared"] = "shared-kb",
                                    ["inline"] = "https://inline.example/mcp",
                                },
                            },
                            ["demo2"] = new JsonObject
                            {
                                ["command"] = "demo2",
                                ["mcpServers"] = new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["name"] = "arr-stdio",
                                        ["type"] = "stdio",
                                        ["command"] = "uvx",
                                        ["args"] = new JsonArray("mcp"),
                                    },
                                },
                            },
                        },
                    };
                    File.WriteAllText(b3Agents, fixture.ToJsonString(
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

                    // 真链路：重新读取 agents.json → 选中 demo 预设（OnSelectedAgentChanged 会重启会话）→ session/new 带上预设 MCP。
                    _vm.ReloadAgentsCommand.Execute(null);
                    _vm.SelectedAgent = _vm.AgentOptions.FirstOrDefault(p => p.Id == "demo");
                    _vm.NoteUi("B3 取证：已选中 demo 预设并重启会话");
                });
                // 等新的 session/new 真正回来（最多 10s），而不是固定睡一段时间。
                var b3Before = 0;
                await Dispatcher.UIThread.InvokeAsync(() =>
                    b3Before = _vm?.Diagnostics.Count(d => d.Text.Contains("session/new", StringComparison.Ordinal)) ?? 0);
                for (var i = 0; i < 20; i++)
                {
                    await Task.Delay(500);
                    var now = 0;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        now = _vm?.Diagnostics.Count(d => d.Text.Contains("session/new", StringComparison.Ordinal)) ?? 0);
                    if (now > b3Before) break;
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var presets = _vm.AgentOptions.ToList();
                    var demo = presets.FirstOrDefault(p => p.Id == "demo");
                    var demo2 = presets.FirstOrDefault(p => p.Id == "demo2");
                    string Name(JsonObject o) => o["name"]?.GetValue<string>() ?? "?";
                    string Shape(JsonObject o) => Name(o) + ":" + (o["type"]?.GetValue<string>() ?? "?");
                    var localFs = demo?.McpServers.FirstOrDefault(s => Name(s) == "local-fs");
                    var shared = demo?.McpServers.FirstOrDefault(s => Name(s) == "shared-kb");

                    var newLines = _vm.Diagnostics.Select(d => d.Text)
                        .Where(t => t.Contains("session/new", StringComparison.Ordinal)).ToList();
                    // Diagnostics 是 Insert(0)：第一条才是最新一次 session/new。
                    var sessionLine = newLines.FirstOrDefault() ?? "<missing>";
                    var marker = sessionLine.IndexOf("mcpServers=", StringComparison.Ordinal);
                    var payload = new List<string>();
                    var payloadCount = -1;
                    if (marker >= 0)
                    {
                        var tail = sessionLine[(marker + "mcpServers=".Length)..];
                        var open = tail.IndexOf('[');
                        var close = tail.IndexOf(']');
                        if (open > 0) int.TryParse(tail[..open], out payloadCount);
                        if (open >= 0 && close > open)
                        {
                            payload = tail[(open + 1)..close]
                                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .ToList();
                        }
                    }

                    var presetNames = (demo?.McpServers ?? []).Select(Name).ToList();
                    var summary = _vm.McpSessionSummary;
                    var summaryCount = -1;
                    var countMarker = summary.IndexOf("builtin+preset=", StringComparison.Ordinal);
                    if (countMarker >= 0)
                    {
                        var tail = summary[(countMarker + "builtin+preset=".Length)..];
                        var close = tail.IndexOf(')');
                        int.TryParse(close > 0 ? tail[..close] : tail, out summaryCount);
                    }

                    var namesPresent = presetNames.Count == 3 && presetNames.All(payload.Contains);
                    var countMatches = payloadCount > 0 && payloadCount == payload.Count && payloadCount == summaryCount;
                    var ok = b3Isolated && demo is not null && namesPresent && countMatches &&
                             sessionLine.Contains("mcpServers=", StringComparison.Ordinal);

                    File.WriteAllText(Path.Combine(dir, "33-mcp-servers.probe.txt"),
                        $"home={b3Home}\nisolatedHome={b3Isolated}\nagentsPath={b3Agents}\n" +
                        $"defaultAgent=demo\npresets={string.Join(",", presets.Select(p => p.Id))}\n" +
                        $"selectedAgent={_vm.SelectedAgent?.Id}\n" +
                        $"demo.servers={string.Join(",", demo?.McpServers.Select(Shape) ?? [])}\n" +
                        $"demo.localFs.args={string.Join(",", localFs?["args"]?.AsArray().Select(a => a?.GetValue<string>()) ?? [])}\n" +
                        $"demo.localFs.env={localFs?["env"]?.ToJsonString()}\n" +
                        $"demo.shared.url={shared?["url"]?.GetValue<string>()}\n" +
                        $"demo.shared.headers={shared?["headers"]?.ToJsonString()}\n" +
                        $"demo2.servers={string.Join(",", demo2?.McpServers.Select(Shape) ?? [])}\n" +
                        $"session.newLines={newLines.Count}\n" +
                        $"session.summary={summary}\n" +
                        $"session.line={sessionLine}\n" +
                        $"session.payload={string.Join(",", payload)}\n" +
                        $"session.payloadCount={payloadCount}\n" +
                        $"session.presetNamesPresent={namesPresent}\n" +
                        $"session.countMatchesSummary={countMatches}\n" +
                        $"assert={(ok ? "OK" : "FAIL")}\n");
                });

                // ── B4 审批策略：confirmPolicy / confirmPatterns 三态匹配（deny 优先） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var rules = (JsonArray)JsonNode.Parse("""
                    ["allow:*", "deny:re:.*\\.env$", "ask:terminal*", "deny:*rm -rf*"]
                    """)!;
                    var policy = ChatACP.WorkerServer.Core.Workers.ConfirmPolicy.Parse("ask", rules);
                    string Run(string title, string kind, string path) =>
                        string.Join(":", policy.Explain(title, kind, path));
                    File.WriteAllText(Path.Combine(dir, "34-confirm-policy.probe.txt"),
                        $"live={_vm?.ConfirmPolicySummary}\n" +
                        $"live.explain={(_vm is null ? "<null>" : string.Join(",", _vm.ExplainPermission("删除过期的 mock-obsolete.log", "delete", null)))}\n" +
                        $"fixture.rules={policy.RuleCount}\n" +
                        $"allow.read={Run("ReadFile", "read", @"D:\ws\a.cs")}\n" +
                        $"deny.env.Wins={Run("Write", "write", @"D:\ws\app.env")}\n" +
                        $"ask.terminal={Run("Terminal", "shell", null)}\n" +
                        $"deny.rmrf={Run("Bash", "shell", "rm -rf /tmp/x")}\n" +
                        $"default={Run("Write", "write", @"D:\ws\a.cs")}\n");
                });

                // ── G1 Validation：tasks.json 语义（JSONC/dependsOn/env/变量/process）+ 两种源 ──
                var ws = Path.Combine(dir, "validation-ws");
                Directory.CreateDirectory(Path.Combine(ws, ".vscode"));
                File.WriteAllText(Path.Combine(ws, ".vscode", "tasks.json"), """
                {
                  // JSONC 注释与尾逗号都要容忍
                  "version": "2.0.0",
                  "tasks": [
                    { "label": "prep", "type": "shell", "command": "echo PREP> ${workspaceFolder}\\prep.marker",
                      "options": { "env": { "PREP_TOKEN": "ok" } }, },
                    { "label": "echo-env", "type": "shell",
                      "command": "if exist \"${workspaceFolder}\\prep.marker\" (echo ORDER-OK WS=${workspaceFolder}) else (echo ORDER-MISSING)",
                      "dependsOn": ["prep"], },
                    { "label": "tool", "type": "process", "command": "cmd",
                      "args": ["/c", "echo", "PROCESS-OK"], },
                  ],
                }
                """);
                var runner = new Coax.Desktop.Services.TaskRunner(ws);
                var defs = runner.List();
                var dependsRun = await runner.RunAsync("echo-env", new Coax.Desktop.Services.TaskRunOptions(8000, 4096));
                var processRun = await runner.RunAsync("tool", new Coax.Desktop.Services.TaskRunOptions(8000, 4096));
                var truncRun = await runner.RunCommandAsync("echo ABCDEFGHIJ",
                    new Coax.Desktop.Services.TaskRunOptions(8000, 4));
                var timeoutRun = await runner.RunCommandAsync("ping -n 8 127.0.0.1",
                    new Coax.Desktop.Services.TaskRunOptions(600, 0));
                var scriptValidation = await new Coax.Desktop.Services.ValidationSettings(
                    true, "script", "", "echo VALIDATION-OK", 8000, 4096).RunAsync(ws);
                var taskValidation = await new Coax.Desktop.Services.ValidationSettings(
                    true, "task", "echo-env", "", 8000, 4096).RunAsync(ws);
                var disabledValidation = await new Coax.Desktop.Services.ValidationSettings(
                    false, "script", "", "echo NOPE", 8000, 4096).RunAsync(ws);

                await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenAutomationCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.AutomationPanel.ValidationEnabled = true;
                    _vm.AutomationPanel.ValidationSource = "script";
                    _vm.AutomationPanel.ValidationScript = "echo VALIDATION-UI-OK";
                    _vm.AutomationPanel.ValidationTimeoutMs = 8000;
                    _vm.AutomationPanel.ValidationMaxLogBytes = 4096;
                    _vm.AutomationPanel.RunValidationCommand.Execute(null);
                });
                await Task.Delay(1500);
                await ShotAsync(dir, "35-validation");
                await DumpTreeAsync(dir, "35-validation");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "35-validation.probe.txt"),
                        "tasks=" + string.Join(",", defs.Select(d => $"{d.Label}/{d.Type}/dep=[{string.Join("|", d.DependsOn)}]/env=[{string.Join("|", d.Env.Select(kv => kv.Key + "=" + kv.Value))}]")) + "\n" +
                        $"depends.ok={dependsRun.Ok}\ndepends.output='{dependsRun.Output.Trim()}'\n" +
                        $"depends.orderOk={dependsRun.Output.Contains("ORDER-OK")}\n" +
                        $"depends.hasWs={dependsRun.Output.Contains(ws)}\n" +
                        $"process.ok={processRun.Ok}\nprocess.output='{processRun.Output.Trim()}'\n" +
                        $"truncated='{truncRun.Output.Replace("\n", "\\n")}'\n" +
                        $"truncMarked={truncRun.Output.Contains("已截断")}\n" +
                        $"timeout.ok={timeoutRun.Ok}\ntimeout.error='{timeoutRun.Error}'\n" +
                        $"scriptValidation.ok={scriptValidation.Ok}\nscriptValidation.detail='{scriptValidation.Detail}'\n" +
                        $"scriptValidation.out='{scriptValidation.Output.Trim()}'\n" +
                        $"taskValidation.ok={taskValidation.Ok}\ntaskValidation.detail='{taskValidation.Detail}'\n" +
                        $"taskValidation.out='{taskValidation.Output.Trim()}'\n" +
                        $"disabled.ok={disabledValidation.Ok}\ndisabled.detail='{disabledValidation.Detail}'\n" +
                        $"ui.source={_vm?.AutomationPanel.ValidationSource}\n" +
                        $"ui.output='{_vm?.AutomationPanel.ValidationOutput.Replace("\n", "\\n")}'\n");
                });

                // ── A19 登录 / 鉴权：initialize.authMethods → ACP authenticate（mock 登录演练） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSettingsCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.AuthenticateCommand.Execute(_vm.AuthMethods.FirstOrDefault()));
                await Task.Delay(800);
                await ShotAsync(dir, "36-auth");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "36-auth.probe.txt"),
                        $"methods={_vm?.AuthMethods.Count}\n" +
                        "methodLabels=" + string.Join(" | ", _vm?.AuthMethods.Select(m => m.Label) ?? []) + "\n" +
                        $"status='{_vm?.AuthStatus}'\n" +
                        $"settingsOpen={_vm?.SettingsOpen}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));

                // ── C1 setPrimaryCreateLock：锁上后 primary 新建被拒（不写用户配置） ──
                var workersBefore = await Dispatcher.UIThread.InvokeAsync(() => _vm?.Workers.Count ?? -1);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ApplyPrimaryCreateLock(true, persist: false));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CreateWorkerCommand.Execute(null));
                await Task.Delay(900);
                await ShotAsync(dir, "37-create-lock");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var lockLine = _vm?.Diagnostics.Select(d => d.Text)
                        .FirstOrDefault(t => t.Contains("setPrimaryCreateLock", StringComparison.Ordinal)) ?? "<missing>";
                    File.WriteAllText(Path.Combine(dir, "37-create-lock.probe.txt"),
                        $"lock={_vm?.PrimaryCreateLock}\ntext='{_vm?.PrimaryCreateLockText}'\n" +
                        $"workersBefore={workersBefore}\nworkersAfter={_vm?.Workers.Count}\n" +
                        $"log='{lockLine}'\n");
                    _vm?.ApplyPrimaryCreateLock(false, persist: false);
                });

                // ── C4 worker 会话历史：磁盘列表按 worker sessionId 过滤，并可挂回复用 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (_vm.Workers.Count == 0) _vm.CreateWorkerCommand.Execute(null);
                    else _vm.SelectedWorker = _vm.Workers[0];
                });
                await Task.Delay(3000);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.SelectedWorker ??= _vm.Workers.FirstOrDefault();
                    _vm.OpenWorkerHistoryCommand.Execute(null);
                });
                await Task.Delay(1200);
                var diskSessions = ChatACP.WorkerServer.Core.Acp.GrokSessionDisk.ListSessions(
                    _vm?.Cwd ?? Directory.GetCurrentDirectory(), null).Sessions;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null || diskSessions.Count == 0) return;
                    var s = diskSessions[0];
                    _vm.LoadSessionCommand.Execute(new SessionListItem(s.SessionId, s.Title ?? "(未命名会话)",
                        "", s.NumMessages, s.ModelId));
                });
                await Task.Delay(2500);
                // 挂回后重新打开 worker 历史：新会话已进入该 worker 的已知集合，
                // 列表应只显示 1 条（磁盘 37 条中按 sessionId 过滤）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null || diskSessions.Count == 0) return;
                    _vm.CloseOverlaysCommand.Execute(null);
                    _vm.OpenWorkerHistoryCommand.Execute(null);
                });
                await Task.Delay(1500);
                await ShotAsync(dir, "38-worker-history");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var loadLine = _vm?.Diagnostics.Select(d => d.Text)
                        .FirstOrDefault(t => t.Contains("已载入会话", StringComparison.Ordinal)) ?? "<missing>";
                    File.WriteAllText(Path.Combine(dir, "38-worker-history.probe.txt"),
                        $"worker='{_vm?.SelectedWorker?.Id}'\nhistoryTitle='{_vm?.HistoryTitle}'\n" +
                        $"scope='{_vm?.HistoryScopeText}'\nscopeVisible={_vm?.IsWorkerHistory}\n" +
                        $"visibleSessions={_vm?.Sessions.Count}\ndiskSessions={diskSessions.Count}\n" +
                        $"tabs={_vm?.WorkerSessionTabs.Count}\nlog='{loadLine}'\n");
                });

                // ── R2 快捷键面（Ctrl+/ 浮层） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleShortcutsCommand.Execute(null));
                await Task.Delay(500);
                await ShotAsync(dir, "39-shortcuts");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "39-shortcuts.probe.txt"),
                        $"count={_vm?.ShortcutList.Count}\nopen={_vm?.ShortcutsOpen}\n" +
                        "rows=" + string.Join(" | ", _vm?.ShortcutList.Select(r => r.Keys + "=" + r.Action) ?? []) + "\n");
                    _vm?.ToggleShortcutsCommand.Execute(null);
                });

                // ── C16：Ctrl+Shift+F 全局落到文件树筛选框（不是只有终端内生效） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.CloseOverlaysCommand.Execute(null);
                    if (_vm is not null)
                    {
                        _vm.SidePaneOpen = false;
                        _vm.TerminalOpen = false;
                        _vm.InspectorOpen = false;
                    }
                    this.Focus();
                });
                await Task.Delay(350);
                var c16Handled = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs
                    {
                        RoutedEvent = KeyDownEvent,
                        Key = Key.F,
                        KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
                        Source = this,
                    };
                    this.RaiseEvent(args);
                    c16Handled = args.Handled;
                });
                await Task.Delay(700);
                await ShotAsync(dir, "39b-filetree-search");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                    var filter = this.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Name == "FtFilter");
                    var ok = c16Handled && ReferenceEquals(focused, filter) && _vm?.ShowFilesPanel == true;
                    File.WriteAllText(Path.Combine(dir, "39b-filetree-search.probe.txt"),
                        $"handled={c16Handled}\nfocusedName={(focused as Control)?.Name}\n" +
                        $"focusedIsFilter={ReferenceEquals(focused, filter)}\n" +
                        $"filesOpen={_vm?.ShowFilesPanel}\nshortcutListed={_vm?.ShortcutList.Any(s => s.Keys == "Ctrl+Shift+F")}\n" +
                        $"assert={(ok ? "OK" : "FAIL")}\n");
                });

                // ── R2 会话置顶 / 重命名编辑条（只读探针；置顶来回一次保持原状） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleHistoryCommand.Execute(null));
                await Task.Delay(1200);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var first = _vm.Sessions.FirstOrDefault();
                    if (first is not null)
                    {
                        _vm.RequestRenameSessionCommand.Execute(first);
                        var draft = _vm.RenameSessionTitle;
                        var opened = _vm.HasRenamingSession;
                        _vm.CancelRenameSessionCommand.Execute(null);
                        _vm.TogglePinSessionCommand.Execute(first);
                        var pinned = first.IsPinned;
                        var glyph = first.PinGlyph;
                        _vm.TogglePinSessionCommand.Execute(first);
                        File.WriteAllText(Path.Combine(dir, "40-history-pin.probe.txt"),
                            $"sessions={_vm.Sessions.Count}\nfirst='{first.Title}'\n" +
                            $"renameDraft='{draft}'\nrenameOpen={opened}\n" +
                            $"pinnedOnce={pinned}\nglyph='{glyph}'\npinnedNow={first.IsPinned}\n" +
                            $"pinsFile={File.Exists(Path.Combine(Coax.Desktop.Services.SharedConfig.Home, "pinned-sessions.json"))}\n");
                    }
                });
                await ShotAsync(dir, "40-history-pin");

                // ── R5 四区域布局：中缝 / 页头 / 面板边界实测 ──
                var layoutLines = new List<string>();
                void MeasureLayout(string state)
                {
                    if (_vm is null) return;
                    double Col(string name, int idx) =>
                        this.FindControl<Grid>(name)?.ColumnDefinitions.Count > idx
                            ? this.FindControl<Grid>(name)!.ColumnDefinitions[idx].ActualWidth : -1;
                    string BoundsOf(string name)
                    {
                        var control = this.FindControl<Control>(name);
                        if (control is null) return "<missing>";
                        // 隐藏面板的 Bounds 是上一次布局的陈旧值，不能当作当前几何。
                        return control.IsEffectivelyVisible ? control.Bounds.ToString() : "<hidden>";
                    }
                    layoutLines.Add(
                        $"[{state}] window={Bounds.Width:0.#}x{Bounds.Height:0.#} client={ClientSize.Width:0.#}x{ClientSize.Height:0.#}\n" +
                        $"  RootShell=[56,{Col("RootShell", 1):0.#},{Col("RootShell", 2):0.#},{Col("RootShell", 3):0.#}]\n" +
                        $"  AppShell=[{Col("AppShell", 0):0.#},{Col("AppShell", 1):0.#}]\n" +
                        $"  HeaderGrid=[56,{Col("HeaderGrid", 1):0.#},{Col("HeaderGrid", 2):0.#},{Col("HeaderGrid", 3):0.#},{Col("HeaderGrid", 4):0.#}]\n" +
                        $"  splitter={BoundsOf("ChatSplitter")} terminal={BoundsOf("TerminalPane")} " +
                        $"workbench={BoundsOf("WorkbenchPane")} inspector={BoundsOf("InspectorPane")}\n" +
                        $"  visible: files={_vm.ShowFilesPanel} workbench={_vm.ShowWorkbenchPanel} " +
                        $"terminal={_vm.ShowTerminalPanel} inspector={_vm.ShowInspectorPanel}");
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.CloseOverlaysCommand.Execute(null);
                    // 主区是「四选一」：先把三个覆盖面板收起，回到工作台 home。
                    _vm.SidePaneOpen = false;
                    _vm.TerminalOpen = false;
                    _vm.InspectorOpen = false;
                    MeasureLayout("chat-home");
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("chat-home-settled"));
                await ShotAsync(dir, "41-layout-workbench");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidePaneCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("files"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidePaneCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleTerminalCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("terminal"));
                await ShotAsync(dir, "41b-layout-terminal");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleTerminalCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleInspectorCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("inspector"));
                await ShotAsync(dir, "41c-layout-inspector");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleInspectorCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    _appShell.ColumnDefinitions[1].Width = new GridLength(640);
                    MeasureLayout("dragged-640");
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("dragged-640-set"));

                // ── R5b 整体窗口缩放：真鼠标按住右边缘往左拖，断言 Bounds.Width 实际变小 ──
                var resizeInfo = new List<string>();
                double winBefore = 0, winBeforeH = 0, winAfter = 0, winRestored = 0;
                var selfHandle = IntPtr.Zero;
                GetCursorPos(out var cursor0);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try { File.Delete(Path.Combine(dir, "41d-resize-events.log")); } catch (Exception) { }
                    // 取证进程通常在后台：先把自己抬到最前，再附到前台线程抢一次焦点，
                    // 否则注入的鼠标按下会落到别的窗口。
                    Topmost = true;
                    Activate();
                    selfHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                    if (selfHandle != IntPtr.Zero)
                    {
                        var fg = GetForegroundWindow();
                        if (fg != selfHandle)
                        {
                            var fgThread = GetWindowThreadProcessId(fg, out _);
                            var me = GetCurrentThreadId();
                            if (fgThread != 0 && fgThread != me)
                            {
                                AttachThreadInput(me, fgThread, true);
                                SetForegroundWindow(selfHandle);
                                BringWindowToTop(selfHandle);
                                AttachThreadInput(me, fgThread, false);
                            }
                            else SetForegroundWindow(selfHandle);
                        }
                        resizeInfo.Add($"foreground={GetForegroundWindow() == selfHandle} hwnd={selfHandle}");
                    }
                    winBefore = Bounds.Width;
                    winBeforeH = Bounds.Height;
                    if (this.FindControl<Panel>("ResizeHandles") is { } panel)
                    {
                        resizeInfo.Add($"handles={panel.Children.Count} hitTest={panel.IsHitTestVisible}");
                        foreach (var b in panel.Children.OfType<Border>())
                            resizeInfo.Add($"  {b.Tag}: cursor={b.Cursor} bounds={b.Bounds}");
                    }
                });
                await Task.Delay(500);
                var edgePoint = default(PixelPoint);
                var hitHandle = IntPtr.Zero;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    edgePoint = this.PointToScreen(new Point(Bounds.Width - 2, Bounds.Height / 2));
                    hitHandle = WindowFromPoint(new POINT { X = edgePoint.X, Y = edgePoint.Y });
                });
                resizeInfo.Add($"edgeScreen={edgePoint} hitSelf={(hitHandle == selfHandle)}");
                // BeginResizeDrag 会占住 UI 线程（Win32 模态缩放循环），鼠标动作必须放到后台线程。
                await Task.Run(async () =>
                {
                    SetCursorPos(edgePoint.X, edgePoint.Y);
                    await Task.Delay(200);
                    mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
                    try
                    {
                        await Task.Delay(250);
                        for (var i = 1; i <= 12; i++)
                        {
                            SetCursorPos(edgePoint.X - i * 20, edgePoint.Y);
                            await Task.Delay(50);
                        }
                        await Task.Delay(300);
                    }
                    finally
                    {
                        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
                    }
                });
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    winAfter = Bounds.Width;
                    MeasureLayout("window-resized");
                });
                await ShotAsync(dir, "41d-window-resize");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Topmost = false;
                    Width = winBefore;
                    Height = winBeforeH;
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    winRestored = Bounds.Width;
                    MeasureLayout("window-restored");
                });
                SetCursorPos(cursor0.X, cursor0.Y);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    resizeInfo.Insert(0, $"before={winBefore:0.#}x{winBeforeH:0.#}");
                    resizeInfo.Add($"after={winAfter:0.#}");
                    resizeInfo.Add($"restored={winRestored:0.#}");
                    var eventLog = Path.Combine(dir, "41d-resize-events.log");
                    resizeInfo.Add("events=" + (File.Exists(eventLog)
                        ? File.ReadAllText(eventLog).Trim().Replace("\n", " | ")
                        : "<none>"));
                    var ok = winBefore > 0 && winAfter < winBefore - 100 && winRestored > 0 &&
                             resizeInfo.Any(l => l.StartsWith("handles=8", StringComparison.Ordinal));
                    resizeInfo.Add($"assert={(ok ? "OK" : "FAIL")}");
                    File.WriteAllText(Path.Combine(dir, "41d-window-resize.probe.txt"),
                        string.Join("\n", resizeInfo) + "\n");
                });

                // 文件菜单取证：直接跑「最近工作区」的填充逻辑（不弹前台菜单），
                // 记录清单文件位置、当前工作区与生成的行，供零交互回归。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probe = new MenuItem { Header = "最近工作区" };
                    OnRecentSubmenuOpened(probe, new RoutedEventArgs());
                    var lines = new List<string>
                    {
                        "store=" + WorkspaceLauncher.StorePath,
                        "current=" + _vm?.Cwd,
                    };
                    foreach (var item in probe.Items.Cast<object>().OfType<MenuItem>())
                    {
                        var text = item.Header switch
                        {
                            TextBlock tb => tb.Text,
                            StackPanel sp => string.Join(" | ", sp.Children.OfType<TextBlock>().Select(t => t.Text)),
                            _ => item.Header?.ToString(),
                        };
                        lines.Add($"{text}  enabled={item.IsEnabled}");
                    }
                    File.WriteAllText(Path.Combine(dir, "41e-workspace-menu.probe.txt"),
                        string.Join("\n", lines) + "\n");
                });

                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "41-layout.probe.txt"), string.Join("\n", layoutLines) + "\n"));
            }

            await Dispatcher.UIThread.InvokeAsync(() => _vm?.NoteUi($"界面取证完成（{dir}）"));
        }
        catch (Exception ex)
        {
            try
            {
                // 取证中断必须留痕：否则只会看到「少了几张图」，看不出断点与原因。
                File.WriteAllText(Path.Combine(dir, "shot-error.txt"), ex.ToString());
                _vm?.NoteUi("界面取证失败：" + ex.Message);
            }
            catch (Exception) { /* 退出期竞态 */ }
        }
        finally
        {
            if (Program.ShotExit) Dispatcher.UIThread.Post(Close);
        }
    }

    /// <summary>composer 待发送缩略图 → 全窗灯箱（与 Markdown 图片同一条预览路径）。</summary>
    private void OnPendingImageClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ImageAttachment image) return;
        try
        {
            ImageLightbox.Show(TopLevel.GetTopLevel(this), new Avalonia.Media.Imaging.Bitmap(image.FilePath));
        }
        catch (Exception ex)
        {
            _vm?.NoteUi("图片预览失败：" + ex.Message);
        }
    }

    /// <summary>
    /// nx `.composer-shell:focus-within` 的等价实现：Border 自己不参与焦点，
    /// 用输入框（以及壳内下拉）的焦点事件回读焦点是否还落在壳内，切 `hasFocus` 类。
    /// </summary>
    private void OnComposerFocusChanged(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(UpdateComposerFocus, DispatcherPriority.Input);

    private void UpdateComposerFocus()
    {
        if (this.FindControl<Border>("ComposerShell") is not { } shell) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        shell.Classes.Set("hasFocus", focused is not null && IsInside(focused, shell));
    }

    private static bool IsInside(Visual node, Visual ancestor)
    {
        for (Visual? v = node; v is not null; v = v.GetVisualParent())
        {
            if (ReferenceEquals(v, ancestor)) return true;
        }
        return false;
    }

    /// <summary>把某一行滚到视口上方（取证用：工具批落在回合中段，不滚动看不到）。</summary>
    private void ScrollRowIntoView(TranscriptRow row)
    {
        if (_scroll is null) return;
        if (FindPresenter(this, row) is not { } presenter) return;
        if (presenter.TranslatePoint(new Point(0, 0), _scroll) is not { } point) return;
        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, _scroll.Offset.Y + point.Y - 40));
    }

    private static Visual? FindPresenter(Visual root, object dataContext)
    {
        foreach (var child in root.GetVisualChildren())
        {
            if (child is Avalonia.Controls.Presenters.ContentPresenter { DataContext: { } dc }
                && ReferenceEquals(dc, dataContext)) return child;
            if (FindPresenter(child, dataContext) is { } found) return found;
        }

        return null;
    }

    private async Task ShotAsync(string dir, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var width = (int)Math.Round(Bounds.Width);
        var height = (int)Math.Round(Bounds.Height);
        if (width <= 0 || height <= 0) return;
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96));
        bitmap.Render(this);
        var path = Path.Combine(dir, name + ".png");
        await Dispatcher.UIThread.InvokeAsync(() => bitmap.Save(path));
    }

    /// <summary>
    /// Geometry side-evidence for the screenshot: dump the visual tree with each node's arranged bounds.
    /// Readable numbers beat pixel guessing when checking whether a panel clips its content.
    /// </summary>
    private async Task DumpTreeAsync(string dir, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Visual root = _workbenchTabs is not null && _vm?.WorkbenchOpen == true ? _workbenchTabs : this;
            var sb = new System.Text.StringBuilder();
            var lines = 0;
            void Walk(Visual v, int depth)
            {
                if (depth > 24 || lines > 12000) return;
                var b = v.Bounds;
                var kind = v.GetType().Name;
                var classes = (v as StyledElement)?.Classes is { Count: > 0 } c ? "." + string.Join('.', c) : "";
                var nm = (v as Control)?.Name is { Length: > 0 } n ? "#" + n : "";
                var visible = v is Visual && v is Control ctl2 && !ctl2.IsVisible ? " hidden" : "";
                sb.Append(' ', depth * 2)
                    .Append(kind).Append(nm).Append(classes)
                    .Append(" [").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                    .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']')
                    .Append(visible)
                    .Append(MotionNote(v))
                    .AppendLine();
                lines++;
                foreach (var child in v.GetVisualChildren()) Walk(child, depth + 1);
            }
            Walk(root, 0);
            sb.AppendLine();
            sb.Append(DumpChains());
            File.WriteAllText(Path.Combine(dir, name + ".tree.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// 布局旁证：几个关键容器逐层打印祖先链（Bounds 在父级里的位置 / 期望尺寸 / 对齐 /
    /// Grid 行号列号 / 外边距 / 显式高度）。父子几何对不上时（例：主区面板只占半屏且贴底、
    /// 浮层落在窗口左上角），这一段能直接读出是哪一层改掉了尺寸或对齐，不必在 PNG 上猜。
    /// </summary>
    private static readonly string[] ChainProbes =
    [
        "WorkbenchPane", "CreateWorkerPopover", "WorkerHeadMenu",
    ];

    private string DumpChains()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var name in ChainProbes)
        {
            if (this.FindControl<Control>(name) is not { } target) continue;
            sb.Append("── chain: ").Append(name).AppendLine();
            Visual? v = target;
            while (v is not null)
            {
                var b = v.Bounds;
                sb.Append("   ").Append(v.GetType().Name);
                if ((v as Control)?.Name is { Length: > 0 } n) sb.Append('#').Append(n);
                if ((v as StyledElement)?.Classes is { Count: > 0 } c) sb.Append('.').Append(string.Join('.', c));
                sb.Append(" b=[").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                  .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']');
                if (v is Layoutable lay)
                {
                    sb.Append(" des=").Append((int)lay.DesiredSize.Width).Append('x').Append((int)lay.DesiredSize.Height)
                      .Append(" va=").Append(lay.VerticalAlignment)
                      .Append(" ha=").Append(lay.HorizontalAlignment)
                      .Append(" h=").Append(double.IsNaN(lay.Height) ? "auto" : lay.Height.ToString("0.##"))
                      .Append(" m=").Append(lay.Margin.ToString());
                }
                if (v is Control vc)
                {
                    sb.Append(" row=").Append(Avalonia.Controls.Grid.GetRow(vc))
                      .Append(" col=").Append(Avalonia.Controls.Grid.GetColumn(vc))
                      .Append(" rowSpan=").Append(Avalonia.Controls.Grid.GetRowSpan(vc));
                }
                if (v is Avalonia.Controls.Grid pg)
                {
                    sb.Append(" rows=").Append(pg.RowDefinitions.Count);
                    foreach (var rd in pg.RowDefinitions)
                    {
                        sb.Append('/').Append(rd.Height.ToString());
                    }
                }
                sb.AppendLine();
                v = v.GetVisualParent();
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Style side-evidence: dump the effective (computed) background / foreground / font / radius /
    /// padding of the controls mirrored from nx. Readable style numbers beat pixel guessing when
    /// judging whether a mirrored rule actually reached the Fluent template.
    /// </summary>
    private static readonly System.Collections.Generic.HashSet<string> ProbedClasses =
    [
        "header", "brandTitle", "brandSubtitle", "agentLabel", "statusPill", "statusText", "iconBtn", "usageText",
        "fileMenuBtn", "composerInput", "paneTab",
        "bubble", "user", "assistant", "bubbleLabel", "body", "msgCopy", "copied",
        "loadEarlier", "emptyState", "emptyArt", "emptyMark", "emptyTitle", "emptyHint",
        "emptyGlow", "emptyRing", "brandMark", "emptyBody", "suggestionChips", "suggestionChip",
        "rail", "bead", "batchBead", "statusLane", "toolSummary", "thoughtToggle", "toolDetail",
        "jumpWrap", "jumpBottom", "hasUnread", "toastItem",
        "usagePill", "usageDot", "composerShell", "composerToolbar", "headerSelect",
        "statusHalo", "statusDot", "donutTrack", "donutArc", "sendBtn", "reviewBtn",
        "selectChevron", "paneTab", "paneApp", "paneMain", "panelSep",
        "historyPopover", "historyRow", "historyDot", "backdropGlass",
        "configLabel", "configInput",
        "navTitle", "navRail", "navItem", "navRow", "rowBtn", "rowAvatar", "rowDot",
        "dutyRail", "dutyBadge", "dutyPill",
        "wfEditor", "wfGutter", "wfGutterText", "wfRunInput", "wfRunBtn", "wfRunWrap",
        "wfChip", "wfChipDot", "wfPhasePill", "wfStepBadge", "wfStepDot", "wfLog", "wfLogLine", "wfLogEmpty", "wfResult",
        "mdCode", "mdCodeHead", "mdCodeLang", "mdCodeText", "hunkCard", "editorTab", "editorTabLabel",
        "planTitle", "planBadge",
        "insApp", "insHeader", "insTitle", "insPill", "insDot", "insCounts",
        "insNav", "insNavSection", "insNavItem", "insNavItemMain", "insNavItemTitle", "insNavItemSub",
        "insBadge", "insStatusDot",
        "insEmpty", "insEmptyTitle", "insEmptyHint",
        "insRunView", "insRunHeader", "insRunName", "insRunMeta",
        "insCard", "insListTitle", "insKv", "insKvKey", "insKvVal",
        "insUsage", "insUsageBar", "insUsageFill", "insUsageUnknown",
        "insSteps", "insStepPill", "insStepDot", "insStepCount",
        "insTimeline", "insTimelineEmpty", "insTimelineMore", "insDashed",
        "insEventRow", "insEventTime", "insEventBadge", "insEventMsg",
        "insFooter", "insFooterBtn", "insFooterNote", "insFooterFileText",
        "elicitationCard", "elicProgress", "elicProgressText", "elicDots", "elicDotRing", "elicDot",
        "elicBody", "elicField", "elicLabel", "elicDesc", "elicInput", "elicCheck",
        "elicOptions", "elicOptionRing", "elicOption", "elicStrip", "elicMarker", "elicOptionBody",
        "elicOptionLabel", "elicOptionDesc", "elicNav", "elicNavBtn", "elicActions",
        "batchSummary", "batchChevron", "toolBatchList", "toolBatchItem", "batchBead", "batchLabel",
        "sessionTabs", "sessionTab", "sessionTabLabel", "tabBusyDot", "tabPermMark",
        "workerTranscript", "workerEmpty", "workerEmptyTitle", "workerView", "workflowView",
        "workerHead", "workerHeadBody", "chRow1", "chRow2", "runName", "runMeta", "chSelect",
        "sectionHead", "sectionHeadTitle", "sectionCount", "sectionHint", "navEmpty",
        "navBrandRow", "navBrandTitle", "navBrandMark", "navBrandDot", "navCollapse",
        "newWorker", "searchRow", "navSearch", "searchGlyph", "headIconBtn",
        "rowName", "rowSub", "rowGlyph", "navRailBar", "railAdd", "railWorker", "railBtn",
        "workerEmptyArt", "workerEmptyGlow", "workerEmptyRing", "workerEmptyBody", "workerEmptyMark",
        "navPopover", "navPopoverTitle", "popField", "fieldCaption", "popHint", "popSelect", "popInput",
        "popCheck", "dutyPills", "rowAgent", "relTime", "workerSuggestionChips", "workerSuggestionChip",
        "chMenu",
        "emptyKeys", "emptyKbd", "emptyKeyHint",
        // 文件查看器 / Markdown：取证时把这些类的实际前景、字号、底色打进 style.txt。
        "keyword", "string", "comment", "number", "symbol", "codeLineNo", "viewerLine", "termRow",
        "miniBtn", "pathBtn", "railAdd", "railWorker", "elicNavBtn", "insFooterBtn",
        "mdText", "mdH1", "mdH2", "mdH3", "mdBullet", "mdTask", "mdQuote", "mdQuoteText",
        "mdRule", "mdCode", "mdCodeHead", "mdCodeLang", "mdCodeText",
        "mdTable", "mdTableCell", "mdTableHead", "mdTableCellBox", "mdTableHeadBox",
        "mdImage", "mdImageAlt", "mdLink",
    ];

    /// <summary>dump 用的短文本（压掉换行、截断），让控件当前值可以直接读出来。
    /// Markdown 行是 Inlines 而非 Text，按 Run 串起来才能读到实际内容。</summary>
    private static string Quote(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "-";
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 48 ? flat : flat[..48] + "…";
    }

    private static string QuoteText(TextBlock tb)
    {
        var text = tb.Text;
        if (string.IsNullOrEmpty(text) && tb.Inlines is { Count: > 0 })
            text = string.Concat(tb.Inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
        return Quote(text);
    }

    private static string ShadowText(Avalonia.Media.BoxShadows shadows)
    {
        if (shadows.Count == 0) return "-";
        var parts = new List<string>(shadows.Count);
        for (var i = 0; i < shadows.Count; i++)
        {
            var x = shadows[i];
            parts.Add(FormattableString.Invariant(
                $"{x.OffsetX:0.##},{x.OffsetY:0.##},{x.Blur:0.##},{x.Spread:0.##} #{x.Color.A:X2}{x.Color.R:X2}{x.Color.G:X2}{x.Color.B:X2}"));
        }
        return string.Join(';', parts);
    }

    private static string BrushText(Avalonia.Media.IBrush? brush) => brush switch
    {
        null => "-",
        Avalonia.Media.SolidColorBrush s => "#" + s.Color.A.ToString("X2") + s.Color.R.ToString("X2") + s.Color.G.ToString("X2") + s.Color.B.ToString("X2"),
        Avalonia.Media.Immutable.ImmutableSolidColorBrush i => "#" + i.Color.A.ToString("X2") + i.Color.R.ToString("X2") + i.Color.G.ToString("X2") + i.Color.B.ToString("X2"),
        Avalonia.Media.LinearGradientBrush => "linear",
        _ => brush.GetType().Name,
    };

    private static string ThicknessText(Avalonia.Thickness t) =>
        t.Left == t.Right && t.Top == t.Bottom
            ? t.Left.ToString("0.##")
            : t.Left.ToString("0.##") + "," + t.Top.ToString("0.##") + "," + t.Right.ToString("0.##") + "," + t.Bottom.ToString("0.##");

    private async Task DumpStylesAsync(string dir, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var sb = new System.Text.StringBuilder();
            var lines = 0;
            void Walk(Visual v, bool underProbed)
            {
                if (lines > 6000) return; // 文件查看器的代码 token 会把行数顶到几千，上限放宽
                var hit = (v is StyledElement s0 && s0.Classes.Count > 0 && s0.Classes.Any(ProbedClasses.Contains))
                    // 模板里的下拉箭头没有类名，按名字单独捞出来确认它已塌陷（DesiredSize 归零）。
                    || v is Control { Name: "DropDownGlyph" };
                if ((hit || (underProbed && v is TextBlock)) && v is StyledElement se)
                {
                    var b = v.Bounds;
                    var hidden = v is Control c2 && !c2.IsVisible ? " hidden" : "";
                    sb.Append(v.GetType().Name).Append('.').Append(string.Join('.', se.Classes))
                      .Append(" [").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                      .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']').Append(hidden);
                    switch (v)
                    {
                        case Coax.Desktop.Controls.BackdropGlass frost:
                            sb.Append(" frost=").Append(frost.FrostProbe);
                            break;
                        case Border bd:
                            sb.Append(" bg=").Append(BrushText(bd.Background))
                              .Append(" line=").Append(BrushText(bd.BorderBrush))
                              .Append(" lw=").Append(ThicknessText(bd.BorderThickness))
                              .Append(" r=").Append(bd.CornerRadius.ToString())
                              .Append(" pad=").Append(ThicknessText(bd.Padding))
                              .Append(" sh=").Append(ShadowText(bd.BoxShadow));
                            break;
                        case Avalonia.Controls.Primitives.TemplatedControl tc:
                            sb.Append(" bg=").Append(BrushText(tc.Background))
                              .Append(" line=").Append(BrushText(tc.BorderBrush))
                              .Append(" lw=").Append(ThicknessText(tc.BorderThickness))
                              .Append(" r=").Append(tc.CornerRadius.ToString())
                              .Append(" pad=").Append(ThicknessText(tc.Padding))
                              .Append(" fs=").Append(tc.FontSize.ToString("0.##"))
                              .Append(" font=").Append(tc.FontFamily.Name);
                            // hover 反馈大多写在 `/template/ ContentPresenter` 上，按钮自身的 Background
                            // 读不到变化；把模板底也打出来，悬停前后可直接对比。
                            if (v is Button btn)
                            {
                                var tpl = btn.GetVisualDescendants()
                                    .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                                sb.Append(" tpl-bg=").Append(BrushText(tpl?.Background))
                                  .Append(" tpl-line=").Append(BrushText(tpl?.BorderBrush))
                                  .Append(" opacity=").Append(btn.Opacity.ToString("0.##"));
                            }
                            break;
                        case Panel p:
                            sb.Append(" bg=").Append(BrushText(p.Background));
                            break;
                        case TextBlock tb:
                            sb.Append(" fg=").Append(BrushText(tb.Foreground))
                              .Append(" fs=").Append(tb.FontSize.ToString("0.##"))
                              .Append(" fw=").Append(tb.FontWeight.ToString())
                              .Append(" font=").Append(tb.FontFamily.Name)
                              .Append(" pad=").Append(ThicknessText(tb.Padding))
                              .Append(" text=\"").Append(QuoteText(tb)).Append('"');
                            break;
                        case Avalonia.Controls.Shapes.Shape sh:
                            sb.Append(" fill=").Append(BrushText(sh.Fill))
                              .Append(" stroke=").Append(BrushText(sh.Stroke))
                              .Append(" sw=").Append(sh.StrokeThickness.ToString("0.##"));
                            // 弧线（donutArc）要看得出扫角：StreamGeometry 不回读路径文本，
                            // 能判定的是包围盒——弧从 12 点起顺时针，pct=1 时弦宽约 r*sin(3.6°)=0.38。
                            if (sh is Avalonia.Controls.Shapes.Path { Data: { } shapePath })
                            {
                                var pb = shapePath.Bounds;
                                sb.Append(" bounds=").Append(FormattableString.Invariant(
                                    $"({pb.X:0.##},{pb.Y:0.##} {pb.Width:0.##}x{pb.Height:0.##})"));
                            }
                            break;
                    }
                    // 下拉当前值 + 选项数：几何 dump 里补上“选中了哪个”（nx select 的 value）。
                    if (v is Avalonia.Controls.ComboBox combo)
                    {
                        sb.Append(" sel=").Append(Quote(combo.SelectedItem?.ToString()))
                          .Append(" items=").Append(combo.ItemCount);
                    }
                    sb.AppendLine();
                    lines++;
                }
                foreach (var child in v.GetVisualChildren()) Walk(child, underProbed || hit);
            }
            Walk(this, false);
            // composer 输入框的模板边框没有类名，但它是「输入时整块变黑 + 蓝框」的来源，
            // 按 PART_BorderElement 的名字单独取证；focus 与否都记录。
            if (this.FindControl<TextBox>("ComposerInput") is { } composer
                && composer.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_BorderElement") is { } part)
            {
                sb.Append("PROBE composerInput.PART_BorderElement bg=").Append(BrushText(part.Background))
                  .Append(" line=").Append(BrushText(part.BorderBrush))
                  .Append(" lw=").Append(ThicknessText(part.BorderThickness))
                  .Append(" focused=").Append(composer.IsFocused)
                  .AppendLine();
            }
            File.WriteAllText(Path.Combine(dir, name + ".style.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// 动效旁证：把节点的当前不透明度与变换矩阵读进 dump。动画/过渡进行中时这里就是中间值，
    /// 比在 PNG 上量像素可靠（例：spinner 的 RotateTransform.Angle、弹层进场的 translate+scale）。
    /// 只在「非恒等变换」或「挂了过渡」时才写，免得 dump 每行都拖一串数字。
    /// </summary>
    private static string MotionNote(Visual v)
    {
        var sb = new System.Text.StringBuilder();
        if (v.Opacity < 1)
        {
            sb.Append(" op=").Append(v.Opacity.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (v.RenderTransform is not { } t) return sb.ToString();
        var m = t.Value;
        var transitions = v is Avalonia.Animation.Animatable { Transitions.Count: > 0 };
        if (m.IsIdentity && !transitions) return sb.ToString();

        sb.Append(" tf=").Append(t.GetType().Name).Append(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $" m[{m.M11:0.###} {m.M12:0.###} {m.M21:0.###} {m.M22:0.###} {m.M31:0.##} {m.M32:0.##}]"));
        return sb.ToString();
    }

    private static string Sanitize(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray();
        return new string(chars).Trim('-');
    }

    /// <summary>
    /// 关窗前先跑一次收尾（MCP 宿主 / worker 池 / workflow 引擎 / 浏览器 / 自动化 / 桥）。
    /// 先取消这次关闭，等收尾完成后再真正关，避免批次未落盘或清单文件残留。
    /// </summary>
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownStarted || _vm is null) return;
        _shutdownStarted = true;
        e.Cancel = true;
        Dispatcher.UIThread.Post(async () =>
        {
            try { await _vm.ShutdownAsync(); } catch (Exception) { /* 退出期竞态 */ }
            Close();
        });
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void Hook()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        _vm = vm;
        HookWallpapers();
        // 中缝拖动只改 AppShell 的列宽；壁纸层（RootShell）与页头分段（HeaderGrid）跟随同步，
        // 否则拖动后 Chat 壁纸/页头会停在旧的 568 宽度上。
        if (this.FindControl<Grid>("AppShell") is { } appShell)
        {
            _appShell = appShell;
            _appShell.LayoutUpdated -= OnAppShellLayoutUpdated;
            _appShell.LayoutUpdated += OnAppShellLayoutUpdated;
        }
        // 附件按钮的文件选择器：VM 侧只认一个「取路径」的回调，宿主 API 留在这里。
        vm.FilePicker = PickAttachmentPathAsync;
        _scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
        _workbenchTabs = this.FindControl<TabControl>("WorkbenchTabs");
        SyncResizeHandles();
        SyncNarrowChrome();
        // 主区四个面板共用 workersUiTheme 主题包（ChatACP 原版：编辑器区各 webview 独立应用侧包）。
        ApplyWorkersResources(vm);
        vm.PropertyChanged -= OnViewModelPropertyChanged;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.ScrollRequested -= OnScrollRequested;
        vm.ScrollRequested += OnScrollRequested;
        vm.ComposerFocusRequested -= OnComposerFocusRequested;
        vm.ComposerFocusRequested += OnComposerFocusRequested;
        vm.FileTreeSearchFocusRequested -= OnFileTreeSearchFocusRequested;
        vm.FileTreeSearchFocusRequested += OnFileTreeSearchFocusRequested;
        vm.CopyRequested -= OnCopyRequested;
        vm.CopyRequested += OnCopyRequested;
        if (_scroll is not null)
        {
            _scroll.ScrollChanged -= OnTranscriptScrollChanged;
            _scroll.ScrollChanged += OnTranscriptScrollChanged;
        }
        // 用量条轨宽要回读给 VM：Avalonia 没有百分比宽度绑定（nx `.ins-usage-fill{width:pct}`）。
        if (this.FindControl<Border>("InsUsageBar") is { } insBar)
        {
            insBar.SizeChanged -= OnInsUsageBarSized;
            insBar.SizeChanged += OnInsUsageBarSized;
        }
        HookFlyouts();
    }

    /// <summary>
    /// 两枚锚定浮层（新建 Worker 弹层 / worker 头 ⋮ 菜单）的定位挂在它们自己的 `IsVisible` 变更上：
    /// Render 优先级高于 Background（见 `OnViewModelPropertyChanged` 那条兜底），若推迟一拍再量，
    /// 浮层会先在 Margin 的兜底值上渲染一帧再跳位。同步定位则第一帧就在锚点下方。
    /// </summary>
    private void HookFlyouts()
    {
        foreach (var name in new[] { "CreateWorkerPopover", "WorkerHeadMenu" })
        {
            if (this.FindControl<Border>(name) is not { } flyout) continue;
            flyout.PropertyChanged -= OnFlyoutPropertyChanged;
            flyout.PropertyChanged += OnFlyoutPropertyChanged;
        }
        // 可见期间每次布局收尾都重新对位，见 `OnWindowLayoutUpdated`。
        LayoutUpdated -= OnWindowLayoutUpdated;
        LayoutUpdated += OnWindowLayoutUpdated;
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
        if (_vm?.IsCreateWorkerOpen == true || _vm?.IsWorkerMenuOpen == true) PlaceFlyouts();
    }

    /// <summary>弹系统文件选择器，返回本地路径（非本地 provider 返回 null，VM 会提示）。</summary>
    private async Task<string?> PickAttachmentPathAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择附件",
            AllowMultiple = false,
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private void OnInsUsageBarSized(object? sender, SizeChangedEventArgs e)
    {
        if (_vm is not null) _vm.InsUsageTrackWidth = e.NewSize.Width;
    }


    // 换主题时把新的工作台主题包挂到面板上（nx 改 `theme.workersUiTheme` 后 Workers 面板整体换色）。
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // nx `.modal{backdrop-filter:blur(10px) saturate(1.05)}`：覆盖层打开时遮罩之下整块内容磨砂。
        // saturate 在 Avalonia 没有对应量，略去；半径直接取 nx 的 10px。
        if (e.PropertyName == nameof(MainWindowViewModel.AnyOverlayOpen))
        {
            if (this.FindControl<Panel>("AppContent") is { } appContent)
            {
                appContent.Effect = _vm?.AnyOverlayOpen == true
                    ? new Avalonia.Media.BlurEffect { Radius = 10 }
                    : null;
            }
            return;
        }

        // 两枚锚定浮层的定位见 `HookFlyouts`（挂在浮层自己的 IsVisible 上）。这里只作兜底：
        // 两个标志都开着时再翻一次 VM 属性（例如切换标签页重建可视树），兜底会补齐 Margin。
        if (e.PropertyName is nameof(MainWindowViewModel.IsCreateWorkerOpen)
            or nameof(MainWindowViewModel.IsWorkerMenuOpen))
        {
            PlaceFlyouts();
            return;
        }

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
        if (_vm.IsCreateWorkerOpen)
        {
            // 展开 / 收起两态各有一枚「新建 Worker」键，互斥可见；隐藏那一枚从未排布过（bounds 恒为 0×0）。
            PlaceFlyout(this.FindControl<Border>("CreateWorkerPopover"),
                PickAnchor("NewWorkerButton", "RailNewButton"));
        }
        if (_vm.IsWorkerMenuOpen)
        {
            PlaceFlyout(this.FindControl<Border>("WorkerHeadMenu"),
                PickAnchor("WorkerMoreButton"));
        }
    }

    /// <summary>按候选顺序取第一个真正可见且已排布（宽度非零）的锚点。</summary>
    private Button? PickAnchor(params string[] names)
    {
        foreach (var name in names)
        {
            if (this.FindControl<Button>(name) is { IsEffectivelyVisible: true } b && b.Bounds.Width > 0)
                return b;
        }
        return null;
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
        double top = at.Value.Y + 6;
        // 定位落在浮层带的 Canvas 上（`Canvas.Left/Top`），不用 Margin：见 MainWindow.axaml 里
        // 「浮层撑大 Auto 行」的注释。只在结果变化时赋值，避免每次布局都再排一次。
        double curLeft = Canvas.GetLeft(flyout);
        double curTop = Canvas.GetTop(flyout);
        if (double.IsNaN(curLeft) || Math.Abs(curLeft - left) > 0.5) Canvas.SetLeft(flyout, left);
        if (double.IsNaN(curTop) || Math.Abs(curTop - top) > 0.5) Canvas.SetTop(flyout, top);
    }

    // 滚动位置回读给 VM：决定「滚动到底 / 未读」按钮是否出现（nx `.jump-bottom`）。
    // 只把「用户主动滚动」当作离开底部；内容变高触发的 ScrollChanged 不能算未读。
    private void OnTranscriptScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_vm is null || _scroll is null) return;
        var remaining = _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height);
        if (remaining < 12)
        {
            _vm.ReportAtBottom(true);
            return;
        }
        if (Math.Abs(e.OffsetDelta.Y) > 0.5) _vm.ReportAtBottom(false);
    }

    private void OnCopyRequested(string text) =>
        Dispatcher.UIThread.Post(() => _ = CopyToClipboardAsync(text));

    private async Task CopyToClipboardAsync(string text)
    {
        try
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        }
        catch (Exception) { /* 剪贴板被其它进程占用时静默 */ }
    }

    // 事件可能从会话后台线程抛出，ScrollToEnd 必须回 UI 线程执行。
    private void OnScrollRequested() => Dispatcher.UIThread.Post(() => _scroll?.ScrollToEnd());

    private Grid? _appShell;
    private double _syncedChatWidth = -1;

    /// <summary>Chat 列宽变化后同步外层壁纸栅格与页头分段（GridSplitter 只动 AppShell）。</summary>
    private void OnAppShellLayoutUpdated(object? sender, EventArgs e)
    {
        if (_appShell is null) return;
        var width = _appShell.ColumnDefinitions[1].ActualWidth;
        if (width <= 0 || Math.Abs(width - _syncedChatWidth) < 0.5) return;
        _syncedChatWidth = width;
        SyncGridColumn("RootShell", 1, width);
        SyncGridColumn("HeaderGrid", 1, width);
    }

    private void SyncGridColumn(string gridName, int index, double width)
    {
        if (this.FindControl<Grid>(gridName) is not { } grid) return;
        if (grid.ColumnDefinitions.Count <= index) return;
        grid.ColumnDefinitions[index].Width = new GridLength(width);
    }

    /// <summary>C2 计划反馈：把焦点交回主 composer 输入框。</summary>
    private void OnComposerFocusRequested()
    {
        if (this.FindControl<TextBox>("ComposerInput") is not { } input) return;
        Dispatcher.UIThread.Post(() =>
        {
            input.Focus();
            input.CaretIndex = input.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    /// <summary>C16：Ctrl+Shift+F 打开文件树后，把焦点放到筛选框并全选，直接输入即筛。</summary>
    private void OnFileTreeSearchFocusRequested() => Dispatcher.UIThread.Post(() =>
    {
        var filter = this.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "FtFilter");
        if (filter is null) return;
        filter.Focus();
        filter.SelectAll();
    }, DispatcherPriority.Background);

    /// <summary>焦点是否落在终端面板内（决定 Ctrl+Shift+F 归终端搜索还是文件树搜索）。</summary>
    private bool IsTerminalFocused()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        return focused is Visual visual &&
               visual.GetSelfAndVisualAncestors().Any(a => a is TerminalPanel);
    }

    /// <summary>点遮罩关掉全部覆盖层（与 ChatACP 的浮层行为一致）。</summary>
    private void OnScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        _vm?.CloseOverlaysCommand.Execute(null);
        e.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (ctrl && e.Key == Key.Enter)
        {
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.K) { _vm.TogglePaletteCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.H) { _vm.ToggleHistoryCommand.Execute(null); e.Handled = true; return; }

        // C16：Ctrl+Shift+F 打开文件树并对筛选框聚焦；焦点在终端里时让终端做回滚搜索（同键分区，不冲突）。
        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.F)
        {
            if (IsTerminalFocused()) return;
            _vm.FocusFileTreeSearchCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.I) { _vm.ToggleInspectorCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.W) { _vm.ToggleWorkbenchCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.OemComma) { _vm.ToggleSettingsCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.N) { _vm.NewSessionCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.R) { _vm.RestartCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.B) { _vm.ToggleSidePaneCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Oem3) { _vm.ToggleTerminalCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && (e.Key == Key.Oem2 || e.Key == Key.Divide))
        {
            _vm.ToggleShortcutsCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // 粘贴：剪贴板里有文件/位图时转成 @路径 引用（ChatACP 的粘贴文件解析），
        // 否则按纯文本粘到光标处。必须在隧道段拦截，这里拿不到 async 的默认粘贴时机。
        if (ctrl && e.Key == Key.V && e.Source is TextBox { Name: "ComposerInput" } composer)
        {
            e.Handled = true;
            _ = PasteAndReportAsync(_vm, composer);
            return;
        }

        if (e.Key == Key.Escape)
        {
            // 先关闭可见浮层（palette/history/settings/diff），再关 SidePane / 终端面板。
            if (!_vm.AnyOverlayOpen)
            {
                if (_vm.SidePaneOpen) _vm.ToggleSidePaneCommand.Execute(null);
                if (_vm.TerminalOpen) _vm.ToggleTerminalCommand.Execute(null);
            }
            _vm.CloseOverlaysCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 把剪贴板内容粘进 composer：文件 → <c>@相对路径</c> 引用；位图 → 落盘为临时 PNG 后同样走引用；
    /// 纯文本 → 原位插入（替换选区）。三者在同一次粘贴里按「文件 &gt; 位图 &gt; 文本」取第一个非空来源。
    /// 返回空串表示已处理；非空表示剪贴板不可用（原因），调用方据此决定是否提示。
    /// </summary>
    private static async Task<string> PasteIntoComposerAsync(MainWindowViewModel vm, TextBox input)
    {
        var clipboard = TopLevel.GetTopLevel(input)?.Clipboard;
        if (clipboard is null) return "no-clipboard";

        // 剪贴板是全局独占资源：别的进程正打开时 Avalonia 会抛 CLIPBRD_E_CANT_OPEN。
        // 重试几次，仍失败就按「剪贴板不可用」返回，不让一次 Ctrl+V 把异常抛到 UI 线程顶层。
        IAsyncDataTransfer? data = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                data = await clipboard.TryGetDataAsync();
                break;
            }
            catch (COMException)
            {
                if (attempt == 2) return "clipboard-busy";
                await Task.Delay(120);
            }
        }

        if (data is null) return "clipboard-empty";
        return await PasteDataIntoComposerAsync(vm, input, data);
    }

    /// <summary>
    /// 粘贴的数据分支：文件 → <c>@相对路径</c> 引用；位图 → 落盘为临时 PNG 后同样走引用；
    /// 纯文本 → 原位插入（替换选区）。与剪贴板来源解耦，取证可构造内存 <see cref="IAsyncDataTransfer"/> 直接验证。
    /// </summary>
    internal static async Task<string> PasteDataIntoComposerAsync(
        MainWindowViewModel vm, TextBox input, IAsyncDataTransfer data)
    {
        try
        {
            var files = await data.TryGetFilesAsync();
            if (files is { Length: > 0 })
            {
                var mentions = files
                    .Select(f => f.TryGetLocalPath())
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Select(p => vm.MentionPath(p!))
                    .Where(s => s.Length > 0)
                    .ToList();
                if (mentions.Count > 0)
                {
                    InsertText(input, string.Join(" ", mentions));
                    return "";
                }
            }

            var bitmap = await data.TryGetBitmapAsync();
            if (bitmap is not null)
            {
                var path = Path.Combine(Path.GetTempPath(), $"coax-paste-{DateTime.Now:HHmmssfff}.png");
                bitmap.Save(path);
                var mention = vm.MentionPath(path);
                if (mention.Length > 0) InsertText(input, mention);
                return "";
            }

            var text = await data.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text)) InsertText(input, text);
        }
        catch (COMException)
        {
            return "clipboard-busy";
        }

        return "";
    }

    /// <summary>Ctrl+V 入口：剪贴板被别的进程占住时给一条提示，避免按下后毫无反应。</summary>
    private static async Task PasteAndReportAsync(MainWindowViewModel vm, TextBox input)
    {
        var status = await PasteIntoComposerAsync(vm, input);
        if (status.Length > 0) vm.NoteUi("剪贴板暂不可用：" + status);
    }

    /// <summary>按 Avalonia 的选区语义插入文本（有选区则替换）。</summary>
    private static void InsertText(TextBox input, string text)
    {
        if (input.SelectionStart != input.SelectionEnd)
        {
            input.SelectedText = text;
            return;
        }
        var caret = Math.Clamp(input.CaretIndex, 0, input.Text?.Length ?? 0);
        input.Text = (input.Text ?? "").Insert(caret, text);
        input.CaretIndex = caret + text.Length;
    }
}
