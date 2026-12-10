using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services;

/// <summary>
/// A5：本地崩溃转储（默认不上报）。未处理异常 / 未观察的任务异常落一份 JSON：
/// 类型、消息、栈、时间、进程与最近诊断行；带凭据形态的片段先脱敏。
/// </summary>
public static class CrashDump
{
    private const int RingLimit = 64;
    private const int StackLimitChars = 16 * 1024;
    private static readonly object Gate = new();
    private static readonly Queue<string> Ring = new();
    private static bool _installed;

    /// <summary>转储目录：<c>%LOCALAPPDATA%\Coax\crashes</c>；可用 <c>COAX_CRASH_DIR</c> 覆盖（取证）。</summary>
    public static string Directory
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("COAX_CRASH_DIR");
            if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) local = Path.GetTempPath();
            return Path.Combine(local, "Coax", "crashes");
        }
    }

    /// <summary>记一条诊断行（环缓冲，转储时带出最近 64 条）。</summary>
    public static void Note(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (Gate)
        {
            Ring.Enqueue(Redact(line.Length > 500 ? line[..500] : line));
            while (Ring.Count > RingLimit) Ring.Dequeue();
        }
    }

    /// <summary>挂未处理异常钩子；重复调用只挂一次。</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { Write(e.ExceptionObject as Exception, "unhandled"); }
            catch (Exception) { /* 转储失败不能拦退出 */ }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try { Write(e.Exception, "unobserved-task"); }
            catch (Exception) { /* 同上 */ }
            e.SetObserved();
        };
        Note("crash-hook installed");
    }

    /// <summary>写一份转储，返回文件路径。凭据形态的值会先替换成 ***。</summary>
    public static string Write(Exception? exception, string context)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory,
            $"crash-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.json");
        // A5: a real Windows minidump next to the JSON sidecar (openable by WinDbg / VS).
        var minidump = TryWriteMinidump(path);
        var recent = new JsonArray();
        lock (Gate)
        {
            foreach (var line in Ring) recent.Add(line);
        }
        var stack = exception?.ToString() ?? "no-exception";
        if (stack.Length > StackLimitChars) stack = stack[..StackLimitChars];
        var payload = new JsonObject
        {
            ["schema"] = 1,
            ["createdAt"] = DateTimeOffset.Now.ToString("o"),
            ["context"] = context,
            ["exceptionType"] = exception?.GetType().FullName,
            ["message"] = Redact(exception?.Message ?? ""),
            ["stack"] = Redact(stack),
            ["processId"] = Environment.ProcessId,
            ["processPath"] = Environment.ProcessPath,
            ["os"] = Environment.OSVersion.VersionString,
            ["runtime"] = Environment.Version.ToString(),
            ["minidump"] = minidump,
            ["recent"] = recent,
        };
        var json = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteAllText(path, json);
        return path;
    }

    private const int MiniDumpNormal = 0;

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(
        IntPtr hProcess, uint processId, IntPtr hFile, int dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

    /// <summary>
    /// A5: write a minimal Windows dump (<c>.dmp</c>, MDMP header). Returns null on
    /// non-Windows or when dbghelp refuses; the JSON sidecar still lands either way.
    /// </summary>
    public static string? TryWriteMinidump(string jsonPath)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var path = Path.ChangeExtension(jsonPath, ".dmp");
        try
        {
            using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var process = Process.GetCurrentProcess();
            var ok = MiniDumpWriteDump(process.Handle, (uint)process.Id,
                file.SafeFileHandle.DangerousGetHandle(), MiniDumpNormal,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (ok && file.Length > 0) return path;
            file.Close();
            File.Delete(path);
            return null;
        }
        catch (Exception)
        {
            try { File.Delete(path); } catch (Exception) { /* 清理失败不拦转储 */ }
            return null;
        }
    }

    /// <summary>脱敏：token / bearer / api key / password / cookie 形态的值。</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        // Authorization: Bearer xxx / 裸 Bearer xxx 先按「方案 + 值」整段打掉。
        var result = Regex.Replace(text, @"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]{8,}", "Bearer ***",
            RegexOptions.CultureInvariant);
        result = Regex.Replace(result,
            @"(?i)\b(bearer|token|authorization|api[_-]?key|secret|password|cookie)\b\s*[:=]\s*[^\s,;""']+",
            "$1=***", RegexOptions.CultureInvariant);
        return result;
    }
}
