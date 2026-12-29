using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 源代码管理页：列表、树与 Git 操作全部走 <see cref="SourceControlViewModel"/>。
/// 三块区块（Changes / Repositories / Graph）与 Git Output 的分界在这里拖动：
/// 高度写回 VM 的偏好值（与布局清单同一条持久化链），面板按实际可用高度等比应用。
/// </summary>
public partial class SourceControlPanel : UserControl
{
    /// <summary>分隔条行高：与 XAML 的 RowDefinitions / 输出分隔条一致。</summary>
    private const double SplitterRowHeight = 5;

    /// <summary>折叠区块只留组行（.scmGroup 的 MinHeight 24 + 上下边距）。</summary>
    private const double CollapsedBlockHeight = 28;

    private SourceControlViewModel? _vm;
    private bool _applyingRows;

    private bool _sectionDragging;
    private int _sectionDragPair;
    private double _sectionDragStartY;
    private double _sectionDragStartFirst;
    private double _sectionDragStartSecond;

    private bool _outputDragging;
    private double _outputDragStartY;
    private double _outputDragStartHeight;

    public SourceControlPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => AttachViewModel();
        AttachedToVisualTree += (_, _) =>
        {
            BindSplitterTail("ScmChangesSplitter");
            BindSplitterTail("ScmGraphSplitter");
            if (this.FindControl<Border>("ScmOutputSplitter") is { } outputSplitter)
                outputSplitter.AddHandler(PointerCaptureLostEvent, (_, _) => FinishOutputDrag(),
                    RoutingStrategies.Bubble, handledEventsToo: true);
            AttachViewModel();
            ApplySectionRows();
        };
    }

    /// <summary>丢了指针捕获（切窗口 / 弹层抢指针）也要收尾：行高照样写回布局清单。</summary>
    private void BindSplitterTail(string name)
    {
        if (this.FindControl<Border>(name) is not { } splitter) return;
        splitter.AddHandler(PointerCaptureLostEvent, (_, _) =>
        {
            if (!_sectionDragging) return;
            _sectionDragging = false;
            CommitSectionRows();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void AttachViewModel()
    {
        if (ReferenceEquals(_vm, DataContext)) return;
        if (_vm is not null) _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = DataContext as SourceControlViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnViewModelPropertyChanged;
        ApplySectionRows();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SourceControlViewModel.RepositoriesExpanded)
            or nameof(SourceControlViewModel.GraphExpanded)
            or nameof(SourceControlViewModel.ChangesSectionHeight)
            or nameof(SourceControlViewModel.RepositoriesSectionHeight)
            or nameof(SourceControlViewModel.GraphSectionHeight))
            ApplySectionRows();
    }

    private void OnScmSectionsSizeChanged(object? sender, SizeChangedEventArgs e) => ApplySectionRows();

    /// <summary>
    /// 三块区块的行高：折叠的块固定为组行高度，其余按 VM 的偏好值等比分配可用高度。
    /// 面板尺寸变化时同一条公式，所以切换工作区 / 改右栏宽度后分界位置成比例保持。
    /// </summary>
    internal void ApplySectionRows()
    {
        if (_applyingRows || _sectionDragging) return;
        if (DataContext is not SourceControlViewModel vm) return;
        if (this.FindControl<Grid>("ScmSections") is not { } grid || grid.RowDefinitions.Count < 5) return;
        var total = grid.Bounds.Height;
        if (!(total > 0)) return;

        _applyingRows = true;
        try
        {
            var available = Math.Max(0, total - 2 * SplitterRowHeight);
            var repositoriesExpanded = vm.RepositoriesExpanded;
            var graphExpanded = vm.GraphExpanded;
            var fixedHeight = (repositoriesExpanded ? 0 : CollapsedBlockHeight) +
                              (graphExpanded ? 0 : CollapsedBlockHeight);
            var flexible = Math.Max(0, available - fixedHeight);

            var changesWeight = Math.Max(1, vm.ChangesSectionHeight);
            var repositoriesWeight = repositoriesExpanded ? Math.Max(1, vm.RepositoriesSectionHeight) : 0;
            var graphWeight = graphExpanded ? Math.Max(1, vm.GraphSectionHeight) : 0;
            var weightSum = changesWeight + repositoriesWeight + graphWeight;

            var changes = flexible;
            var repositories = CollapsedBlockHeight;
            var graph = CollapsedBlockHeight;
            if (weightSum > 0)
            {
                var unit = flexible / weightSum;
                changes = unit * changesWeight;
                if (repositoriesExpanded) repositories = unit * repositoriesWeight;
                if (graphExpanded) graph = unit * graphWeight;
            }

            // 展开态区块的下限：低于它就从当前最高的那一行借（面板太矮时也无法同时满足，按顺序让位）。
            for (var pass = 0; pass < 3; pass++)
            {
                var deficit = 0.0;
                if (changes < ScmSectionMetrics.MinSectionHeight)
                {
                    deficit += ScmSectionMetrics.MinSectionHeight - changes;
                    changes = ScmSectionMetrics.MinSectionHeight;
                }
                if (repositoriesExpanded && repositories < ScmSectionMetrics.MinSectionHeight)
                {
                    deficit += ScmSectionMetrics.MinSectionHeight - repositories;
                    repositories = ScmSectionMetrics.MinSectionHeight;
                }
                if (graphExpanded && graph < ScmSectionMetrics.MinSectionHeight)
                {
                    deficit += ScmSectionMetrics.MinSectionHeight - graph;
                    graph = ScmSectionMetrics.MinSectionHeight;
                }
                if (deficit <= 0) break;
                // 从最高的那一行扣，扣到 0 为止（下一轮继续处理仍不足的块）。
                while (deficit > 0.5)
                {
                    var donor = changes >= repositories && changes >= graph ? 0
                        : repositories >= graph ? 1 : 2;
                    var take = Math.Min(deficit, (donor switch
                    {
                        0 => changes,
                        1 => repositories,
                        _ => graph,
                    }) - CollapsedBlockHeight);
                    if (take <= 0) break;
                    switch (donor)
                    {
                        case 0: changes -= take; break;
                        case 1: repositories -= take; break;
                        default: graph -= take; break;
                    }
                    deficit -= take;
                }
            }

            grid.RowDefinitions[0].Height = new GridLength(Math.Max(0, changes));
            grid.RowDefinitions[2].Height = new GridLength(Math.Max(0, repositories));
            grid.RowDefinitions[4].Height = new GridLength(Math.Max(0, graph));

            if (this.FindControl<Border>("ScmChangesSplitter") is { } changesSplitter)
                changesSplitter.IsVisible = repositoriesExpanded;
            if (this.FindControl<Border>("ScmGraphSplitter") is { } graphSplitter)
                graphSplitter.IsVisible = repositoriesExpanded && graphExpanded;
        }
        finally
        {
            _applyingRows = false;
        }
    }

    // ── 三块区块之间的分界：普通 Border 拖动（行 0↔2、2↔4），松手写回布局清单 ──

    private void OnScmSectionSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SourceControlViewModel vm) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (this.FindControl<Grid>("ScmSections") is not { } grid || grid.RowDefinitions.Count < 5) return;
        var pair = ReferenceEquals(sender, this.FindControl<Border>("ScmGraphSplitter")) ? 1 : 0;
        _sectionDragging = true;
        _sectionDragPair = pair;
        _sectionDragStartY = e.GetPosition(this).Y;
        _sectionDragStartFirst = RowHeight(grid, pair == 0 ? 0 : 2);
        _sectionDragStartSecond = RowHeight(grid, pair == 0 ? 2 : 4);
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnScmSectionSplitterMoved(object? sender, PointerEventArgs e)
    {
        if (!_sectionDragging || DataContext is not SourceControlViewModel vm) return;
        if (this.FindControl<Grid>("ScmSections") is not { } grid || grid.RowDefinitions.Count < 5) return;
        var delta = e.GetPosition(this).Y - _sectionDragStartY;
        var first = Math.Max(ScmSectionMetrics.MinSectionHeight, _sectionDragStartFirst + delta);
        var second = _sectionDragStartSecond - (first - _sectionDragStartFirst);
        if (second < ScmSectionMetrics.MinSectionHeight)
        {
            second = ScmSectionMetrics.MinSectionHeight;
            first = _sectionDragStartFirst + _sectionDragStartSecond - second;
        }
        _applyingRows = true;
        try
        {
            SetRowHeight(grid, _sectionDragPair == 0 ? 0 : 2, first);
            SetRowHeight(grid, _sectionDragPair == 0 ? 2 : 4, second);
        }
        finally
        {
            _applyingRows = false;
        }
        e.Handled = true;
    }

    /// <summary>分隔条松手：读三行高度写回偏好值；拖到很矮的区块按折叠收口，随后落盘。</summary>
    private void OnScmSectionSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_sectionDragging) return;
        e.Pointer.Capture(null);
        _sectionDragging = false;
        CommitSectionRows();
        e.Handled = true;
    }

    private void OnScmSectionSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not SourceControlViewModel vm) return;
        vm.ResetSectionHeights();
        ApplySectionRows();
        e.Handled = true;
    }

    /// <summary>行的当前高度：拖动期间定义就是像素值，直接读定义（ActualHeight 要等下一轮布局）。</summary>
    private static double RowHeight(Grid grid, int index)
    {
        var definition = grid.RowDefinitions[index];
        return definition.Height.IsAbsolute ? definition.Height.Value : definition.ActualHeight;
    }

    private static void SetRowHeight(Grid grid, int index, double height) =>
        grid.RowDefinitions[index].Height = new GridLength(Math.Max(0, height));

    private void CommitSectionRows()
    {
        if (this.FindControl<Grid>("ScmSections") is not { } grid || grid.RowDefinitions.Count < 5) return;
        if (DataContext is not SourceControlViewModel vm) return;
        var changes = RowHeight(grid, 0);
        var repositories = RowHeight(grid, 2);
        var graph = RowHeight(grid, 4);
        if (changes + repositories + graph <= 0) return;

        // 拖到最小高度时归于折叠态（不是压成 0）：高度让给相邻块，偏好值保留到下次展开。
        var collapseRepositories = vm.RepositoriesExpanded && repositories < ScmSectionMetrics.MinSectionHeight * 0.6;
        var collapseGraph = vm.GraphExpanded && graph < ScmSectionMetrics.MinSectionHeight * 0.6;
        if (collapseRepositories) vm.RepositoriesExpanded = false;
        else if (vm.RepositoriesExpanded) vm.RepositoriesSectionHeight = repositories;
        if (collapseGraph) vm.GraphExpanded = false;
        else if (vm.GraphExpanded) vm.GraphSectionHeight = graph;
        if (!collapseRepositories && !collapseGraph) vm.ChangesSectionHeight = changes;

        ApplySectionRows();
        vm.PersistSectionHeights();
    }

    // ── Git Output 分隔条（普通 Border 拖动：高度直接写回 GitOutputHeight）──────────

    private void OnGitOutputSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SourceControlViewModel vm) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _outputDragging = true;
        _outputDragStartY = e.GetPosition(this).Y;
        _outputDragStartHeight = vm.GitOutputHeight;
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnGitOutputSplitterMoved(object? sender, PointerEventArgs e)
    {
        if (!_outputDragging || DataContext is not SourceControlViewModel vm) return;
        var delta = _outputDragStartY - e.GetPosition(this).Y;
        vm.GitOutputHeight = _outputDragStartHeight + delta;
        e.Handled = true;
    }

    private void OnGitOutputSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_outputDragging) return;
        e.Pointer.Capture(null);
        FinishOutputDrag();
        e.Handled = true;
    }

    private void FinishOutputDrag()
    {
        if (!_outputDragging) return;
        _outputDragging = false;
        if (DataContext is SourceControlViewModel vm) vm.PersistSectionHeights();
    }

    /// <summary>提交说明框里的 Ctrl+Enter（VS Code SCM 的同款快捷键）：提交已暂存的更改。</summary>
    private void OnCommitKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (DataContext is SourceControlViewModel vm && vm.CommitCommand.CanExecute(null))
        {
            vm.CommitCommand.Execute(null);
            e.Handled = true;
        }
    }
}
