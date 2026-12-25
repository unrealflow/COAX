using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Coax.Desktop.Services;

/// <summary>
/// ConPTY 函数表。默认加载随包的 <c>conpty\&lt;rid&gt;\conpty.dll</c>（winconpty，与 Windows Terminal
/// 同一实现，行为不随用户的 Windows 更新漂移）；dll 或同目录的 <c>OpenConsole.exe</c> 缺失时
/// 回退系统 <c>kernel32</c> 的同名函数，原因写进 <see cref="Detail"/>。
/// <para>
/// <c>COAX_CONPTY=system</c> 强制走系统实现（应急/诊断），<c>dll</c> 或不设时走随包实现。
/// 实际后端与原因记在 <see cref="Backend"/> / <see cref="Detail"/>，由宿主诊断输出。
/// </para>
/// </summary>
internal static class ConPtyApi
{
    private delegate int CreateFn(ConPty.COORD size, IntPtr input, IntPtr output, uint flags, out IntPtr hpc);
    // COORD 在 ResizePseudoConsole 里按值传（4 字节结构体）。写成 ref 会把指针当尺寸：
    // 实测 conhost 读到的是指针低 32 位（如 0x70D755B8 → 21944x28887），于是子进程按两万列布局。
    private delegate int ResizeFn(IntPtr hpc, ConPty.COORD size);
    private delegate void CloseFn(IntPtr hpc);
    private delegate int ClearFn(IntPtr hpc);
    private delegate int ReleaseFn(IntPtr hpc);
    private delegate int ShowHideFn(IntPtr hpc, [MarshalAs(UnmanagedType.Bool)] bool show);
    private delegate int ReparentFn(IntPtr hpc, IntPtr hwnd);

    /// <summary>实际使用的实现：<c>dll</c> 或 <c>system</c>。</summary>
    public static string Backend { get; }

    /// <summary>后端细节：dll 路径与版本、OpenConsole 是否存在，或回退原因。</summary>
    public static string Detail { get; }

    public static int Create(ConPty.COORD size, IntPtr input, IntPtr output, uint flags, out IntPtr hpc) =>
        CreateImpl(size, input, output, flags, out hpc);

    public static int Resize(IntPtr hpc, ConPty.COORD size) => ResizeImpl(hpc, size);

    public static void Close(IntPtr hpc) => CloseImpl(hpc);

    /// <summary>OpenConsole 增强入口是否可用（R2）：非 dll 后端或旧 dll 导出缺失时为 false。</summary>
    public static bool HasEnhancements => ClearImpl is not null;

    /// <summary>清掉 conhost 侧屏幕缓冲（Ctrl+L 的本地那一半）。</summary>
    public static int Clear(IntPtr hpc) => ClearImpl?.Invoke(hpc) ?? -1;

    /// <summary>释放 conhost 引用（跨窗口迁移 / 分离时用；正常关闭仍走 <see cref="Close"/>）。</summary>
    public static int Release(IntPtr hpc) => ReleaseImpl?.Invoke(hpc) ?? -1;

    /// <summary>按页签可见性显示 / 隐藏 conhost 窗口。</summary>
    public static int SetVisible(IntPtr hpc, bool show) => ShowHideImpl?.Invoke(hpc, show) ?? -1;

    /// <summary>把 conhost 窗口重新挂到主窗口（R2 的 Reparent 入口）。</summary>
    public static int Reparent(IntPtr hpc, IntPtr hwnd) => ReparentImpl?.Invoke(hpc, hwnd) ?? -1;

    /// <summary>一行诊断：<c>pty=dll(ver=1.23.. arch=win-x64 openConsole=...)</c> / <c>pty=system(...)</c>。</summary>
    public static string Diagnostics => $"pty={Backend}({Detail})";

    private static readonly CreateFn CreateImpl;
    private static readonly ResizeFn ResizeImpl;
    private static readonly CloseFn CloseImpl;
    private static readonly ClearFn? ClearImpl;
    private static readonly ReleaseFn? ReleaseImpl;
    private static readonly ShowHideFn? ShowHideImpl;
    private static readonly ReparentFn? ReparentImpl;

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CreatePseudoConsole")]
    private static extern int KernelCreate(ConPty.COORD size, IntPtr input, IntPtr output, uint flags, out IntPtr hpc);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "ResizePseudoConsole")]
    private static extern int KernelResize(IntPtr hpc, ConPty.COORD size);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "ClosePseudoConsole")]
    private static extern void KernelClose(IntPtr hpc);

    static ConPtyApi()
    {
        var mode = Environment.GetEnvironmentVariable("COAX_CONPTY")?.Trim().ToLowerInvariant();
        if (mode == "system")
        {
            CreateImpl = KernelCreate;
            ResizeImpl = KernelResize;
            CloseImpl = KernelClose;
            ClearImpl = null;
            ReleaseImpl = null;
            ShowHideImpl = null;
            ReparentImpl = null;
            Backend = "system";
            Detail = "COAX_CONPTY=system";
            return;
        }

        // 随包布局按 RID 分目录（conpty\win-x64、conpty\win-arm64）；旧平铺布局仍认。
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        var root = Path.Combine(AppContext.BaseDirectory, "conpty");
        var dir = Path.Combine(root, arch);
        var dll = Path.Combine(dir, "conpty.dll");
        if (!File.Exists(dll) && File.Exists(Path.Combine(root, "conpty.dll")))
        {
            dir = root;
            dll = Path.Combine(root, "conpty.dll");
        }
        var openConsole = Path.Combine(dir, "OpenConsole.exe");
        var note = mode is null or "" or "dll" ? "" : $"COAX_CONPTY={mode} 非 dll/system，按 dll 处理; ";
        try
        {
            if (!File.Exists(dll)) throw new FileNotFoundException($"conpty.dll is missing ({dir})");
            // winconpty 通过同目录的 OpenConsole.exe 起 host；缺了以后 CreatePseudoConsole 会
            // 悄悄退回系统 conhost，行为与诊断对不上。这里提前判为不可用并按计划回退 + 告警。
            if (!File.Exists(openConsole))
                throw new FileNotFoundException($"OpenConsole.exe is missing ({dir}); falling back to kernel32");
            var lib = NativeLibrary.Load(dll);
            var create = Marshal.GetDelegateForFunctionPointer<CreateFn>(
                NativeLibrary.GetExport(lib, "ConptyCreatePseudoConsole"));
            var resize = Marshal.GetDelegateForFunctionPointer<ResizeFn>(
                NativeLibrary.GetExport(lib, "ConptyResizePseudoConsole"));
            var close = Marshal.GetDelegateForFunctionPointer<CloseFn>(
                NativeLibrary.GetExport(lib, "ConptyClosePseudoConsole"));
            CreateImpl = create;
            ResizeImpl = resize;
            CloseImpl = close;
            ClearImpl = TryExport<ClearFn>(lib, "ConptyClearPseudoConsole");
            ReleaseImpl = TryExport<ReleaseFn>(lib, "ConptyReleasePseudoConsole");
            ShowHideImpl = TryExport<ShowHideFn>(lib, "ConptyShowHidePseudoConsole");
            ReparentImpl = TryExport<ReparentFn>(lib, "ConptyReparentPseudoConsole");
            Backend = "dll";
            var version = FileVersionInfo.GetVersionInfo(dll).FileVersion ?? "?";
            var enhanced = string.Join(',', new[]
            {
                ClearImpl is null ? null : "clear",
                ReleaseImpl is null ? null : "release",
                ShowHideImpl is null ? null : "showhide",
                ReparentImpl is null ? null : "reparent",
            }.Where(item => item is not null));
            Detail = $"{note}ver={version} arch={arch} openConsole={openConsole}" +
                     $" enh={(enhanced.Length == 0 ? "none" : enhanced)}";
        }
        catch (Exception ex)
        {
            CreateImpl = KernelCreate;
            ResizeImpl = KernelResize;
            CloseImpl = KernelClose;
            ClearImpl = null;
            ReleaseImpl = null;
            ShowHideImpl = null;
            ReparentImpl = null;
            Backend = "system";
            Detail = $"{note}Falling back to kernel32: {ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>可选导出：老 dll / 系统后端缺这个入口时返回 null，调用方按能力跳过。</summary>
    private static T? TryExport<T>(IntPtr lib, string name) where T : Delegate
    {
        try
        {
            var address = NativeLibrary.GetExport(lib, name);
            return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(address);
        }
        catch (EntryPointNotFoundException) { return null; }
        catch (Exception) { return null; }
    }
}
