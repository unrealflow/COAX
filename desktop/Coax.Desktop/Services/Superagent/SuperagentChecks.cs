using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Coax.Desktop.Services.Todo;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// <c>create_todo</c> 的 <c>checksJson</c> 解析（命令面 §1.2）：只接受 JSON 数组，
/// 元素与 <see cref="TodoCheck"/> 同形；不接受 TODO 页的文本 DSL。
/// </summary>
public static class SuperagentChecks
{
    /// <summary>解析失败时 <paramref name="error"/> 带可回填模型的原因；空串 / null 视为无验收项。</summary>
    public static bool TryParse(string? json, out List<TodoCheck> checks, out string? error)
    {
        checks = [];
        error = null;
        if (string.IsNullOrWhiteSpace(json)) return true;

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            error = "checksJson 不是合法 JSON：" + ex.Message;
            return false;
        }
        if (node is not JsonArray array)
        {
            error = "checksJson 必须是 JSON 数组";
            return false;
        }

        foreach (var element in array)
        {
            if (element is not JsonObject obj)
            {
                error = "checks 元素必须是对象";
                return false;
            }
            var kind = Str(obj, "kind")?.ToLowerInvariant();
            switch (kind)
            {
                case "command":
                {
                    var command = Str(obj, "command")?.Trim();
                    if (string.IsNullOrEmpty(command))
                    {
                        error = "command 检查项缺少 command";
                        return false;
                    }
                    if (obj["expectExit"] is JsonValue number && !number.TryGetValue<int>(out _))
                    {
                        error = "command 检查项的 expectExit 必须是整数";
                        return false;
                    }
                    checks.Add(new TodoCheck
                    {
                        Kind = TodoCheckKind.Command,
                        Command = command,
                        ExpectExit = obj["expectExit"] is JsonValue value && value.TryGetValue<int>(out var code) ? code : 0,
                    });
                    break;
                }
                case "filecontains":
                {
                    var path = Str(obj, "path")?.Trim();
                    var pattern = Str(obj, "pattern")?.Trim();
                    if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(pattern))
                    {
                        error = "fileContains 检查项的 path 与 pattern 都要填";
                        return false;
                    }
                    var expect = Str(obj, "expect")?.Trim().ToLowerInvariant();
                    TodoExpectation expectation;
                    switch (expect)
                    {
                        case null:
                        case "":
                        case "present": expectation = TodoExpectation.Present; break;
                        case "absent": expectation = TodoExpectation.Absent; break;
                        default:
                            error = "fileContains 检查项的 expect 只能是 present 或 absent";
                            return false;
                    }
                    checks.Add(new TodoCheck
                    {
                        Kind = TodoCheckKind.FileContains,
                        Path = path,
                        Pattern = pattern,
                        Expect = expectation,
                    });
                    break;
                }
                default:
                    error = "checks 元素的 kind 只能是 command 或 fileContains";
                    return false;
            }
        }
        return true;
    }

    private static string? Str(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
