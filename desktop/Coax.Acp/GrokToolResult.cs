using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>工具结果的语义类别（按 <c>_meta["x.ai/tool"].name</c> 与 <c>kind</c> 推断）。</summary>
public enum GrokToolOperation
{
    Unknown = 0,
    Read,
    Write,
    Edit,
    List,
    Search,
}

/// <summary>结果里的一段文件修改（<c>content</c> 数组的 <c>diff</c> 块）。</summary>
public sealed record GrokToolDiff(string Path, string? Before, string? After);

/// <summary>
/// Grok 工具结果的统一模型（需求 2）。输入是 <c>tool_call</c> / <c>tool_call_update</c> 的 update 对象，
/// 按「diff → rawOutput → content text → rawInput」降级提取：
/// <list type="bullet">
/// <item><c>content[].type == "diff"</c>：<c>oldText</c> / <c>newText</c> 是 hunk 级修改；</item>
/// <item><c>rawOutput.ReadFile.FileContent</c>：<c>content</c>（带行号）/ <c>content_concise</c> / <c>raw_output</c>（原文）；</item>
/// <item><c>content[].content.text</c>：工具输出的嵌套文本块；</item>
/// <item><c>rawInput</c>：<c>file_path</c> / <c>line</c> / <c>limit</c> / <c>content</c> / <c>old_string</c> / <c>new_string</c>。</item>
/// </list>
/// 历史会话可能没有 <c>rawOutput</c>，只有 content 文本；解析不会因此失败。
/// </summary>
public sealed record GrokToolResult(
    GrokToolOperation Operation,
    string? Path,
    int? StartLine,
    int? EndLine,
    string? Before,
    string? After,
    string Text,
    string? RawOutput,
    IReadOnlyList<GrokToolDiff> Diffs,
    JsonObject Source)
{
    public bool HasDiff => Diffs.Count > 0;

    public bool HasPayload => Text.Length > 0 || HasDiff || RawOutput is { Length: > 0 } || Path is { Length: > 0 };

    /// <summary>结果里出现的文件位置（<c>locations</c> 与检索正文的命中首列），供 Quick Open 最近索引。</summary>
    public IReadOnlyList<string> Locations { get; init; } = [];

    /// <summary>MCP 工具结果：<c>rawOutput.type == "MCP"</c>，载荷在 <c>output.OkayOutput/Error</c> 字符串里。</summary>
    public bool IsMcp { get; init; }
    public string? McpServer { get; init; }
    public string? McpTool { get; init; }
    public bool McpIsError { get; init; }
    public bool McpHasEnvelope { get; init; }

    /// <summary>原始 MCP rawOutput 信封 JSON（供详情 Raw JSON 切换）；超过预算返回 null，避免复制大正文。</summary>
    public string? RawOutputEnvelopeJson(int maxChars = 64 * 1024)
    {
        if (Source["rawOutput"] is not { } node) return null;
        var json = node.ToDisplayJson();
        return json.Length <= maxChars ? json : null;
    }

    public static GrokToolResult Parse(GrokToolCall call)
    {
        var raw = call.Raw;
        var operation = OperationOf(call.ToolName, call.Kind);
        var diffs = new List<GrokToolDiff>();
        var text = ContentText(raw["content"], diffs, depth: 0);
        var isMcp = false;
        var mcpHasEnvelope = false;
        var mcpIsError = false;
        string? mcpServer = null;
        string? mcpTool = null;
        if (Json.Obj(raw["rawOutput"]) is { } rawOutputObject &&
            string.Equals(Json.StrOf(rawOutputObject, "type"), "MCP", StringComparison.OrdinalIgnoreCase))
        {
            isMcp = true;
            mcpHasEnvelope = true;
            mcpServer = Json.StrOf(rawOutputObject, "server_name") ?? Json.StrOf(rawOutputObject, "serverName");
            mcpTool = Json.StrOf(rawOutputObject, "tool_name") ?? Json.StrOf(rawOutputObject, "toolName");
            mcpIsError = Json.BoolOf(rawOutputObject, "is_error") ?? false;
            string? payload = null;
            if (rawOutputObject["output"] is JsonObject output)
            {
                payload = Json.StrOf(output, "OkayOutput");
                if (payload is null)
                {
                    var error = Json.StrOf(output, "Error");
                    if (error is not null)
                    {
                        payload = error;
                        mcpIsError = true;
                    }
                    else
                    {
                        foreach (var pair in output)
                        {
                            if (Json.Str(pair.Value) is not { Length: > 0 } any) continue;
                            payload = any;
                            break;
                        }
                    }
                }
            }
            else if (Json.Str(rawOutputObject["output"]) is { } direct)
            {
                payload = direct;
            }
            if (payload is not null) text = payload;
        }

        var fileContent = FileContentOf(raw);
        var path = FirstPath(diffs, call.Path, fileContent);
        var input = ToolPath.InputOf(raw);
        path ??= InputPath(input);

        var startLine = InputInt(input, "line", "start_line", "startLine");
        var limit = InputInt(input, "limit");
        var inputEnd = InputInt(input, "end_line", "endLine");
        var endLine = startLine is int start && limit is int count
            ? start + Math.Max(0, count) - 1
            : inputEnd;
        if (startLine is null && fileContent is not null)
            startLine = Json.IntOf(fileContent, "offset");
        if (operation == GrokToolOperation.Read && text.Length == 0 && fileContent is not null)
            text = Json.StrOf(fileContent, "content")
                   ?? Json.StrOf(fileContent, "content_concise")
                   ?? "";
        if (operation == GrokToolOperation.Unknown && fileContent is not null)
            operation = GrokToolOperation.Read;
        if (operation == GrokToolOperation.Unknown && Json.StrOf(Json.Obj(raw["rawOutput"]), "type") == "ReadFile")
            operation = GrokToolOperation.Read;

        string? before = diffs.Count > 0 ? diffs[0].Before : null;
        string? after = diffs.Count > 0 ? diffs[0].After : null;
        if (input is not null)
        {
            if (after is null && operation == GrokToolOperation.Write)
                after = Json.StrOf(input, "content");
            if (after is null)
                after = Json.StrOf(input, "new_string") ?? Json.StrOf(input, "newText");
            if (before is null)
                before = Json.StrOf(input, "old_string") ?? Json.StrOf(input, "oldText");
        }

        var rawOutput = fileContent is null
            ? null
            : Json.StrOf(fileContent, "raw_output") ?? Json.StrOf(fileContent, "rawOutput");
        if (text.Length == 0 && rawOutput is { Length: > 0 }) text = rawOutput;

        var result = new GrokToolResult(operation, path, startLine, endLine, before, after, text,
            rawOutput, diffs, raw);
        return result with
        {
            Locations = CollectLocations(raw, text),
            IsMcp = isMcp,
            McpServer = mcpServer,
            McpTool = mcpTool,
            McpIsError = mcpIsError,
            McpHasEnvelope = mcpHasEnvelope,
        };
    }

    /// <summary>
    /// 收集结果里的文件位置：<c>locations[]</c> 的 path，加上检索 / 列目录正文里按
    /// <see cref="FileRefParser"/> 规则识别出的命中首列（grep 的 <c>path:line:内容</c>）。
    /// </summary>
    private static List<string> CollectLocations(JsonObject raw, string text)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (raw["locations"] is JsonArray locations)
        {
            foreach (var node in locations)
            {
                if (Json.StrOf(Json.Obj(node), "path") is { Length: > 0 } path && seen.Add(path))
                    list.Add(path);
            }
        }
        foreach (var line in text.Split('\n'))
        {
            if (list.Count >= 200) break;
            foreach (var span in FileRefParser.Scan(line))
            {
                if (seen.Add(span.Reference.Path)) list.Add(span.Reference.Path);
                break;
            }
        }
        return list;
    }

    /// <summary>
    /// 工具 content 的可见文本：块数组 / 单块 / 裸字符串都按同一规则展开；
    /// <c>diff</c> 块跳过（由 <see cref="Diffs"/> 承载），图片块转 data URI。
    /// </summary>
    public static string TextOf(JsonNode? node)
    {
        var diffs = new List<GrokToolDiff>();
        return ContentText(node, diffs, depth: 0);
    }

    private static string ContentText(JsonNode? node, List<GrokToolDiff> diffs, int depth)
    {
        if (node is null || depth > 4) return "";
        var parts = new List<string>();
        Collect(node, parts, diffs, depth);
        return string.Join("\n", parts);
    }

    private static void Collect(JsonNode? node, List<string> parts, List<GrokToolDiff> diffs, int depth)
    {
        if (node is null || depth > 4) return;
        switch (node)
        {
            case JsonArray array:
                foreach (var item in array) Collect(item, parts, diffs, depth + 1);
                return;
            case JsonValue value when value.TryGetValue<string>(out var plain):
                if (plain.Length > 0) parts.Add(plain);
                return;
        }
        if (node is not JsonObject block) return;

        var type = Json.StrOf(block, "type");
        if (type == "diff")
        {
            var path = Json.StrOf(block, "path") ?? Json.StrOf(block, "file") ?? "";
            diffs.Add(new GrokToolDiff(
                path,
                Json.StrOf(block, "oldText") ?? Json.StrOf(block, "old_text"),
                Json.StrOf(block, "newText") ?? Json.StrOf(block, "new_text")));
            return;
        }

        if (type == "image" && Json.StrOf(block, "data") is { Length: > 0 } data)
        {
            var mime = Json.StrOf(block, "mimeType") ?? Json.StrOf(block, "mime") ?? "image/png";
            parts.Add($"data:{mime};base64,{data}");
            return;
        }

        if (Json.Str(block["text"]) is { Length: > 0 } text)
        {
            parts.Add(text);
            return;
        }

        if (block["content"] is { } inner) Collect(inner, parts, diffs, depth + 1);
    }

    private static JsonObject? FileContentOf(JsonObject raw)
    {
        var output = Json.Obj(raw["rawOutput"]);
        return Json.Obj(output?["FileContent"])
               ?? Json.Obj(output?["fileContent"])
               ?? Json.Obj(output?["file_content"]);
    }

    private static string? FirstPath(IReadOnlyList<GrokToolDiff> diffs, string? callPath, JsonObject? fileContent)
    {
        foreach (var diff in diffs)
        {
            if (diff.Path.Length > 0) return diff.Path;
        }
        if (callPath is { Length: > 0 }) return callPath;
        return Json.StrOf(fileContent, "absolute_path");
    }

    private static string? InputPath(JsonObject? input)
    {
        if (input is null) return null;
        foreach (var key in new[]
                 {
                     "path", "file_path", "filePath", "target_file", "target_directory", "directory", "dir", "uri",
                 })
        {
            if (Json.StrOf(input, key) is { Length: > 0 } value) return value;
        }
        return null;
    }

    private static int? InputInt(JsonObject? input, params string[] keys)
    {
        if (input is null) return null;
        foreach (var key in keys)
        {
            if (Json.IntOf(input, key) is int value && value > 0) return value;
        }
        return null;
    }

    private static GrokToolOperation OperationOf(string? name, string? kind)
    {
        var tool = (name ?? "").ToLowerInvariant();
        if (tool.Contains("search_replace") || tool.Contains("str_replace") ||
            tool.Contains("apply_patch") || tool.Contains("edit")) return GrokToolOperation.Edit;
        if (tool.Contains("write") || tool.Contains("create_file")) return GrokToolOperation.Write;
        if (tool.Contains("read")) return GrokToolOperation.Read;
        if (tool.Contains("list_dir") || tool.Contains("list_directory") || tool == "ls") return GrokToolOperation.List;
        if (tool.Contains("grep") || tool.Contains("search") || tool.Contains("glob")) return GrokToolOperation.Search;

        return (kind ?? "").ToLowerInvariant() switch
        {
            "read" => GrokToolOperation.Read,
            "edit" => GrokToolOperation.Edit,
            "write" => GrokToolOperation.Write,
            "search" or "fetch" => GrokToolOperation.Search,
            "list" => GrokToolOperation.List,
            _ => GrokToolOperation.Unknown,
        };
    }
}
