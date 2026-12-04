using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using SkiaSharp;

namespace Coax.Spike;

/// <summary>
/// view_image 场景（对齐 ChatACP <c>bridge/viewImage.ts</c>）：
/// raw 默认 / data 别名 / 未知 mode 回落 / PDF 的 raw 拒绝 / llm 未配置回落 /
/// llm 端点调用 / PDF 逐页 OCR / 20 MiB 闸门。
/// </summary>
internal static class ViewImageScenario
{
    public static async Task RunAsync(string root, List<string> failures)
    {
        Console.WriteLine("=== 场景 view_image：raw / ocr / llm / PDF ===");
        var dir = Path.GetFullPath(Path.Combine(root, "view-image-" + Environment.ProcessId));
        Directory.CreateDirectory(dir);
        try
        {
            var service = new ViewImageService(dir, msg => Console.WriteLine("  [view] " + msg));
            var png = Path.Combine(dir, "probe.png");
            CreatePng(png, 40, 24);

            // ① 默认 = raw：像素 + note，PDF 之外都能直接给视觉模型。
            var dflt = await service.RunAsync(new JsonObject { ["path"] = png });
            var note = dflt["note"]?.GetValue<string>() ?? "";
            Check(failures, "VI-RAW-DEFAULT",
                dflt["ok"]?.GetValue<bool>() == true
                && (dflt["dataUri"]?.GetValue<string>() ?? "").StartsWith("data:image/png;base64,", StringComparison.Ordinal)
                && note.Contains("原始像素", StringComparison.Ordinal),
                $"ok={dflt["ok"]} note='{Head(note, 60)}'");

            // ② data 是 raw 的别名（旧调用方的 mode 不需要改）。
            var alias = await service.RunAsync(new JsonObject { ["path"] = png, ["mode"] = "data" });
            Check(failures, "VI-RAW-ALIAS", alias["ok"]?.GetValue<bool>() == true
                && (alias["dataUri"]?.GetValue<string>() ?? "").Length > 32,
                $"ok={alias["ok"]}");

            // ③ 未知 mode 按 raw 处理（ChatACP 同口径，不把拼写错误变成失败）。
            var unknown = await service.RunAsync(new JsonObject { ["path"] = png, ["mode"] = "bogus" });
            Check(failures, "VI-MODE-UNKNOWN-RAW", unknown["ok"]?.GetValue<bool>() == true
                && (unknown["dataUri"]?.GetValue<string>() ?? "").Length > 32,
                $"ok={unknown["ok"]}");

            // ④ PDF 的 raw / llm 没有像素：明确拒绝并提示走 ocr。
            var pdf = Path.Combine(dir, "probe.pdf");
            CreatePdf(pdf);
            var pdfRaw = await service.RunAsync(new JsonObject { ["path"] = pdf, ["mode"] = "raw" });
            Check(failures, "VI-PDF-RAW-REJECT",
                pdfRaw["error"]?.GetValue<string>() == "pdf-raw",
                $"error={pdfRaw["error"]?.GetValue<string>() ?? "(none)"}");

            // ⑤ llm 未配置：回退 raw 并说明原因（不报错）。
            var unconfigured = new ViewImageService(dir, _ => { }) { LlmConfigOverride = () => null };
            var fallback = await unconfigured.RunAsync(new JsonObject { ["path"] = png, ["mode"] = "llm" });
            Check(failures, "VI-LLM-FALLBACK",
                fallback["ok"]?.GetValue<bool>() == true
                && (fallback["note"]?.GetValue<string>() ?? "").Contains("未配置", StringComparison.Ordinal),
                $"ok={fallback["ok"]} note='{Head(fallback["note"]?.GetValue<string>() ?? "", 60)}'");

            // ⑥ llm 端点：本地回环 HTTP 返回固定文本，验证请求体与回包解析。
            using var server = new LoopbackVisionServer("COAX-VISION-OK");
            var configured = new ViewImageService(dir, _ => { })
            {
                LlmConfigOverride = () => (server.BaseUrl, "coax-test-vision", "test-key", null),
            };
            var llm = await configured.RunAsync(new JsonObject
            {
                ["path"] = png,
                ["mode"] = "llm",
                ["prompt"] = "这张图是什么？",
            });
            Check(failures, "VI-LLM-ENDPOINT",
                llm["ok"]?.GetValue<bool>() == true
                && (llm["text"]?.GetValue<string>() ?? "") == "COAX-VISION-OK"
                && server.SawImageBlock && server.SawAuth,
                $"ok={llm["ok"]} text={Head(llm["text"]?.GetValue<string>() ?? "", 40)} " +
                $"image={server.SawImageBlock} auth={server.SawAuth}");

            // ⑦ PDF 逐页：文本层直取；无文本层的页面按 200 DPI 渲染后 OCR。
            if (ViewImageService.OcrAvailable)
            {
                var pdfOcr = await service.RunAsync(new JsonObject { ["path"] = pdf, ["mode"] = "ocr" });
                var pages = pdfOcr["pages"] as JsonArray;
                var source = pages is { Count: > 0 } && pages[0] is JsonObject p0
                    ? p0["source"]?.GetValue<string>() ?? ""
                    : "";
                Check(failures, "VI-PDF-OCR",
                    pdfOcr["ok"]?.GetValue<bool>() == true
                    && pdfOcr["kind"]?.GetValue<string>() == "pdf"
                    && pages is { Count: > 0 }
                    && source is "text" or "ocr",
                    $"ok={pdfOcr["ok"]} kind={pdfOcr["kind"]} pages={pages?.Count} source={source} " +
                    $"err={pdfOcr["error"]?.GetValue<string>() ?? "(none)"}");
            }
            else
            {
                Console.WriteLine("  [view] 跳过 VI-PDF-OCR：未探测到 Python + rapidocr_onnxruntime");
            }

            // ⑧ 20 MiB 上限：在读像素之前拒绝（稀疏文件即可验证闸门）。
            var huge = Path.Combine(dir, "huge.png");
            using (var fs = File.Create(huge)) fs.SetLength(ViewImageService.MaxImageBytes + 1);
            var tooLarge = await service.RunAsync(new JsonObject { ["path"] = huge });
            Check(failures, "VI-IMAGE-TOO-LARGE",
                tooLarge["error"]?.GetValue<string>() == "too-large",
                $"error={tooLarge["error"]?.GetValue<string>() ?? "(none)"}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 取证目录可能仍被占用 */ }
        }
        Console.WriteLine();
    }

    private static void CreatePng(string path, int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x2D, 0x7A, 0xE0));
            using var paint = new SKPaint { Color = new SKColor(0xF0, 0xC0, 0x40) };
            canvas.DrawRect(SKRect.Create(4, 4, width - 8, height - 8), paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        encoded.SaveTo(stream);
    }

    /// <summary>生成一页 PDF：有字号可提取的文本层（pdfium 取不到时走渲染 OCR 分支）。</summary>
    private static void CreatePdf(string path)
    {
        using var stream = File.Create(path);
        using var document = SKDocument.CreatePdf(stream);
        var canvas = document.BeginPage(320, 120);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 18);
        canvas.DrawText("COAX PDF VIEW", 24, 60, SKTextAlign.Left, font, paint);
        document.EndPage();
        document.Close();
    }

    private static string Head(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static void Check(List<string> failures, string name, bool pass, string detail)
    {
        Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] {name} · {detail}");
        if (!pass) failures.Add($"{name}: {detail}");
    }

    /// <summary>最小 OpenAI 兼容视觉端点：只接受 /chat/completions，回固定文本。</summary>
    private sealed class LoopbackVisionServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public LoopbackVisionServer(string reply)
        {
            var port = FindFreePort();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
                    catch (Exception) { return; }
                    try
                    {
                        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        if (body.Contains("image_url", StringComparison.Ordinal)) SawImageBlock = true;
                        SawAuth = context.Request.Headers["Authorization"] == "Bearer test-key";
                        var payload = new JsonObject
                        {
                            ["choices"] = new JsonArray
                            {
                                (JsonNode)new JsonObject
                                {
                                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = reply },
                                },
                            },
                        }.ToJsonString();
                        var bytes = Encoding.UTF8.GetBytes(payload);
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = bytes.Length;
                        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                    }
                    finally
                    {
                        try { context.Response.Close(); } catch (Exception) { /* 已关闭 */ }
                    }
                }
            });
        }

        public string BaseUrl { get; }

        public bool SawImageBlock { get; private set; }

        public bool SawAuth { get; private set; }

        public void Dispose()
        {
            try { _listener.Stop(); } catch (Exception) { /* 已停止 */ }
            try { _listener.Close(); } catch (Exception) { /* 已关闭 */ }
            try { _loop.Wait(2_000); } catch (Exception) { /* 循环已退出 */ }
        }

        private static int FindFreePort()
        {
            using var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            return ((IPEndPoint)tcp.LocalEndpoint).Port;
        }
    }
}
