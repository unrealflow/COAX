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
        // 异常消息与诊断环里出现的凭据值在 dump 二进制里一并抹掉。
        List<string> ringSnapshot;
        lock (Gate) ringSnapshot = Ring.ToList();
        var stack = exception?.ToString() ?? "no-exception";
        if (stack.Length > StackLimitChars) stack = stack[..StackLimitChars];
        var minidump = TryWriteMinidump(path,
            ringSnapshot.Append(exception?.Message ?? "").Append(stack));
        var minidumpScrubbed = minidump is not null && LastMinidumpScrubbed;
        // NativeAOT：JsonArray.Add(string) 会落到反射式序列化（IL2026/IL3050），
        // 侧车改用 Utf8JsonWriter 逐字段写，转储路径不再依赖 reflection serializer。
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", 1);
            writer.WriteString("createdAt", DateTimeOffset.Now.ToString("o"));
            writer.WriteString("context", context);
            writer.WriteString("exceptionType", exception?.GetType().FullName);
            writer.WriteString("message", Redact(exception?.Message ?? ""));
            writer.WriteString("stack", Redact(stack));
            writer.WriteNumber("processId", Environment.ProcessId);
            writer.WriteString("processPath", Environment.ProcessPath);
            writer.WriteString("os", Environment.OSVersion.VersionString);
            writer.WriteString("runtime", Environment.Version.ToString());
            writer.WriteString("minidump", minidump);
            writer.WriteBoolean("minidumpScrubbed", minidumpScrubbed);
            writer.WriteStartArray("recent");
            foreach (var line in ringSnapshot) writer.WriteStringValue(line);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        AtomicFile.WriteAllText(path, Encoding.UTF8.GetString(buffer.ToArray()));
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
    /// 已知凭据形态的值会先从 dump 二进制里抹掉（ASCII 与 UTF-16LE 两种编码）。
    /// </summary>
    public static string? TryWriteMinidump(string jsonPath) => TryWriteMinidump(jsonPath, null);

    /// <summary>最近一次 minidump 是否已完成二进制凭据抹除（无 dump 时保持上次值）。</summary>
    internal static bool LastMinidumpScrubbed { get; private set; }

    /// <inheritdoc cref="TryWriteMinidump(string)"/>
    /// <param name="texts">异常消息与诊断环；从中提取凭据形态的值用于二进制脱敏。</param>
    public static string? TryWriteMinidump(string jsonPath, IEnumerable<string>? texts)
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
            if (!ok || file.Length == 0)
            {
                file.Close();
                File.Delete(path);
                return null;
            }
            file.Close();
            LastMinidumpScrubbed = texts is null || ScrubCredentials(path, texts);
            return path;
        }
        catch (Exception)
        {
            try { File.Delete(path); } catch (Exception) { /* 清理失败不拦转储 */ }
            return null;
        }
    }

    /// <summary>
    /// A5: the dump is raw process memory, so credentials that appear in the exception text or the
    /// ring buffer are masked in-place. Files above <see cref="MaxScrubBytes"/> are left untouched
    /// (rewriting a multi-hundred-MB dump at crash time is riskier than the leak) and the JSON
    /// sidecar records that the binary was not scrubbed.
    /// </summary>
    internal static bool ScrubCredentials(string path, IEnumerable<string> texts)
    {
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in texts)
        {
            foreach (Match match in SecretValue.Matches(text))
            {
                var value = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[4].Value;
                if (value.Length >= 8) secrets.Add(value);
            }
        }
        if (secrets.Count == 0) return true;
        if (new FileInfo(path).Length > MaxScrubBytes) return false;

        var bytes = File.ReadAllBytes(path);
        var changed = false;
        foreach (var secret in secrets)
        {
            changed |= Mask(bytes, Encoding.UTF8.GetBytes(secret));
            changed |= Mask(bytes, Encoding.Unicode.GetBytes(secret));
        }
        if (changed) File.WriteAllBytes(path, bytes);
        return true;
    }

    /// <summary>把 <paramref name="needle"/> 的全部出现位置替换成同长度的 <c>*</c>。</summary>
    private static bool Mask(byte[] haystack, byte[] needle)
    {
        if (needle.Length < 8) return false;
        var changed = false;
        var limit = haystack.Length - needle.Length;
        for (var i = 0; i <= limit; i++)
        {
            var hit = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { hit = false; break; }
            }
            if (!hit) continue;
            for (var j = 0; j < needle.Length; j++) haystack[i + j] = (byte)'*';
            changed = true;
            i += needle.Length - 1;
        }
        return changed;
    }

    private const long MaxScrubBytes = 64L * 1024 * 1024;

    /// <summary>凭据形态的值：<c>Bearer &lt;token&gt;</c> 与 <c>key=value</c> 两类。</summary>
    private static readonly Regex SecretValue = new(
        @"(?i)(\bBearer\s+([A-Za-z0-9._~+/=-]{8,}))|(\b(bearer|token|authorization|api[_-]?key|secret|password|cookie)\b\s*[:=]\s*([^\s,;""']+))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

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
