using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 显式 VM → View 映射（plan §2.2）：不用反射 / 程序集扫描，NativeAOT 裁剪安全。
/// 新写的 axaml 必须带 <c>x:DataType</c>；未登记的类型返回 false，交给其余模板。
/// </summary>
public sealed class ViewLocator : IDataTemplate
{
    private static readonly Dictionary<Type, Func<Control>> Views = new()
    {
        [typeof(AutomationPageViewModel)] = () => new AutomationPageView(),
        [typeof(TodoPageViewModel)] = () => new TodoPageView(),
        [typeof(QuickOpenViewModel)] = () => new QuickOpenView(),
        [typeof(AgentRunPageViewModel)] = () => new AgentRunPageView(),
        [typeof(FileViewerViewModel)] = () => new FileViewerPanel(),
        [typeof(FileTreeViewModel)] = () => new FileTreePanel(),
        [typeof(SourceControlViewModel)] = () => new SourceControlPanel(),
        [typeof(TerminalViewModel)] = () => new TerminalPanel(),
        [typeof(VpnPanelViewModel)] = () => new VpnPanel(),
        [typeof(AutomationPanelViewModel)] = () => new AutomationToolsPanel(),
    };

    public bool Match(object? data) => data is not null && Views.ContainsKey(data.GetType());

    public Control Build(object? param)
    {
        if (param is null) return new TextBlock { Text = "(Empty)" };
        var factory = Views[param.GetType()];
        return factory();
    }
}
