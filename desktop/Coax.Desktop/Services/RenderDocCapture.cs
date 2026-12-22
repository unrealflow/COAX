using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// RenderDoc 应用内捕获触发器：仅当设置 <c>COAX_RENDERDOC_DIR</c> 时启用，
/// 只绑定已注入进程的 <c>renderdoc.dll</c>（不自行 LoadLibrary），监听目录下的
/// <c>trigger</c> 文件执行捕获并写 <c>status.txt</c>。
/// </summary>
public static class RenderDocCapture
{
    private const string DirectoryEnv = "COAX_RENDERDOC_DIR";
    private static readonly int[] ApiVersionLadder = { 10600, 10500, 10400, 10100, 10000 };
    private const int MultiFrameMinVersion = 10100;
    private const int DiscardFrameMinVersion = 10400;

    // RENDERDOC_API_1_0_0 是连续函数指针数组（每项 IntPtr.Size 字节），索引按 renderdoc_app.h 字段顺序。
    private const int IxGetApiVersion = 0;
    private const int IxSetCaptureFilePathTemplate = 11;
    private const int IxGetNumCaptures = 13;
    private const int IxGetCapture = 14;
    private const int IxTriggerCapture = 15;
    private const int IxStartFrameCapture = 19;
    private const int IxEndFrameCapture = 21;
    private const int IxTriggerMultiFrameCapture = 22;
    // 头文件里 SetCaptureFileComments 占 23，DiscardFrameCapture 在 1.4.0 追加为 24；
    // 索引 25 是 1.5.0 的 ShowReplayUI，不能拿来当 Discard。
    private const int IxDiscardFrameCapture = 24;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetApiFn(int version, out IntPtr apiPointers);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetApiVersionFn(out int major, out int minor, out int patch);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetCaptureFilePathTemplateFn(IntPtr pathUtf8);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetNumCapturesFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetCaptureFn(uint idx, IntPtr filename, IntPtr pathLength, IntPtr timestamp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TriggerCaptureFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TriggerMultiFrameCaptureFn(uint numFrames);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StartFrameCaptureFn(IntPtr device, IntPtr window);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint EndFrameCaptureFn(IntPtr device, IntPtr window);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint DiscardFrameCaptureFn(IntPtr device, IntPtr window);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = false)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    private static int _initialized;
    private static int _frameCapturing;

    /// <summary>是否已成功取得 RenderDoc API 并启动触发器线程。</summary>
    public static bool Attached { get; private set; }

    /// <summary>捕获与 status/trigger 所在目录（设置 <c>COAX_RENDERDOC_DIR</c> 后有效）。</summary>
    public static string? CaptureDirectory { get; private set; }

    public static void Initialize()
    {
        var rawDir = Environment.GetEnvironmentVariable(DirectoryEnv)?.Trim();
        if (string.IsNullOrEmpty(rawDir)) return;
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;

        var dir = rawDir;
        try
        {
            try { dir = Path.GetFullPath(dir); }
            catch { /* 路径无效时按原值尝试，失败由下面写 error */ }
            CaptureDirectory = dir;
            Directory.CreateDirectory(dir);

            var module = GetModuleHandleW("renderdoc.dll");
            if (module == IntPtr.Zero)
            {
                AppendStatus(dir, "unattached");
                return;
            }

            var getApiAddress = GetProcAddress(module, "RENDERDOC_GetAPI");
            if (getApiAddress == IntPtr.Zero)
            {
                AppendStatus(dir, "getapi-failed");
                return;
            }

            var getApi = Marshal.GetDelegateForFunctionPointer<GetApiFn>(getApiAddress);
            var requestedVersion = 0;
            var api = IntPtr.Zero;
            foreach (var candidate in ApiVersionLadder)
            {
                if (getApi(candidate, out var candidateApi) != 1 || candidateApi == IntPtr.Zero) continue;
                requestedVersion = candidate;
                api = candidateApi;
                break;
            }
            if (requestedVersion == 0 || api == IntPtr.Zero)
            {
                AppendStatus(dir, "getapi-failed");
                return;
            }

            var version = requestedVersion;
            var getVersionPtr = Marshal.ReadIntPtr(api + IxGetApiVersion * IntPtr.Size);
            if (getVersionPtr != IntPtr.Zero)
            {
                var getVersion = Marshal.GetDelegateForFunctionPointer<GetApiVersionFn>(getVersionPtr);
                getVersion(out var major, out var minor, out var patch);
                var actual = major * 10000 + minor * 100 + patch;
                if (actual > 0) version = actual;
            }

            var captureApi = new CaptureApi
            {
                Dir = dir,
                SetCaptureFilePathTemplate = ReadDelegate<SetCaptureFilePathTemplateFn>(
                    api, IxSetCaptureFilePathTemplate),
                GetNumCaptures = ReadDelegate<GetNumCapturesFn>(api, IxGetNumCaptures),
                GetCapture = ReadDelegate<GetCaptureFn>(api, IxGetCapture),
                TriggerCapture = ReadDelegate<TriggerCaptureFn>(api, IxTriggerCapture),
                StartFrameCapture = ReadDelegate<StartFrameCaptureFn>(api, IxStartFrameCapture),
                EndFrameCapture = ReadDelegate<EndFrameCaptureFn>(api, IxEndFrameCapture),
                TriggerMultiFrameCapture = version >= MultiFrameMinVersion
                    ? TryReadDelegate<TriggerMultiFrameCaptureFn>(api, IxTriggerMultiFrameCapture)
                    : null,
                DiscardFrameCapture = version >= DiscardFrameMinVersion
                    ? TryReadDelegate<DiscardFrameCaptureFn>(api, IxDiscardFrameCapture)
                    : null,
            };

            var templateUtf8 = Marshal.StringToCoTaskMemUTF8(dir + "\\capture");
            try { captureApi.SetCaptureFilePathTemplate(templateUtf8); }
            finally { Marshal.FreeCoTaskMem(templateUtf8); }

            var thread = new Thread(() => WatchLoop(captureApi))
            {
                IsBackground = true,
                Name = "coax-renderdoc-capture",
            };
            try
            {
                thread.Start();
                Attached = true;
            }
            catch (Exception ex)
            {
                WriteError(dir, ex);
                AppendStatus(dir, "thread-failed");
            }
        }
        catch (Exception ex)
        {
            WriteError(dir, ex);
        }
    }

    private static void WatchLoop(CaptureApi api)
    {
        var triggerPath = Path.Combine(api.Dir, "trigger");
        var processingPath = Path.Combine(api.Dir, "trigger.processing");
        var lastProcessingError = "";
        while (true)
        {
            try
            {
                // 启动恢复与失败重试：残留的 trigger.processing 先消费（读取失败保留文件下一拍重试）。
                if (File.Exists(processingPath))
                {
                    if (TryConsumeProcessing(api, processingPath, out var recovered, ref lastProcessingError))
                        ExecuteCommand(api, recovered);
                    else
                        Thread.Sleep(100);
                    continue;
                }

                if (!File.Exists(triggerPath))
                {
                    Thread.Sleep(25);
                    continue;
                }

                // 先改名认领，避免处理期间的新写入被删或被读到半截。
                try
                {
                    File.Move(triggerPath, processingPath, overwrite: true);
                }
                catch (IOException)
                {
                    // 写入方可能还持有句柄，下一拍重试。
                    Thread.Sleep(25);
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    Thread.Sleep(25);
                    continue;
                }
            }
            catch (Exception ex)
            {
                WriteError(api.Dir, ex);
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>
    /// 消费 trigger.processing：读取成功并删除文件后才返回 true（先读后删避免丢触发）；
    /// 读取或删除抛异常时保留文件并写 error（同错只记一次），下一拍重试。
    /// </summary>
    private static bool TryConsumeProcessing(CaptureApi api, string processingPath, out string content,
        ref string lastError)
    {
        content = "";
        string text;
        try
        {
            text = File.ReadAllText(processingPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            RecordProcessingError(api.Dir, ex, ref lastError);
            return false;
        }

        try
        {
            File.Delete(processingPath);
        }
        catch (Exception ex)
        {
            // 文件仍在就不执行，下一拍重读重试，避免同一触发重复捕获。
            RecordProcessingError(api.Dir, ex, ref lastError);
            return false;
        }

        lastError = "";
        // 空内容沿用单帧触发语义（label=trigger）：trim 为空也触发一次捕获。
        content = string.IsNullOrWhiteSpace(text) ? "trigger" : text;
        return true;
    }

    private static void RecordProcessingError(string dir, Exception ex, ref string lastError)
    {
        var message = Sanitize(ex.Message);
        if (string.Equals(message, lastError, StringComparison.Ordinal)) return;
        lastError = message;
        WriteError(dir, ex);
    }

    private static void ExecuteCommand(CaptureApi api, string content)
    {
        var command = content.Trim();
        var label = command;
        var expected = 1;
        var baseline = api.GetNumCaptures();

        if (command.Length == 0 || command == "1" ||
            command.Equals("trigger", StringComparison.OrdinalIgnoreCase))
        {
            label = "trigger";
            api.TriggerCapture();
        }
        else if (TryParseMulti(command, out var frames))
        {
            label = "multi " + frames.ToString(CultureInfo.InvariantCulture);
            if (api.TriggerMultiFrameCapture is not null)
            {
                expected = frames;
                api.TriggerMultiFrameCapture((uint)frames);
            }
            else
            {
                // 1.0.x 没有多帧入口，退回单帧触发。
                expected = 1;
                api.TriggerCapture();
            }
        }
        else if (command.Equals("start", StringComparison.OrdinalIgnoreCase))
        {
            if (Interlocked.CompareExchange(ref _frameCapturing, 1, 0) != 0)
            {
                AppendStatus(api.Dir, "ignored start");
                return;
            }
            label = "start";
            try { api.StartFrameCapture(IntPtr.Zero, IntPtr.Zero); }
            catch
            {
                Interlocked.Exchange(ref _frameCapturing, 0);
                throw;
            }
        }
        else if (command.Equals("end", StringComparison.OrdinalIgnoreCase))
        {
            if (Interlocked.CompareExchange(ref _frameCapturing, 0, 1) != 1) return;
            label = "end";
            try { api.EndFrameCapture(IntPtr.Zero, IntPtr.Zero); }
            catch
            {
                Interlocked.Exchange(ref _frameCapturing, 1);
                throw;
            }
        }
        else if (command.Equals("discard", StringComparison.OrdinalIgnoreCase))
        {
            label = "discard";
            api.DiscardFrameCapture?.Invoke(IntPtr.Zero, IntPtr.Zero);
            Interlocked.Exchange(ref _frameCapturing, 0);
        }
        else
        {
            AppendStatus(api.Dir, $"error unknown command {Sanitize(command)}");
            return;
        }

        var captures = api.GetNumCaptures();
        AppendStatus(api.Dir, $"trigger {label} at={NowStamp()} captures={captures}");
        PollForCaptures(api, baseline, expected);
    }

    private static bool TryParseMulti(string command, out int frames)
    {
        frames = 1;
        var parts = command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !parts[0].Equals("multi", StringComparison.OrdinalIgnoreCase)) return false;
        if (parts.Length >= 2 &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            frames = parsed;
        }
        frames = Math.Clamp(frames, 1, 60);
        return true;
    }

    private static void PollForCaptures(CaptureApi api, uint baseline, int expected)
    {
        var deadline = Environment.TickCount64 + 2000;
        var lastSeen = baseline;
        var found = 0;
        while (true)
        {
            try
            {
                var current = api.GetNumCaptures();
                while (lastSeen < current)
                {
                    var path = ReadCapturePath(api, lastSeen);
                    if (string.IsNullOrEmpty(path))
                        path = $"<capture#{lastSeen.ToString(CultureInfo.InvariantCulture)}>";
                    AppendStatus(api.Dir, $"saved {path} at={NowStamp()}");
                    lastSeen++;
                    found++;
                }
            }
            catch (Exception ex)
            {
                WriteError(api.Dir, ex);
                return;
            }

            if (found >= expected || Environment.TickCount64 >= deadline) return;
            Thread.Sleep(25);
        }
    }

    private static string ReadCapturePath(CaptureApi api, uint index)
    {
        const int bufferSize = 32 * 1024;
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            Marshal.WriteByte(buffer, 0);
            if (api.GetCapture(index, buffer, IntPtr.Zero, IntPtr.Zero) == 0) return "";
            return Marshal.PtrToStringUTF8(buffer) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static T ReadDelegate<T>(IntPtr api, int index) where T : Delegate
    {
        var slot = Marshal.ReadIntPtr(api + index * IntPtr.Size);
        if (slot == IntPtr.Zero)
            throw new InvalidOperationException($"renderdoc api slot {index} is null");
        return Marshal.GetDelegateForFunctionPointer<T>(slot);
    }

    private static T? TryReadDelegate<T>(IntPtr api, int index) where T : Delegate
    {
        var slot = Marshal.ReadIntPtr(api + index * IntPtr.Size);
        return slot == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(slot);
    }

    private static string NowStamp() =>
        DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);

    private static void AppendStatus(string dir, string line)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "status.txt"), line + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // 状态文件不可写时保持主流程不受影响。
        }
    }

    private static void WriteError(string dir, Exception ex) =>
        AppendStatus(dir, $"error {Sanitize(ex.Message)}");

    private static string Sanitize(string text) =>
        text.Replace("\r", " ").Replace("\n", " ");

    private sealed class CaptureApi
    {
        public required string Dir { get; init; }
        public required SetCaptureFilePathTemplateFn SetCaptureFilePathTemplate { get; init; }
        public required GetNumCapturesFn GetNumCaptures { get; init; }
        public required GetCaptureFn GetCapture { get; init; }
        public required TriggerCaptureFn TriggerCapture { get; init; }
        public required StartFrameCaptureFn StartFrameCapture { get; init; }
        public required EndFrameCaptureFn EndFrameCapture { get; init; }
        public TriggerMultiFrameCaptureFn? TriggerMultiFrameCapture { get; init; }
        public DiscardFrameCaptureFn? DiscardFrameCapture { get; init; }
    }
}
