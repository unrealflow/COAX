using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// grok 原生 <c>ask_user_question</c> 的 wire 映射（对齐 ChatACP <c>grokAskUser.ts</c>）：
/// 网关包裹 / 平铺两种参数形态 → 复用会话流里的提问卡片；卡片结果 → <c>AskUserQuestionExtResponse</c>。
/// grok 以「问题正文」作 answers 的键，选项按 label 回传；自由文本回 <c>["Other"]</c> + notes 标注。
/// </summary>
public static class GrokAskUserQuestions
{
    public const string Method = GrokProtocol.Vendor.AskUserQuestion;

    /// <summary>自由文本答案的哨兵 label（grok 侧 <c>AskUserQuestionExtResponse</c> 的口径）。</summary>
    public const string FreeformLabel = "Other";

    /// <summary>提问卡等待上限：与 ChatACP <c>ASK_TIMEOUT_MS</c> 一致（10 分钟）。</summary>
    public const int TimeoutSeconds = 600;

    public sealed record Option(string Label, string? Description, string? Preview);

    public sealed record Question(string Id, string Text, bool MultiSelect, IReadOnlyList<Option> Options);

    public sealed record Request(string? SessionId, string? ToolCallId, string Mode, IReadOnlyList<Question> Questions);

    /// <summary>卡片字段与 wire answers 的对照：name 是卡片字段名，AnswerKey 是 grok 的 answers 键（问题正文）。</summary>
    public sealed record FieldMeta(string Name, string AnswerKey, IReadOnlyList<string> Labels,
        IReadOnlyDictionary<string, string> Previews, bool Multi);

    /// <summary>解析参数：兼容网关包裹 <c>{method, params:{…}}</c> 与平铺 <c>{questions, mode, …}</c>。</summary>
    public static Request Parse(JsonObject parameters)
    {
        var inner = Json.Obj(parameters["params"]) ?? parameters;
        var questions = new List<Question>();
        if (inner["questions"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is not JsonObject q) continue;
                var options = new List<Option>();
                if (q["options"] is JsonArray optionArray)
                {
                    foreach (var optionNode in optionArray)
                    {
                        if (optionNode is not JsonObject o) continue;
                        var label = (Json.StrOf(o, "label") ?? Json.StrOf(o, "id") ?? "").Trim();
                        if (label.Length == 0) continue;
                        options.Add(new Option(label,
                            EmptyToNull(Json.StrOf(o, "description")),
                            EmptyToNull(Json.StrOf(o, "preview"))));
                    }
                }
                questions.Add(new Question(
                    Json.StrOf(q, "id") ?? "",
                    (Json.StrOf(q, "question") ?? Json.StrOf(q, "id") ?? "").Trim(),
                    Json.BoolOf(q, "multiSelect") ?? Json.BoolOf(q, "multi_select") ?? false,
                    options));
            }
        }

        return new Request(
            Json.StrOf(inner, "sessionId"),
            Json.StrOf(inner, "toolCallId") ?? Json.StrOf(inner, "tool_call_id"),
            string.Equals(Json.StrOf(inner, "mode"), "plan", StringComparison.Ordinal) ? "plan" : "default",
            questions);
    }

    /// <summary>
    /// 问题 → 提问卡请求（ACP elicitation 的 <c>requestedSchema</c> 形态，卡片渲染与 MCP ask_user 同一套）。
    /// 有选项的单题落平铺选项行；<c>multiSelect</c> 落 checkbox 组；无选项退化为纯文本字段。
    /// </summary>
    public static (JsonObject Elicitation, List<FieldMeta> Meta) BuildElicitation(Request request)
    {
        var properties = new JsonObject();
        var meta = new List<FieldMeta>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var answerKey = question.Text.Length > 0 ? question.Text : $"Q{i + 1}";
            // 卡片按字段名回传；字段名取问题正文（重复时加序号），answers 键保持原文。
            var name = answerKey;
            for (var n = 2; used.Contains(name); n++) name = $"{answerKey}#{n}";
            used.Add(name);

            var property = new JsonObject
            {
                ["type"] = question.MultiSelect ? "array" : "string",
                ["title"] = answerKey,
            };
            var labels = question.Options.Select(o => o.Label).ToList();
            if (labels.Count > 0)
            {
                var rows = new JsonArray();
                foreach (var option in question.Options)
                {
                    var row = new JsonObject { ["const"] = option.Label, ["title"] = option.Label };
                    if (option.Description is { Length: > 0 } description) row["description"] = description;
                    rows.Add((JsonNode)row);
                }
                if (question.MultiSelect)
                {
                    property["items"] = new JsonObject { ["type"] = "string", ["oneOf"] = rows };
                }
                else
                {
                    property["oneOf"] = rows;
                }
            }
            properties[name] = property;

            var previews = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var option in question.Options)
            {
                if (option.Preview is { Length: > 0 } preview) previews[option.Label] = preview;
            }
            meta.Add(new FieldMeta(name, answerKey, labels, previews, question.MultiSelect));
        }

        var message = request.Questions.Count switch
        {
            0 => "Additional input required",
            1 => meta[0].AnswerKey,
            var count => $"Answer the following {count} questions",
        };
        var elicitation = new JsonObject
        {
            ["message"] = message,
            ["mode"] = "form",
            ["requestedSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
            },
        };
        return (elicitation, meta);
    }

    /// <summary>
    /// 卡片结果 → grok 的 <c>AskUserQuestionExtResponse</c>：
    /// accepted（answers 按问题正文键、标签直传、自由文本 <c>Other</c> + notes、选项 preview 进 annotations）；
    /// plan 模式 Skip 回 <c>skip_interview</c> + 已选标签；其余回 <c>cancelled</c>。
    /// </summary>
    public static JsonObject BuildResponse(IReadOnlyList<FieldMeta> meta, string action, string mode,
        JsonObject? content)
    {
        if (!string.Equals(action, "accept", StringComparison.Ordinal))
        {
            if (string.Equals(action, "decline", StringComparison.Ordinal)
                && string.Equals(mode, "plan", StringComparison.Ordinal))
            {
                return new JsonObject
                {
                    ["outcome"] = "skip_interview",
                    ["partial_answers"] = PartialAnswers(meta, content),
                };
            }
            return new JsonObject { ["outcome"] = "cancelled" };
        }

        var answers = new JsonObject();
        var annotations = new JsonObject();
        foreach (var field in meta)
        {
            if (content?[field.Name] is not { } raw) continue;
            if (field.Multi)
            {
                var list = new JsonArray();
                foreach (var item in MultiValues(raw))
                {
                    if (item.Length > 0) list.Add((JsonNode?)JsonValue.Create(item));
                }
                if (list.Count > 0) answers[field.AnswerKey] = list;
                continue;
            }

            var text = raw is JsonValue value && value.TryGetValue<string>(out var s) ? s.Trim() : "";
            if (text.Length == 0) continue;
            if (field.Labels.Contains(text, StringComparer.Ordinal))
            {
                answers[field.AnswerKey] = new JsonArray(text);
                if (field.Previews.TryGetValue(text, out var preview))
                {
                    annotations[field.AnswerKey] = new JsonObject { ["preview"] = preview };
                }
                continue;
            }
            // 自由文本：grok 的规范形态是 label=Other + notes 标注。
            answers[field.AnswerKey] = new JsonArray(FreeformLabel);
            annotations[field.AnswerKey] = new JsonObject { ["notes"] = text };
        }

        // 空提交报取消：accepted + 空 answers 会被 grok 格式化成空的冒号回答。
        if (answers.Count == 0) return new JsonObject { ["outcome"] = "cancelled" };

        var response = new JsonObject { ["outcome"] = "accepted", ["answers"] = answers };
        if (annotations.Count > 0) response["annotations"] = annotations;
        return response;
    }

    /// <summary>plan 模式的 partial_answers 只带已选标签（grok 在这些路径丢弃 notes）。</summary>
    private static JsonObject PartialAnswers(IReadOnlyList<FieldMeta> meta, JsonObject? content)
    {
        var partial = new JsonObject();
        foreach (var field in meta)
        {
            if (field.Multi) continue;
            if (content?[field.Name] is not JsonValue value || !value.TryGetValue<string>(out var text)) continue;
            text = text.Trim();
            if (text.Length > 0 && field.Labels.Contains(text, StringComparer.Ordinal)) partial[field.AnswerKey] = text;
        }
        return partial;
    }

    private static IEnumerable<string> MultiValues(JsonNode raw)
    {
        if (raw is JsonArray array)
        {
            foreach (var item in array)
            {
                yield return (item is JsonValue v && v.TryGetValue<string>(out var s) ? s : item?.ToString() ?? "").Trim();
            }
            yield break;
        }
        if (raw is JsonValue single && single.TryGetValue<string>(out var text)) yield return text.Trim();
    }

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
