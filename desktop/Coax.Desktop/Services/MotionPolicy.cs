using System.Runtime.InteropServices;

namespace Coax.Desktop.Services;

/// <summary>
/// 界面动效策略（G5）：跟随 Windows「在 Windows 中显示动画」，也允许在设置面板整体关掉。
/// 关闭时过渡不再播放（样式层直接落终态），设置里的「界面动效」开关就是那个可见的暂停控件。
/// </summary>
public static class MotionPolicy
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    private static bool? _userOverride;

    /// <summary>实际生效值：用户覆盖优先，否则跟系统。</summary>
    public static bool Enabled => _userOverride ?? SystemAllows;

    /// <summary>系统「显示动画」当前值（非 Windows 视为允许）。</summary>
    public static bool SystemAllows { get; private set; } = ReadSystem();

    /// <summary>null = 跟随系统；true / false = 用户显式选择。</summary>
    public static bool? UserOverride
    {
        get => _userOverride;
        set
        {
            if (_userOverride == value) return;
            var before = Enabled;
            _userOverride = value;
            // 生效值没变（系统本来允许动画，用户又选了「开」）就不通知：动画层据此重排会白重启过渡。
            if (Enabled != before) Changed?.Invoke();
        }
    }

    /// <summary>生效值变化（系统设置改了或用户切了开关）。</summary>
    public static event Action? Changed;

    /// <summary>
    /// 过渡时长：关掉动效时返回 <see cref="TimeSpan.Zero"/>，调用方据此直接把属性推到终态
    /// （Avalonia 的 0 时长过渡等同瞬移，不会排队播动画）。
    /// </summary>
    public static TimeSpan Duration(TimeSpan duration) => Enabled ? duration : TimeSpan.Zero;

    /// <summary>同上，毫秒版本（样式层与代码里的过渡多数按毫秒写）。</summary>
    public static TimeSpan Duration(double milliseconds) =>
        Enabled ? TimeSpan.FromMilliseconds(milliseconds) : TimeSpan.Zero;

    /// <summary>重读系统设置；窗口激活 / 主题应用时调用，系统改动靠这两次刷新兜住。</summary>
    public static void RefreshSystem()
    {
        var before = Enabled;
        var now = ReadSystem();
        if (now == SystemAllows) return;
        SystemAllows = now;
        // 用户显式覆盖时生效值不变，跳过通知（同 UserOverride 的理由）。
        if (Enabled != before) Changed?.Invoke();
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);

    private static bool ReadSystem()
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            var enabled = 1;
            return SystemParametersInfo(SpiGetClientAreaAnimation, 0, ref enabled, 0) && enabled != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }
}