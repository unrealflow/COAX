using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Coax.Desktop.Converters;

/// <summary>
/// 工具 kind → lucide 图标几何。映射与 ChatACP <c>Transcript.tsx</c> 的
/// <c>TOOL_KIND_ICON</c> 一致（read→BookOpen、write/edit→FilePen、execute→Terminal、
/// search→Search、list→FolderOpen、fetch→Globe、think→Brain、subagent→Bot，
/// 其余落 Wrench）。几何与主题无关，所以走转换器；颜色随主题变，留给 XAML 的类样式。
/// </summary>
public sealed class ToolKindIconConverter : IValueConverter
{
    public static ToolKindIconConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        IconLookup.Find(KeyFor(value as string));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    internal static string KeyFor(string? kind) => kind switch
    {
        "read" => "IconBookOpen",
        "list" => "IconFolderOpen",
        "search" => "IconSearch",
        "fetch" => "IconGlobe",
        "edit" or "write" => "IconFilePen",
        "execute" or "run" => "IconTerminal",
        "delete" => "IconTrash2",
        "think" => "IconBrain",
        "subagent" or "task" => "IconBot",
        _ => "IconWrench",
    };
}

/// <summary>
/// 布尔 → 两个图标之一。<c>parameter</c> 形如 <c>IconChevronDown|IconChevronRight</c>
/// （依次为 true / false 时的资源键）。
/// </summary>
public sealed class ToggleIconConverter : IValueConverter
{
    public static ToggleIconConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (parameter is not string spec) return null;
        var parts = spec.Split('|');
        if (parts.Length != 2) return null;
        return IconLookup.Find(value is true ? parts[0] : parts[1]);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>资源键 → lucide 几何（页签图标等直接存 key 的绑定）。</summary>
public sealed class IconKeyConverter : IValueConverter
{
    public static IconKeyConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        IconLookup.Find(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>按资源键取 lucide 几何（<c>Themes/CoaxIcons.axaml</c> 里的 <c>Icon*</c>）。</summary>
internal static class IconLookup
{
    public static Geometry? Find(string? key)
    {
        if (string.IsNullOrEmpty(key) || Application.Current is not { } app) return null;
        return app.TryFindResource(key, out var value) ? value as Geometry : null;
    }
}
