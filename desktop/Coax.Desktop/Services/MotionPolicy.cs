namespace Coax.Desktop.Services;

/// <summary>
/// 界面动效策略（G5）：COAX 自有开关，默认开启，不读取系统「显示动画」设置。
/// 关闭时过渡不再播放（样式层直接落终态），设置里的「界面动效」开关控制它并持久化到 agents.json 的 ui.motion。
/// </summary>
public static class MotionPolicy
{
    private static bool? _userOverride;

    /// <summary>实际生效值：未显式设置时默认开启。</summary>
    public static bool Enabled => _userOverride ?? true;

    /// <summary>null = 默认开启；true / false = 用户显式选择。</summary>
    public static bool? UserOverride
    {
        get => _userOverride;
        set
        {
            if (_userOverride == value) return;
            var before = Enabled;
            _userOverride = value;
            if (Enabled != before) Changed?.Invoke();
        }
    }

    /// <summary>生效值变化（设置里切了开关）。</summary>
    public static event Action? Changed;

    /// <summary>
    /// 过渡时长：关掉动效时返回 <see cref="TimeSpan.Zero"/>，调用方据此直接把属性推到终态
    /// （Avalonia 的 0 时长过渡等同瞬移，不会排队播动画）。
    /// </summary>
    public static TimeSpan Duration(TimeSpan duration) => Enabled ? duration : TimeSpan.Zero;

    /// <summary>同上，毫秒版本（样式层与代码里的过渡多数按毫秒写）。</summary>
    public static TimeSpan Duration(double milliseconds) =>
        Enabled ? TimeSpan.FromMilliseconds(milliseconds) : TimeSpan.Zero;
}
