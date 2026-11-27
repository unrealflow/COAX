using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace Coax.Desktop.Services;

/// <summary>
/// 视觉工具（plan §4.5）：读图 → data URI 给 agent；或本地 OCR 取字（Python + rapidocr_onnxruntime，§11-3）。
///
/// 图像用 SkiaSharp 原生解码（Avalonia.Skia 的传递依赖），长边超限时等比缩放后统一输出 PNG base64；
/// OCR 沿用 Python 路径：探测 <c>python / py -3 / python3</c>，把内联脚本写到 %TEMP% 后调用，读 stdout JSON。
/// 全部异常在返回体里消化，不向调用方抛出。
/// </summary>
public sealed class ViewImageService
{
    private const int DefaultMaxEdge = 2000;
    private const int OcrTimeoutMs = 180_000;
    private const int ProbeTimeoutMs = 20_000;

    private readonly string _cwd;
    private readonly Action<string>? _log;

    public ViewImageService(string cwd, Action<string>? log = null)
    {
        _cwd = cwd;
        _log = log;
    }

    /// <summary>是否探测到可用的 Python + rapidocr_onnxruntime（静态缓存，只探测一次）。</summary>
    public static bool OcrAvailable => OcrProbe.Value is not null;

    /// <summary>args: { path, mode: "data"(默认)|"ocr", lang: "ch"(默认)|"en", maxEdge: number(默认 2000) }。</summary>
    public async Task<JsonObject> RunAsync(JsonObject args, CancellationToken ct = default)
    {
        try
        {
            var path = Str(args, "path") ?? Str(args, "file_path");
            if (path is null) return Err("missing-path", "view_image 需要 path 参数（绝对路径或工作区相对路径）");

            string abs;
            try { abs = ResolvePath(path); }
            catch (Exception ex) { return Err("path-escape", "相对路径不能逃出工作区：" + ex.Message); }

            if (!File.Exists(abs)) return Err("not-found", $"文件不存在：{abs}");

            var mode = (Str(args, "mode") ?? "data").ToLowerInvariant();
            return mode switch
            {
                "data" => Data(abs, args),
                "ocr" => await OcrAsync(abs, args, ct).ConfigureAwait(false),
                _ => Err("bad-mode", $"未知 view_image mode：{mode}（可选 data / ocr）"),
            };
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[view_image] 异常：{ex.Message}");
            return Err("internal-error", ex.Message);
        }
    }

    // ─────────────────────────── data 模式 ───────────────────────────

    private JsonObject Data(string abs, JsonObject args)
    {
        byte[] raw;
        try { raw = File.ReadAllBytes(abs); }
        catch (Exception ex) { return Err("read-failed", ex.Message); }

        var mime = MimeOf(abs);
        using var decoded = SKBitmap.Decode(raw);
        if (decoded is null) return Err("decode-failed", $"无法解码为图片（或格式不受支持）：{abs}");

        // 契约把 mime / bytes 作为“源文件”元数据，width/height 与 dataUri 是缩放后的产物。
        var maxEdge = Int(args, "maxEdge") ?? DefaultMaxEdge;
        if (maxEdge < 1) maxEdge = DefaultMaxEdge;
        var width = decoded.Width;
        var height = decoded.Height;
        SKBitmap output = decoded;
        var scaled = false;

        var longest = Math.Max(decoded.Width, decoded.Height);
        if (longest > maxEdge)
        {
            var ratio = (double)maxEdge / longest;
            var w = Math.Max(1, (int)Math.Round(decoded.Width * ratio));
            var h = Math.Max(1, (int)Math.Round(decoded.Height * ratio));
#pragma warning disable CS0618 // SKFilterQuality 已标记过时，但按 plan 要求的 Medium 质量缩放
            output = decoded.Resize(new SKImageInfo(w, h), SKFilterQuality.Medium);
#pragma warning restore CS0618
            scaled = true;
            width = w;
            height = h;
        }

        try
        {
            using var encoded = output.Encode(SKEncodedImageFormat.Png, 100);
            var png = encoded.ToArray();
            var dataUri = "data:image/png;base64," + Convert.ToBase64String(png);
            _log?.Invoke($"[view_image] {Path.GetFileName(abs)} {width}x{height} scaled={scaled} png={png.Length}B");
            return new JsonObject
            {
                ["ok"] = true,
                ["path"] = abs,
                ["mime"] = mime,
                ["width"] = width,
                ["height"] = height,
                ["bytes"] = raw.Length,
                ["pngBytes"] = png.Length,
                ["scaled"] = scaled,
                ["dataUri"] = dataUri,
            };
        }
        finally
        {
            if (scaled) output.Dispose();
        }
    }

    // ─────────────────────────── OCR 模式 ───────────────────────────

    private async Task<JsonObject> OcrAsync(string abs, JsonObject args, CancellationToken ct)
    {
        if (OcrProbe.Value is not { } launcher)
            return Err("ocr-unavailable",
                "未探测到 Python + rapidocr_onnxruntime；请 pip install rapidocr_onnxruntime onnxruntime");

        var lang = Str(args, "lang") ?? "ch";
        var script = OcrScriptPath.Value;
        var callArgs = new List<string>(launcher.Prefix) { script, abs };
        var (exit, stdout, stderr, timedOut) = await RunProcessAsync(launcher.FileName, callArgs, OcrTimeoutMs, ct)
            .ConfigureAwait(false);

        if (ct.IsCancellationRequested) return Err("canceled", "OCR 已取消");
        if (timedOut) return Err("ocr-timeout", $"OCR 超时（{OcrTimeoutMs / 1000}s）：{Path.GetFileName(abs)}");
        if (exit != 0)
            return Err("ocr-failed", $"Python 退出码 {exit}：{Truncate(stderr.Length > 0 ? stderr : stdout, 400)}");

        var json = ExtractJsonArray(stdout);
        if (json is null) return Err("ocr-failed", "OCR 输出无法解析为 JSON：" + Truncate(stdout, 400));
        JsonArray? parsed;
        try { parsed = JsonNode.Parse(json) as JsonArray; }
        catch (Exception ex) { return Err("ocr-failed", "OCR JSON 解析失败：" + ex.Message); }
        if (parsed is null) return Err("ocr-failed", "OCR 输出不是 JSON 数组");

        var lines = new JsonArray();
        var texts = new List<string>();
        foreach (var item in parsed)
        {
            if (item is not JsonObject o) continue;
            var text = o["text"]?.GetValue<string>() ?? "";
            if (text.Length == 0) continue;
            var score = o["score"]?.GetValue<double>() ?? 0;
            var (x, y, w, h) = Bounds(o["box"] as JsonArray);
            texts.Add(text);
            lines.AddNode((JsonNode)new JsonObject
            {
                ["text"] = text,
                ["x"] = x,
                ["y"] = y,
                ["w"] = w,
                ["h"] = h,
                ["score"] = Math.Round(score, 4),
            });
        }

        _log?.Invoke($"[view_image] OCR {Path.GetFileName(abs)} lang={lang} lines={lines.Count}");
        return new JsonObject
        {
            ["ok"] = true,
            ["path"] = abs,
            ["lang"] = lang,
            ["text"] = string.Join('\n', texts),
            ["lines"] = lines,
        };
    }

    private static (int X, int Y, int W, int H) Bounds(JsonArray? box)
    {
        if (box is null || box.Count == 0) return (0, 0, 0, 0);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var point in box)
        {
            if (point is not JsonArray pt || pt.Count < 2) continue;
            if (pt[0] is not JsonValue vx || !vx.TryGetValue<double>(out var x)) continue;
            if (pt[1] is not JsonValue vy || !vy.TryGetValue<double>(out var y)) continue;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }
        if (minX > maxX) return (0, 0, 0, 0);
        return ((int)minX, (int)minY, (int)Math.Round(maxX - minX), (int)Math.Round(maxY - minY));
    }

    // ─────────────────────────── Python 探测 / 脚本 ───────────────────────────

    private sealed record PythonLauncher(string FileName, string[] Prefix);

    private static readonly Lazy<PythonLauncher?> OcrProbe = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    private static PythonLauncher? Probe()
    {
        PythonLauncher[] candidates =
        [
            new("python", []),
            new("py", ["-3"]),
            new("python3", []),
        ];
        foreach (var candidate in candidates)
        {
            if (CanImport(candidate)) return candidate;
        }
        return null;
    }

    private static bool CanImport(PythonLauncher launcher)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = launcher.FileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var p in launcher.Prefix) psi.ArgumentList.Add(p);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import rapidocr_onnxruntime");
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(ProbeTimeoutMs))
            {
                try { proc.Kill(true); } catch (Exception) { /* 已退出 */ }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static readonly Lazy<string> OcrScriptPath = new(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"coax-ocr-{Environment.ProcessId}.py");
        try { File.WriteAllText(path, Script, new UTF8Encoding(false)); }
        catch (Exception) { /* 写失败时运行阶段会给出错误 */ }
        return path;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    private const string Script = """
import sys, json
from rapidocr_onnxruntime import RapidOCR


def main():
    path = sys.argv[1]
    engine = RapidOCR()
    result, _ = engine(path)
    items = []
    for item in (result or []):
        try:
            box, text, score = item[0], item[1], float(item[2])
        except Exception:
            continue
        items.append({"text": text, "box": box, "score": score})
    sys.stdout.buffer.write(json.dumps(items, ensure_ascii=False).encode("utf-8"))


if __name__ == "__main__":
    main()
""";

    // ─────────────────────────── 小工具 ───────────────────────────

    private string ResolvePath(string path)
    {
        if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
        var root = Path.GetFullPath(_cwd);
        var abs = Path.GetFullPath(Path.Combine(root, path));
        var rel = Path.GetRelativePath(root, abs);
        if (rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(rel))
            throw new InvalidOperationException(path);
        return abs;
    }

    private static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".tif" or ".tiff" => "image/tiff",
        ".svg" => "image/svg+xml",
        _ => "application/octet-stream",
    };

    private static string? ExtractJsonArray(string text)
    {
        var start = text.IndexOf('[');
        var end = text.LastIndexOf(']');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static async Task<(int ExitCode, string StdOut, string StdErr, bool TimedOut)> RunProcessAsync(
        string fileName, IReadOnlyList<string> args, int timeoutMs, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var timedOut = false;
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { proc.Kill(true); } catch (Exception) { /* 已退出 */ }
        }

        return (timedOut ? -1 : proc.ExitCode, await SafeAsync(stdout).ConfigureAwait(false),
            await SafeAsync(stderr).ConfigureAwait(false), timedOut);
    }

    private static async Task<string> SafeAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch (Exception) { return ""; }
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static JsonObject Err(string code, string hint) => new()
    {
        ["error"] = code,
        ["hint"] = hint,
    };
}
