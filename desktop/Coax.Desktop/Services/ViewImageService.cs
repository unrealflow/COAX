using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace Coax.Desktop.Services;

/// <summary>
/// 视觉工具（plan §4.5，对齐 ChatACP <c>bridge/viewImage.ts</c>）：
/// <list type="bullet">
/// <item><c>raw</c>（默认）：原图像素 → data URI，由 <c>McpBridge</c> 补 image 内容块给视觉模型；</item>
/// <item><c>ocr</c>：本地 OCR 取字（Python + rapidocr_onnxruntime）；PDF 逐页取文本层，
/// 扫描页用 pypdfium2 按 200 DPI 渲染后 OCR（前 20 页，整体 600 s 预算）；</item>
/// <item><c>llm</c>：把像素 + prompt 发给 <c>agents.json</c> 的 <c>viewImage.llm</c>（OpenAI 兼容），
/// 未配置或调用失败时回退 raw 并附说明。</item>
/// </list>
/// 图像用 SkiaSharp 原生解码（Avalonia.Skia 的传递依赖），长边超限时等比缩放后统一输出 PNG base64；
/// OCR 沿用 Python 路径：探测 <c>python / py -3 / python3</c>，把内联脚本写到 %TEMP% 后调用，读 stdout JSON。
/// 全部异常在返回体里消化，不向调用方抛出。
/// </summary>
public sealed class ViewImageService
{
    private const int DefaultMaxEdge = 2000;
    private const int OcrTimeoutMs = 180_000;
    private const int ProbeTimeoutMs = 20_000;

    /// <summary>图片上限（ChatACP <c>MAX_BYTES</c>）。</summary>
    public const long MaxImageBytes = 20L * 1024 * 1024;

    /// <summary>PDF 上限（ChatACP <c>MAX_PDF_BYTES</c>：pdfium 整份载入）。</summary>
    public const long MaxPdfBytes = 100L * 1024 * 1024;

    /// <summary>raw 模式的大图提示阈值（ChatACP <c>RAW_OCR_HINT_BYTES</c>）。</summary>
    public const long RawOcrHintBytes = 8L * 1024 * 1024;

    /// <summary>PDF 只处理前 N 页（ChatACP <c>OCR_PDF_MAX_PAGES</c>）。</summary>
    public const int OcrPdfMaxPages = 20;

    /// <summary>扫描页渲染 DPI（ChatACP <c>OCR_PDF_DPI</c>）。</summary>
    public const int OcrPdfDpi = 200;

    /// <summary>PDF 整体预算（ChatACP <c>OCR_PDF_TIMEOUT_MS</c>）。</summary>
    public const int OcrPdfTimeoutMs = 600_000;

    /// <summary>llm 模式单次预算（ChatACP <c>VIEW_IMAGE_LLM_TIMEOUT_MS</c>）。</summary>
    public const int LlmTimeoutMs = 600_000;

    private readonly string _cwd;
    private readonly Action<string>? _log;

    /// <summary>
    /// 测试 / 宿主注入的 <c>viewImage.llm</c>：null = 每次读 agents.json（产品路径）。
    /// 返回 null 表示未配置（llm 模式回退 raw）。
    /// </summary>
    public Func<(string BaseUrl, string ModelId, string? ApiKey, JsonObject? Headers)?>? LlmConfigOverride { get; init; }

    public ViewImageService(string cwd, Action<string>? log = null)
    {
        _cwd = cwd;
        _log = log;
    }

    /// <summary>是否探测到可用的 Python + rapidocr_onnxruntime（静态缓存，只探测一次）。</summary>
    public static bool OcrAvailable => OcrProbe.Value is not null;

    /// <summary>
    /// args: { path, mode: "raw"(默认)|"ocr"|"llm"|"data"(raw 别名), lang: "ch"(默认)|"en",
    /// maxEdge: number(默认 2000), prompt: llm 模式的提问, format: OCR "text"(默认)|"json" }。
    /// </summary>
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

            var isPdf = IsPdfFile(abs);
            var size = new FileInfo(abs).Length;
            var limit = isPdf ? MaxPdfBytes : MaxImageBytes;
            if (size > limit)
                return Err("too-large",
                    $"{(isPdf ? "PDF" : "图片")}超过上限（{size} bytes > {limit}）：{abs}");

            var mode = (Str(args, "mode") ?? "").ToLowerInvariant();
            switch (mode)
            {
                case "ocr":
                    return await OcrAsync(abs, args, ct).ConfigureAwait(false);
                case "llm":
                    return await LlmAsync(abs, args, ct).ConfigureAwait(false);
                case "data":
                case "raw":
                    if (isPdf)
                        return Err("pdf-raw",
                            $"PDF 只有 ocr 模式：llm / raw 需要像素，请传 mode:\"ocr\"：{abs}");
                    return Data(abs, args, rawNote: true);
                case "":
                    // 默认 raw；PDF 没有可附的像素，默认仍是 ocr（ChatACP 同口径）。
                    if (isPdf) return await OcrAsync(abs, args, ct).ConfigureAwait(false);
                    return Data(abs, args, rawNote: true);
                default:
                    // ChatACP 对未知 mode 按 raw 处理（不把拼写错误变成失败）。
                    _log?.Invoke($"[view_image] 未知 mode '{mode}'，按 raw 处理");
                    if (isPdf) return await OcrAsync(abs, args, ct).ConfigureAwait(false);
                    return Data(abs, args, rawNote: true);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[view_image] 异常：{ex.Message}");
            return Err("internal-error", ex.Message);
        }
    }

    // ─────────────────────────── raw / data 模式 ───────────────────────────

    private JsonObject Data(string abs, JsonObject args, bool rawNote = false)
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
            var result = new JsonObject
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
            if (rawNote)
            {
                var hint = raw.Length >= RawOcrHintBytes
                    ? $" 大图：raw 的 base64 在宿主里约占 {raw.Length * 8 / 3 / (1024 * 1024)} MB 内存，" +
                      "只要文字时传 mode:\"ocr\" 更省。"
                    : "";
                result["note"] = $"已附原始像素（{mime}，{raw.Length} bytes）。{hint}";
            }
            return result;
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
        var format = Str(args, "format") ?? "text";
        var isPdf = IsPdfFile(abs);
        // PDF 整份载入 + 逐页渲染：预算按 ChatACP OCR_PDF_TIMEOUT_MS，交给脚本的
        // 页预算留 30 s 余量，密集扫描也能返回已完成的页。
        var timeoutMs = isPdf ? Math.Max(OcrTimeoutMs, OcrPdfTimeoutMs) : OcrTimeoutMs;
        var script = OcrScriptPath.Value;
        var callArgs = new List<string>(launcher.Prefix) { script, abs, "--lang", lang, "--format", format };
        if (isPdf)
        {
            var budgetSeconds = Math.Max(30, timeoutMs / 1000 - 30);
            callArgs.Add("--max-pages");
            callArgs.Add(OcrPdfMaxPages.ToString());
            callArgs.Add("--dpi");
            callArgs.Add(OcrPdfDpi.ToString());
            callArgs.Add("--max-seconds");
            callArgs.Add(budgetSeconds.ToString());
        }
        var (exit, stdout, stderr, timedOut) = await RunProcessAsync(launcher.FileName, callArgs, timeoutMs, ct)
            .ConfigureAwait(false);

        if (ct.IsCancellationRequested) return Err("canceled", "OCR 已取消");
        if (timedOut) return Err("ocr-timeout", $"OCR 超时（{timeoutMs / 1000}s）：{Path.GetFileName(abs)}");
        if (exit != 0)
        {
            var hint = stderr.Contains("pypdfium2", StringComparison.OrdinalIgnoreCase)
                ? "（PDF 需要 pypdfium2：pip install pypdfium2）"
                : "";
            return Err("ocr-failed",
                $"Python 退出码 {exit}：{Truncate(stderr.Length > 0 ? stderr : stdout, 400)}{hint}");
        }

        JsonNode? parsed = null;
        try { parsed = JsonNode.Parse(ExtractJson(stdout)); }
        catch (Exception) { /* 下面统一报解析失败 */ }
        if (parsed is null)
            return Err("ocr-failed", "OCR 输出无法解析为 JSON：" + Truncate(stdout, 400));

        if (parsed is JsonObject pdf)
        {
            // PDF：逐页返回文本层或渲染 OCR 的结果，并给出截断口径。
            var pages = pdf["pages"] as JsonArray ?? [];
            var flat = new JsonArray();
            var all = new List<string>();
            foreach (var item in pages)
            {
                if (item is not JsonObject page) continue;
                var pageText = page["text"]?.GetValue<string>() ?? "";
                if (pageText.Length > 0) all.Add(pageText);
                if (page["lines"] is JsonArray lines)
                {
                    foreach (var line in lines)
                    {
                        if (line is JsonObject o) flat.Add(o.DeepClone());
                    }
                }
            }
            _log?.Invoke($"[view_image] OCR PDF {Path.GetFileName(abs)} pages={pages.Count} budget={timeoutMs / 1000}s");
            return new JsonObject
            {
                ["ok"] = true,
                ["path"] = abs,
                ["lang"] = lang,
                ["kind"] = "pdf",
                ["totalPages"] = pdf["totalPages"]?.DeepClone(),
                ["processedPages"] = pages.Count,
                ["truncated"] = pdf["truncated"]?.DeepClone() ?? false,
                ["stoppedReason"] = pdf["stoppedReason"]?.DeepClone(),
                ["text"] = string.Join("\n\n", all),
                ["pages"] = pages.DeepClone(),
                ["lines"] = flat,
            };
        }

        if (parsed is not JsonArray array)
            return Err("ocr-failed", "OCR 输出不是 JSON 数组或 PDF 对象");

        var textLines = new JsonArray();
        var texts = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonObject o) continue;
            var text = o["text"]?.GetValue<string>() ?? "";
            if (text.Length == 0) continue;
            var score = o["score"]?.GetValue<double>() ?? 0;
            var (x, y, w, h) = Bounds(o["box"] as JsonArray);
            texts.Add(text);
            textLines.AddNode((JsonNode)new JsonObject
            {
                ["text"] = text,
                ["x"] = x,
                ["y"] = y,
                ["w"] = w,
                ["h"] = h,
                ["score"] = Math.Round(score, 4),
            });
        }

        _log?.Invoke($"[view_image] OCR {Path.GetFileName(abs)} lang={lang} lines={textLines.Count}");
        return new JsonObject
        {
            ["ok"] = true,
            ["path"] = abs,
            ["lang"] = lang,
            ["text"] = string.Join('\n', texts),
            ["lines"] = textLines,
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

    // ─────────────────────────── llm 模式 ───────────────────────────

    /// <summary>agents.json 的 <c>viewImage.llm</c>（baseUrl + modelId 必填，apiKey / headers 可选）。</summary>
    private sealed record ViewLlmConfig(string BaseUrl, string ModelId, string? ApiKey, JsonObject? Headers);

    /// <summary>每次调用都重读 agents.json：配置改动不要求重启（与 OrchestratorPolicy 同口径）。</summary>
    private ViewLlmConfig? ResolveLlmConfig()
    {
        var injected = LlmConfigOverride?.Invoke();
        if (LlmConfigOverride is not null)
        {
            // 注入了解析器就以它为准：返回 null 表示「未配置」，不再回落到 agents.json。
            if (injected is null) return null;
            var (baseUrl, modelId, apiKey, headers) = injected.Value;
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(modelId)) return null;
            return new ViewLlmConfig(baseUrl.Trim(), modelId.Trim(),
                string.IsNullOrEmpty(apiKey) ? null : apiKey, headers);
        }
        try
        {
            var cfg = SharedConfig.AgentsReadOnly;
            var baseUrl = cfg.GetString("viewImage", "llm", "baseUrl")?.Trim();
            var modelId = cfg.GetString("viewImage", "llm", "modelId")?.Trim();
            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(modelId)) return null;
            var apiKey = cfg.GetString("viewImage", "llm", "apiKey")?.Trim();
            var headers = cfg.Root["viewImage"] is JsonObject vi
                          && vi["llm"] is JsonObject llm
                          && llm["headers"] is JsonObject h
                ? (JsonObject)h.DeepClone()
                : null;
            return new ViewLlmConfig(baseUrl, modelId, string.IsNullOrEmpty(apiKey) ? null : apiKey, headers);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// llm 模式：像素 + prompt → OpenAI 兼容视觉端点，直接返回模型文本。
    /// 未配置或调用失败时回退 raw（附说明），与 ChatACP <c>rawFallbackContent</c> 一致。
    /// </summary>
    private async Task<JsonObject> LlmAsync(string abs, JsonObject args, CancellationToken ct)
    {
        if (IsPdfFile(abs))
            return Err("pdf-llm", $"PDF 不支持 llm 模式（需要像素），请传 mode:\"ocr\"：{abs}");

        var prompt = Str(args, "prompt") ?? "请描述这张图片的内容，并逐字给出其中的文字。";
        var cfg = ResolveLlmConfig();
        if (cfg is null)
        {
            var raw = Data(abs, args, rawNote: true);
            raw["note"] = "viewImage.llm 未配置（agents.json 需要 baseUrl + modelId），已回退 raw 模式。"
                          + (raw["note"]?.GetValue<string>() ?? "");
            return raw;
        }

        try
        {
            var image = Data(abs, args);
            if (image["dataUri"] is not JsonValue uriValue || !uriValue.TryGetValue<string>(out var dataUri))
                return image;
            var url = cfg.BaseUrl.TrimEnd('/');
            if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) url += "/chat/completions";
            var body = new JsonObject
            {
                ["model"] = cfg.ModelId,
                ["messages"] = new JsonArray
                {
                    (JsonNode)new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray
                        {
                            (JsonNode)new JsonObject { ["type"] = "text", ["text"] = prompt },
                            (JsonNode)new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject { ["url"] = dataUri },
                            },
                        },
                    },
                },
                ["temperature"] = 0.1,
            }.ToJsonString();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(LlmTimeoutMs);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (cfg.ApiKey is { Length: > 0 } key)
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            if (cfg.Headers is not null)
            {
                foreach (var (name, value) in cfg.Headers)
                {
                    if (name.Length > 0 && value is JsonValue v && v.TryGetValue<string>(out var header))
                        request.Headers.TryAddWithoutValidation(name, header);
                }
            }
            using var response = await Http.SendAsync(request, budget.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {Truncate(text, 300)}");
            var parsed = JsonNode.Parse(text) as JsonObject;
            var choice = (parsed?["choices"] as JsonArray)?.FirstOrDefault() as JsonObject;
            var content = choice?["message"]?["content"]?.GetValue<string>() ?? "";
            if (content.Length == 0) throw new InvalidOperationException("回包为空");
            _log?.Invoke($"[view_image] llm {Path.GetFileName(abs)} chars={content.Length}");
            return new JsonObject
            {
                ["ok"] = true,
                ["path"] = abs,
                ["mode"] = "llm",
                ["model"] = cfg.ModelId,
                ["text"] = content,
            };
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[view_image] llm 失败，回退 raw：{ex.Message}");
            var raw = Data(abs, args, rawNote: true);
            raw["note"] = "vision LLM 调用失败，已回退 raw 模式：" + ex.Message;
            return raw;
        }
    }

    // ─────────────────────────── Python 探测 / 脚本 ───────────────────────────

    /// <summary>llm 模式共用连接池（与规划器同口径，避免每次 new HttpClient 耗尽端口）。</summary>
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static bool IsPdfFile(string path)
    {
        if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[5];
            var read = fs.Read(head);
            return read == 5 && head.SequenceEqual("%PDF-"u8);
        }
        catch (Exception)
        {
            return false;
        }
    }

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
import json
import sys
import time

MIN_TEXT_LAYER_CHARS = 24


def is_pdf(path):
    try:
        with open(path, 'rb') as f:
            return f.read(5) == b'%PDF-'
    except OSError:
        return False


def page_text(page):
    try:
        return page.get_textpage().get_text_bounded() or ''
    except Exception:
        return ''


def ocr_lines(engine, image):
    result, _ = engine(image)
    lines = []
    for item in (result or []):
        try:
            box, text, conf = item[0], item[1], float(item[2])
        except Exception:
            continue
        lines.append({
            'bbox': [[round(float(p), 1) for p in pt] for pt in box],
            'text': text,
            'confidence': round(conf, 4),
        })
    return lines


def run_pdf(engine, path, max_pages, dpi, budget):
    import pypdfium2 as pdfium

    doc = pdfium.PdfDocument(path)
    total = len(doc)
    limit = min(total, max(1, int(max_pages)))
    started = time.monotonic()
    pages = []
    stopped = None
    for i in range(limit):
        if budget > 0 and pages and (time.monotonic() - started) >= budget:
            stopped = 'time_budget'
            break
        page = doc[i]
        text = page_text(page).strip()
        lines = []
        if len(text) >= MIN_TEXT_LAYER_CHARS:
            source = 'text'
        else:
            bitmap = page.render(scale=float(dpi) / 72.0)
            lines = ocr_lines(engine, bitmap.to_numpy())
            text = '\n'.join(line['text'] for line in lines)
            source = 'ocr'
        pages.append({'page': i + 1, 'source': source, 'text': text, 'lines': lines})
    truncated = total > len(pages)
    if truncated and stopped is None:
        stopped = 'page_cap'
    payload = {
        'kind': 'pdf',
        'totalPages': total,
        'processedPages': len(pages),
        'truncated': truncated,
        'pages': pages,
    }
    if truncated:
        payload['stoppedReason'] = stopped
    return payload


def main():
    from rapidocr_onnxruntime import RapidOCR

    path = sys.argv[1]
    max_pages, dpi, budget = 20, 200, 0.0
    args = sys.argv[2:]
    i = 0
    while i + 1 < len(args):
        if args[i] == '--max-pages':
            max_pages = int(args[i + 1])
        elif args[i] == '--dpi':
            dpi = int(args[i + 1])
        elif args[i] == '--max-seconds':
            budget = float(args[i + 1])
        i += 2

    engine = RapidOCR()
    if is_pdf(path):
        payload = run_pdf(engine, path, max_pages, dpi, budget)
    else:
        payload = ocr_lines(engine, path)
    sys.stdout.buffer.write(json.dumps(payload, ensure_ascii=False).encode('utf-8'))


if __name__ == '__main__':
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

    /// <summary>从 stdout 里截出第一段 JSON（数组 = 单图 OCR；对象 = PDF 逐页结果）。</summary>
    private static string ExtractJson(string text)
    {
        var start = text.IndexOfAny(['[', '{']);
        if (start < 0) return text;
        var end = Math.Max(text.LastIndexOf(']'), text.LastIndexOf('}'));
        return end > start ? text[start..(end + 1)] : text;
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
