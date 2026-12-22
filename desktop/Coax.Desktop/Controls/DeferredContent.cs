using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace Coax.Desktop.Controls;

/// <summary>
/// 延迟装载宿主：<see cref="IsActive"/> 首次为 true 时按 <see cref="DeferredTemplate"/> 构建子树并永久保留，
/// 之后不卸载也不重建；DataContext 走逻辑树继承。未激活前的占位高度由外部通过 MinHeight 预留。
/// </summary>
public sealed class DeferredContent : Decorator
{
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<DeferredContent, bool>(nameof(IsActive));

    public static readonly StyledProperty<IDataTemplate?> DeferredTemplateProperty =
        AvaloniaProperty.Register<DeferredContent, IDataTemplate?>(nameof(DeferredTemplate));

    private bool _realized;

    static DeferredContent()
    {
        IsActiveProperty.Changed.AddClassHandler<DeferredContent>((control, args) =>
        {
            if (args.GetNewValue<bool>()) control.Realize();
        });
        DeferredTemplateProperty.Changed.AddClassHandler<DeferredContent>((control, args) =>
        {
            if (control.IsActive) control.Realize();
        });
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public IDataTemplate? DeferredTemplate
    {
        get => GetValue(DeferredTemplateProperty);
        set => SetValue(DeferredTemplateProperty, value);
    }

    /// <summary>模板内容是否已构建（供探针 / 诊断读取）。</summary>
    public bool IsRealized => _realized;

    private void Realize()
    {
        if (_realized) return;
        if (DeferredTemplate is not { } template) return;
        var built = template.Build(DataContext);
        if (built is null) return;
        _realized = true;
        Child = built;
    }
}
