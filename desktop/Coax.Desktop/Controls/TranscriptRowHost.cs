using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;

namespace Coax.Desktop.Controls;

/// <summary>
/// 会话流行容器：同一容器只建一次行控件树，回收时只换继承的 DataContext。
/// Avalonia 的 ContentPresenter 在「先设 Content 再挂树」的回收路径上会丢弃旧子树
/// （ContentChanged → ClearChild → ApplyTemplate 重建），长会话滚动时每次实现都要重造
/// 十几个控件和整套样式对象；退役的树还会被样式图钉住，堆随滚动线性上涨。
/// 这里把子树缓存在容器自身，面板再按行类型分池，滚动复用就不会新建控件。
/// </summary>
public sealed class TranscriptRowHost : Decorator
{
    private Control? _built;
    private Type? _builtType;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Rebuild();
    }

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        Rebuild();
    }

    /// <summary>
    /// 池满被丢弃前释放子树：容器本身可能仍被组合视觉图短暂牵引，
    /// 但行控件树（十几个控件加样式对象）不能跟着常驻。
    /// </summary>
    public void Release()
    {
        Child = null;
        _built = null;
        _builtType = null;
    }

    private void Rebuild()
    {
        var data = DataContext;
        if (data is null)
        {
            Child = null;
            _built = null;
            _builtType = null;
            return;
        }
        // 模板解析要走逻辑祖先链（App.axaml 的类型化 DataTemplates），离树时只等挂树后再建。
        if (!((ILogical)this).IsAttachedToLogicalTree) return;
        var type = data.GetType();
        if (_built is not null && _builtType == type) return; // 同类型复用：绑定跟着继承的 DataContext 走
        var child = ResolveTemplate(data)?.Build(data);
        Child = child;
        _built = child;
        _builtType = child is null ? null : type;
    }

    private IDataTemplate? ResolveTemplate(object data)
    {
        foreach (var ancestor in this.GetSelfAndLogicalAncestors().OfType<Control>())
        {
            foreach (var template in ancestor.DataTemplates)
            {
                if (template.Match(data)) return template;
            }
        }
        if (Application.Current is { } app)
        {
            foreach (var template in app.DataTemplates)
            {
                if (template.Match(data)) return template;
            }
        }
        return null;
    }
}
