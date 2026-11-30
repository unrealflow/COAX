using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// 工具详情结构化构建（ChatACP src/acp-module/chat/toolUi.ts buildToolDetailSections
// 移植）：rawInput → Input 字段行；locations → Locations；content[] →
// Content/Diff/Terminal；rawOutput → 人类优先剥离（returnDisplay / stdout /
// exitCode / FileContent / EditsApplied / 残余浅字段）。面板展开不再是原始 JSON。
// ─────────────────────────────────────────────────────────────────────────────

public static partial class ToolDetailSections
{
    private const int DetailBodyMax = 100_000;
    private const int DetailFieldMax = 32_000;
    private const int LongValueLines = 3;
    private const int LongValueChars = 160;

    private static readonly Regex MonoKeyRe =
        new(@"^(path|file_path|filePath|uri|cwd|target|command|cmd|shell_command|shellCommand|query|pattern|glob|id|sessionId|toolCallId|modelId|url|href)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnsiRe = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);

    private static readonly Regex ExecKeyRe = new("command|cmd|cwd", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PathKeyRe = new("path", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ExitKeyRe = new("exit|command|cwd", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UriPathRe = new("uri|path|mime", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record Ctx(string? Kind);

    // ───────────────────────────── 入口 ─────────────────────────────

    /// <summary>
    /// 从 tool_call update 构建结构化 sections（顺序：Input → Locations →
    /// Content/Diff → 剥离后的 Output/Terminal）。agent 自带 detailSections 时
    /// 由调用方优先透传，不走本构建器。
    /// </summary>
    public static List<WorkerMessageDetailSection> Build(JsonObject update, string? kind)
    {
        var sections = new List<WorkerMessageDetailSection>();
        var ctx = new Ctx(kind);

        if (update["rawInput"] is { } rawIn && NotEmpty(rawIn))
        {
            var cleaned = NormalizeRawInputForDisplay(rawIn, kind);
            var sec = ValueToSection("input", "Input", cleaned);
            if (sec is not null) sections.Add(sec);
        }

        if (LocToSection(update["locations"]) is { } locSec) sections.Add(locSec);

        var contentSecs = ContentBlocksToSections(update["content"]);
        sections.AddRange(contentSecs);
        var hasDiff = contentSecs.Exists(s => s.Kind == "diff");
        var hasContentBody = contentSecs.Exists(s => s.Kind is "content" or "terminal" || (s.Body is { Length: > 0 } && s.Kind != "diff"));

        if (update["rawOutput"] is { } rawOut && NotEmpty(rawOut))
        {
            foreach (var sec in PeelRawOutput(rawOut, hasContentBody, hasDiff, kind))
            {
                // content[] 已展示过同文 → 去重（ChatACP bodiesRoughlyEqual 语义）
                if (hasContentBody
                    && (sec.Kind == "content" || sec.Kind == "output")
                    && !string.IsNullOrEmpty(sec.Body)
                    && contentSecs.Any(c => !string.IsNullOrEmpty(c.Body) && BodiesRoughlyEqual(c.Body, sec.Body!)))
                {
                    continue;
                }
                sections.Add(sec);
            }
        }

        return sections;
    }

    private static bool NotEmpty(JsonNode n) =>
        n is not JsonValue || n.GetValueKind() != JsonValueKind.String || !string.IsNullOrEmpty(n.GetValue<string>());

    // ───────────────────────────── rawInput ─────────────────────────────

    private static JsonNode? NormalizeRawInputForDisplay(JsonNode raw, string? kind)
    {
        if (raw is not JsonObject src) return raw;
        // 解一层内部信封（MCP ToolInput 等），让 Input 段显示真实参数
        JsonObject o;
        foreach (var envelopeKey in new[] { "tool_input", "input", "args" })
        {
            if (src[envelopeKey] is JsonObject inner && src.Count <= 2)
            {
                o = new JsonObject();
                foreach (var kv in inner) o[kv.Key] = kv.Value?.DeepClone();
                goto normalized;
            }
        }
        o = new JsonObject();
        foreach (var kv in src) o[kv.Key] = kv.Value?.DeepClone();
    normalized:
        if (!string.IsNullOrEmpty(kind) && kind != "other") o.Remove("variant");
        foreach (var key in o.Select(kv => kv.Key).ToList())
        {
            if (o[key] is JsonValue && o[key]!.GetValueKind() == JsonValueKind.Null) o.Remove(key);
        }
        return o;
    }

    // ───────────────────────────── locations ─────────────────────────────

    private static WorkerMessageDetailSection? LocToSection(JsonNode? locations)
    {
        if (locations is not JsonArray arr || arr.Count == 0) return null;
        var fields = new List<ToolDetailFieldInfo>();
        for (var i = 0; i < arr.Count; i++)
        {
            var key = arr.Count == 1 ? "path" : $"path[{i}]";
            if (arr[i] is JsonValue sv && sv.TryGetValue<string>(out var s))
            {
                if (!string.IsNullOrWhiteSpace(s)) fields.Add(new ToolDetailFieldInfo { Key = key, Value = s.Trim(), Mono = true });
                continue;
            }
            if (arr[i] is JsonObject o)
            {
                var path = Str(o, "path") ?? Str(o, "uri") ?? Str(o, "filePath") ?? Str(o, "file_path");
                if (path is not null)
                {
                    var line = Num(o, "line") is { } ln ? $":{ln}" : "";
                    fields.Add(new ToolDetailFieldInfo { Key = key, Value = path + line, Mono = true });
                }
                else
                {
                    fields.Add(new ToolDetailFieldInfo { Key = $"loc[{i}]", Value = Truncate(FormatNested(o)), Mono = true });
                }
            }
        }
        return fields.Count > 0 ? new WorkerMessageDetailSection { Kind = "locations", Label = "Locations", Fields = fields } : null;
    }

    // ───────────────────────────── content[] ─────────────────────────────

    private static List<WorkerMessageDetailSection> ContentBlocksToSections(JsonNode? content)
    {
        var sections = new List<WorkerMessageDetailSection>();
        if (content is not JsonArray arr || arr.Count == 0) return sections;
        var textParts = new List<string>();
        var textCount = 0;

        void FlushText()
        {
            if (textParts.Count == 0) return;
            var body = Truncate(string.Join("\n\n", textParts).Trim());
            textParts.Clear();
            if (string.IsNullOrEmpty(body)) return;
            textCount += 1;
            sections.Add(new WorkerMessageDetailSection { Kind = "content", Label = textCount == 1 && sections.Count == 0 ? "Content" : $"Content {textCount}", Body = body });
        }

        foreach (var c in arr)
        {
            if (c is JsonValue sv && sv.TryGetValue<string>(out var s))
            {
                var t = NormalizeDisplay(s).Trim();
                if (t.Length > 0) textParts.Add(t);
                continue;
            }
            if (c is not JsonObject o) continue;
            var type = (Str(o, "type") ?? Str(o, "kind") ?? "").ToLowerInvariant();

            if (type is "content" or "text" or "")
            {
                var txt = ExtractBlockText(o);
                if (!string.IsNullOrWhiteSpace(txt)) { textParts.Add(txt.Trim()); continue; }
            }

            if (type == "diff" || o["oldText"] is not null || o["newText"] is not null || o["old_text"] is not null)
            {
                FlushText();
                var path = Str(o, "path") ?? Str(o, "filePath") ?? Str(o, "file_path") ?? "";
                var oldT = NormalizeDisplay(Str(o, "oldText") ?? Str(o, "old_text") ?? Str(o, "original") ?? "");
                var newT = NormalizeDisplay(Str(o, "newText") ?? Str(o, "new_text") ?? Str(o, "modified") ?? Str(o, "updated") ?? "");
                var fields = new List<ToolDetailFieldInfo>();
                if (path.Length > 0) fields.Add(new ToolDetailFieldInfo { Key = "path", Value = path, Mono = true });
                var bodyLines = new List<string>();
                if (oldT.Length > 0) { bodyLines.Add("── before ──"); bodyLines.Add(oldT); }
                if (newT.Length > 0) { bodyLines.Add("── after ──"); bodyLines.Add(newT); }
                var rawDiff = Str(o, "diff");
                if (!string.IsNullOrWhiteSpace(rawDiff)) bodyLines.Add(NormalizeDisplay(rawDiff));
                if (fields.Count > 0 || bodyLines.Count > 0)
                {
                    sections.Add(new WorkerMessageDetailSection
                    {
                        Kind = "diff",
                        Label = path.Length > 0 ? $"Diff · {Basename(path)}" : "Diff",
                        Fields = fields.Count > 0 ? fields : null,
                        Body = bodyLines.Count > 0 ? Truncate(string.Join("\n", bodyLines)) : null,
                    });
                }
                continue;
            }

            if (type is "terminal" or "command")
            {
                FlushText();
                var fields = new List<ToolDetailFieldInfo>();
                foreach (var k in new[] { "command", "cmd", "exitCode", "exit_code", "cwd" })
                {
                    var v = Str(o, k);
                    if (!string.IsNullOrEmpty(v))
                        fields.Add(new ToolDetailFieldInfo { Key = k.Replace("_", ""), Value = NormalizeDisplay(v), Mono = ExecKeyRe.IsMatch(k) });
                }
                var outText = ExtractBlockText(o)
                    ?? (Str(o, "stdout") is { } so ? NormalizeDisplay(so) : null)
                    ?? (Str(o, "output") is { } oo ? NormalizeDisplay(oo) : null);
                sections.Add(new WorkerMessageDetailSection
                {
                    Kind = "terminal",
                    Label = "Terminal",
                    Fields = fields.Count > 0 ? fields : null,
                    Body = string.IsNullOrEmpty(outText) ? null : Truncate(outText),
                });
                continue;
            }

            if (type is "resource" or "resource_link" or "image")
            {
                FlushText();
                var fields = new List<ToolDetailFieldInfo>();
                foreach (var k in new[] { "uri", "path", "mimeType", "mime_type", "name", "title" })
                {
                    var v = Str(o, k);
                    if (!string.IsNullOrWhiteSpace(v))
                        fields.Add(new ToolDetailFieldInfo { Key = k.Replace("_", ""), Value = v, Mono = UriPathRe.IsMatch(k) });
                }
                var t = ExtractBlockText(o);
                sections.Add(new WorkerMessageDetailSection
                {
                    Kind = string.IsNullOrEmpty(type) ? "resource" : type,
                    Label = type == "image" ? "Image" : "Resource",
                    Fields = fields.Count > 0 ? fields : null,
                    Body = string.IsNullOrEmpty(t) ? null : Truncate(t),
                });
                continue;
            }

            // 未知块：抽取文本兜底
            var fallback = ExtractBlockText(o);
            if (!string.IsNullOrWhiteSpace(fallback)) textParts.Add(fallback.Trim());
        }
        FlushText();
        return sections;
    }

    private static string? ExtractBlockText(JsonObject o)
    {
        var t = Str(o, "text");
        if (t is not null) return NormalizeDisplay(t);
        if (o["content"] is JsonValue cv && cv.TryGetValue<string>(out var nested)) return NormalizeDisplay(nested);
        if (o["content"] is JsonObject cn)
        {
            var nt = Str(cn, "text");
            if (nt is not null) return NormalizeDisplay(nt);
        }
        var output = Str(o, "output");
        if (output is not null) return NormalizeDisplay(output);
        var result = Str(o, "result");
        if (result is not null) return NormalizeDisplay(result);
        return null;
    }

    // ───────────────────────────── rawOutput 剥离 ─────────────────────────────

    private static List<WorkerMessageDetailSection> PeelRawOutput(JsonNode rawOutput, bool hasContentBody, bool hasDiff, string? kind)
    {
        if (rawOutput is JsonValue sv)
        {
            if (sv.TryGetValue<string>(out var s))
            {
                var sec = ValueToSection("output", "Output", s);
                return sec is null ? [] : [sec];
            }
            return [];
        }
        if (rawOutput is not JsonObject src) return [];

        var sections = new List<WorkerMessageDetailSection>();
        var o = new JsonObject();
        foreach (var kv in src) o[kv.Key] = kv.Value?.DeepClone();

        // myflicker：returnDisplay 是人类面；llmContent 是模型面（绝不进主 UI）
        var rd = o["returnDisplay"];
        if (rd is not null && NotEmptyNode(rd))
        {
            string? body;
            if (rd is JsonValue rv && rv.TryGetValue<string>(out var rds)) body = NormalizeDisplay(rds);
            else if (rd is JsonObject rdo)
            {
                body = Str(rdo, "text") is { } t1 ? NormalizeDisplay(t1)
                    : Str(rdo, "content") is { } t2 ? NormalizeDisplay(t2)
                    : FormatNested(rdo);
            }
            else body = FormatNested(rd);
            if (!string.IsNullOrWhiteSpace(body))
                sections.Add(new WorkerMessageDetailSection { Kind = "output", Label = "Output", Body = Truncate(body.Trim()) });
            o.Remove("returnDisplay");
            o.Remove("llmContent");
        }
        else if (o["llmContent"] is JsonValue lv && lv.TryGetValue<string>(out var llc) && !string.IsNullOrWhiteSpace(llc))
        {
            if (!hasContentBody)
                sections.Add(new WorkerMessageDetailSection { Kind = "output", Label = "Output", Body = Truncate(NormalizeDisplay(llc.Trim())) });
            o.Remove("llmContent");
        }

        // Grok ReadFile：FileContent 三元组与 content[] 重复
        if (o["FileContent"] is JsonObject fc)
        {
            if (!hasContentBody)
            {
                var text = Str(fc, "content") ?? Str(fc, "content_concise") ?? Str(fc, "raw_output") ?? "";
                if (text.Trim().Length > 0)
                {
                    var fields = new List<ToolDetailFieldInfo>();
                    var ap = Str(fc, "absolute_path");
                    if (ap is not null) fields.Add(new ToolDetailFieldInfo { Key = "path", Value = ap, Mono = true });
                    if (fc["total_lines"] is JsonValue tv && tv.TryGetValue<long>(out var lines))
                        fields.Add(new ToolDetailFieldInfo { Key = "lines", Value = lines.ToString() });
                    sections.Add(new WorkerMessageDetailSection { Kind = "content", Label = "Content", Fields = fields.Count > 0 ? fields : null, Body = Truncate(NormalizeDisplay(text.Trim())) });
                }
            }
            o.Remove("FileContent");
        }

        // Grok ListDir：Content.content 树
        if (o["Content"] is JsonObject cOuter && cOuter["content"] is JsonValue cc && cc.TryGetValue<string>(out var listing) && listing.Trim().Length > 0 && !hasContentBody)
        {
            var fields = new List<ToolDetailFieldInfo>();
            var arp = Str(cOuter, "absolute_root_path");
            if (arp is not null) fields.Add(new ToolDetailFieldInfo { Key = "path", Value = arp, Mono = true });
            sections.Add(new WorkerMessageDetailSection { Kind = "content", Label = "Listing", Fields = fields.Count > 0 ? fields : null, Body = Truncate(NormalizeDisplay(listing.Trim())) });
            o.Remove("Content");
        }

        // Grok edit：EditsApplied 是嵌套 dump；content[] 已有 diff 时省略
        if (o["EditsApplied"] is { } ea)
        {
            if (!hasDiff)
            {
                if (ea is JsonObject eao)
                {
                    var fields = new List<ToolDetailFieldInfo>();
                    foreach (var k in new[] { "path", "file_path", "filePath", "count", "replacements" })
                    {
                        var v = Str(eao, k) ?? (eao[k] is JsonValue nv && nv.TryGetValue<double>(out var d) ? d.ToString() : null);
                        if (v is not null)
                            fields.Add(new ToolDetailFieldInfo { Key = k, Value = v, Mono = PathKeyRe.IsMatch(k) });
                    }
                    if (fields.Count > 0)
                        sections.Add(new WorkerMessageDetailSection { Kind = "output", Label = "Edits", Fields = fields });
                    else
                    {
                        var pretty = FormatNested(eao);
                        if (!string.IsNullOrEmpty(pretty) && pretty != "{}")
                            sections.Add(new WorkerMessageDetailSection { Kind = "output", Label = "Edits", Body = Truncate(pretty, Math.Min(DetailBodyMax, 8000)) });
                    }
                }
            }
            o.Remove("EditsApplied");
        }

        // prompt 面重复键 — 人类文本已展示时绝不进主 UI
        foreach (var k in new[] { "tool_output_for_prompt", "tool_output_for_prompt_concise", "summary_for_prompt", "content_concise" })
            o.Remove(k);

        // 终端类：stdout/output 字符串 + exitCode/command/cwd 字段
        var terminalBody = "";
        var terminalFields = new List<ToolDetailFieldInfo>();
        var ofp = Str(o, "output_for_prompt");
        if (!string.IsNullOrWhiteSpace(ofp))
        {
            terminalBody = NormalizeDisplay(ofp.Trim());
            o.Remove("output_for_prompt");
        }
        foreach (var k in new[] { "output", "stdout", "stderr", "data", "bytes" })
        {
            var v = Str(o, k);
            if (string.IsNullOrEmpty(v)) { if (o[k] is not null && o[k] is not JsonObject) o.Remove(k); continue; }
            if (k == "stderr")
                terminalFields.Add(new ToolDetailFieldInfo { Key = "stderr", Value = NormalizeDisplay(v), Mono = true });
            else if (terminalBody.Length == 0)
                terminalBody = NormalizeDisplay(v);
            o.Remove(k);
        }
        foreach (var k in new[] { "exitCode", "exit_code", "command", "cmd", "cwd" })
        {
            var v = Str(o, k);
            if (!string.IsNullOrEmpty(v))
            {
                terminalFields.Add(new ToolDetailFieldInfo { Key = k.Replace("_", ""), Value = v, Mono = ExecKeyRe.IsMatch(k) });
                o.Remove(k);
            }
        }
        if (terminalBody.Length > 0 || terminalFields.Count > 0)
        {
            var isExec = kind == "execute" || terminalFields.Exists(f => ExecKeyRe.IsMatch(f.Key));
            sections.Add(new WorkerMessageDetailSection
            {
                Kind = isExec ? "terminal" : "output",
                Label = isExec ? "Terminal" : "Output",
                Fields = terminalFields.Count > 0 ? terminalFields : null,
                Body = terminalBody.Length > 0 ? Truncate(terminalBody) : null,
            });
        }

        // 残余浅字段 → Details/Output 段（drop null/''/噪声元数据）
        var noise = new HashSet<string>(StringComparer.Ordinal) { "maxResultSizeChars", "max_result_size_chars", "maxResultSize", "truncated", "isTruncated", "is_truncated" };
        var rest = new JsonObject();
        foreach (var kv in o)
        {
            if (noise.Contains(kv.Key)) continue;
            if (kv.Value is null || (kv.Value is JsonValue jv && jv.TryGetValue<string>(out var st) && st.Length == 0)) continue;
            rest[kv.Key] = kv.Value.DeepClone();
        }
        if (rest.Count > 0)
        {
            var sec = ValueToSection("output", sections.Count > 0 ? "Details" : "Output", rest);
            if (sec is not null) sections.Add(sec);
        }

        return sections;
    }

    private static bool NotEmptyNode(JsonNode n) =>
        !(n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 0);

    // ───────────────────────────── 值 → 段 ─────────────────────────────

    private static WorkerMessageDetailSection? ValueToSection(string kind, string label, JsonNode? value)
    {
        if (value is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var s))
            {
                var trimmed = s.Trim();
                if (trimmed.Length == 0) return null;
                // "实际是对象的 JSON 字符串" → 解包递归
                if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                {
                    try
                    {
                        var parsed = JsonNode.Parse(trimmed);
                        if (parsed is JsonObject or JsonArray) return ValueToSection(kind, label, parsed);
                    }
                    catch { /* 纯文本 */ }
                }
                return new WorkerMessageDetailSection { Kind = kind, Label = label, Body = Truncate(NormalizeDisplay(trimmed)) };
            }
            if (jv.TryGetValue<double>(out var d)) return new WorkerMessageDetailSection { Kind = kind, Label = label, Body = d.ToString() };
            if (jv.TryGetValue<bool>(out var b)) return new WorkerMessageDetailSection { Kind = kind, Label = label, Body = b.ToString() };
            return null;
        }

        if (value is JsonArray arr)
        {
            if (arr.Count == 0) return null;
            var allLeaf = arr.All(x => x is not (JsonObject or JsonArray));
            if (allLeaf)
            {
                var lines = arr.Select(x => x is JsonValue pv && pv.TryGetValue<string>(out var ps)
                    ? NormalizeDisplay(ps)
                    : x?.ToJsonString().Trim('"') ?? "null");
                return new WorkerMessageDetailSection { Kind = kind, Label = label, Body = Truncate(string.Join("\n", lines)) };
            }
            return new WorkerMessageDetailSection { Kind = kind, Label = label, Body = Truncate(FormatNested(arr)) };
        }

        if (value is JsonObject obj)
        {
            if (obj.Count == 0) return null;
            var fields = new List<ToolDetailFieldInfo>();
            var longBodies = new List<string>();

            foreach (var kv in obj)
            {
                var key = kv.Key;
                var v = kv.Value;
                if (v is null) continue;

                if (v is JsonObject || v is JsonArray)
                {
                    var nested = Truncate(FormatNested(v), DetailFieldMax);
                    if (LooksLong(nested)) longBodies.Add($"{key}:\n{nested}");
                    else fields.Add(new ToolDetailFieldInfo { Key = key, Value = nested, Mono = true });
                    continue;
                }
                if (v is JsonValue pv2 && pv2.TryGetValue<string>(out var sv2))
                {
                    var pathLike = MonoKeyRe.IsMatch(key);
                    var text = pathLike ? sv2 : NormalizeDisplay(sv2);
                    if (text.Length > DetailFieldMax) text = text[..DetailFieldMax] + "…";
                    if (LooksLong(text)) longBodies.Add($"{key}:\n{text}");
                    else fields.Add(new ToolDetailFieldInfo { Key = key, Value = text, Mono = pathLike || text.Contains('/') || text.Contains('\\') || text.Contains('\t') });
                    continue;
                }
                if (v is JsonValue numv && numv.TryGetValue<double>(out var dn)) { fields.Add(new ToolDetailFieldInfo { Key = key, Value = FormatNumber(dn) }); continue; }
                if (v is JsonValue bv && bv.TryGetValue<bool>(out var db)) { fields.Add(new ToolDetailFieldInfo { Key = key, Value = db.ToString() }); continue; }
            }

            var body = longBodies.Count > 0 ? Truncate(string.Join("\n\n", longBodies)) : null;
            if (fields.Count == 0 && body is null) return null;
            return new WorkerMessageDetailSection { Kind = kind, Label = label, Fields = fields.Count > 0 ? fields : null, Body = body };
        }

        if (value is null) return null;
        return new WorkerMessageDetailSection { Kind = kind, Label = label, Body = Truncate(value.ToJsonString()) };
    }

    // ───────────────────────────── 辅助 ─────────────────────────────

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long? Num(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    private static string FormatNumber(double d) =>
        d == Math.Floor(d) && !double.IsInfinity(d) ? ((long)d).ToString() : d.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string NormalizeDisplay(string s) =>
        AnsiRe.Replace((s ?? "").Replace("\\r\\n", "\n").Replace("\\n", "\n").Replace("\\r", "\n").Replace("\\t", "\t").Replace("\\\"", "\"").Replace("\r\n", "\n").Replace("\r", "\n"), "");

    private static string Truncate(string s, int max = DetailBodyMax)
    {
        if (s.Length <= max) return s;
        return s[..max] + "\n…";
    }

    private static bool LooksLong(string s) =>
        s.Contains('\n') || s.Length > LongValueChars || s.Split('\n').Length > LongValueLines;

    private static string Basename(string path)
    {
        var i = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        return i >= 0 ? path[(i + 1)..] : path;
    }

    private static bool BodiesRoughlyEqual(string a, string b)
    {
        var na = System.Text.RegularExpressions.Regex.Replace(a, @"\s+", " ").Trim()[..Math.Min(200, a.Length)];
        var nb = System.Text.RegularExpressions.Regex.Replace(b, @"\s+", " ").Trim()[..Math.Min(200, b.Length)];
        if (na.Length == 0 || nb.Length == 0) return false;
        return na == nb || na.Contains(nb.Length > 80 ? nb[..80] : nb) || nb.Contains(na.Length > 80 ? na[..80] : na);
    }

    /// <summary>人类可读嵌套值（多行布局优先，字符串字段换行保持真实字符）。</summary>
    private static string FormatNested(JsonNode? value, int indent = 0)
    {
        var pad = new string(' ', indent * 2);
        if (value is null || value.GetValueKind() == JsonValueKind.Null) return "null";
        if (value is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var s)) return NormalizeDisplay(s);
            if (jv.TryGetValue<double>(out var d)) return FormatNumber(d);
            if (jv.TryGetValue<bool>(out var b)) return b.ToString();
            return jv.ToJsonString().Trim('"');
        }
        if (value is JsonArray arr)
        {
            if (arr.Count == 0) return "[]";
            if (arr.All(x => x is not (JsonObject or JsonArray)))
                return string.Join("\n", arr.Select(x => pad + "• " + FormatNested(x, 0)));
            return string.Join("\n", arr.Select((x, i) =>
            {
                var inner = FormatNested(x, indent + 1);
                return inner.Contains('\n') ? $"{pad}[{i}]\n{inner}" : $"{pad}[{i}] {inner}";
            }));
        }
        if (value is JsonObject obj)
        {
            if (obj.Count == 0) return "{}";
            return string.Join("\n", obj.Select(kv =>
            {
                var v = kv.Value;
                if (v is not null && v.GetValueKind() is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var inner = FormatNested(v, indent + 1);
                    return $"{pad}{kv.Key}:\n{inner}";
                }
                var text = FormatNested(v, 0);
                if (text.Contains('\n'))
                    return $"{pad}{kv.Key}:\n" + string.Join("\n", text.Split('\n').Select(line => pad + "  " + line));
                return $"{pad}{kv.Key}: {text}";
            }));
        }
        return value.ToJsonString();
    }
}
