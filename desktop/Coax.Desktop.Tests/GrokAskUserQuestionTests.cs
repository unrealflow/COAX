using System;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// grok 原生 <c>ask_user_question</c> 的 wire 映射（对齐 ChatACP grokAskUser.ts）：
/// 两种参数形态、问题 → 卡片字段、卡片结果 → AskUserQuestionExtResponse。
/// </summary>
public sealed class GrokAskUserQuestionTests
{
    private static JsonObject Wrapped() => new()
    {
        ["method"] = "x.ai/ask_user_question",
        ["params"] = new JsonObject
        {
            ["sessionId"] = "s1",
            ["toolCallId"] = "tc-ask-1",
            ["mode"] = "plan",
            ["questions"] = new JsonArray(
                new JsonObject
                {
                    ["question"] = "Which scope?",
                    ["multiSelect"] = false,
                    ["options"] = new JsonArray(
                        new JsonObject { ["label"] = "UI", ["description"] = "render only", ["preview"] = "p-ui" },
                        new JsonObject { ["label"] = "Core" }),
                },
                new JsonObject
                {
                    ["question"] = "Which files?",
                    ["multiSelect"] = true,
                    ["options"] = new JsonArray(
                        new JsonObject { ["label"] = "a.txt" },
                        new JsonObject { ["label"] = "b.txt" }),
                }),
        },
    };

    [Fact]
    public void Parse_Accepts_Gateway_Wrapped_And_Flat_Forms()
    {
        var wrapped = GrokAskUserQuestions.Parse(Wrapped());
        Assert.Equal("s1", wrapped.SessionId);
        Assert.Equal("tc-ask-1", wrapped.ToolCallId);
        Assert.Equal("plan", wrapped.Mode);
        Assert.Equal(2, wrapped.Questions.Count);
        Assert.True(wrapped.Questions[1].MultiSelect);

        var flatParameters = (JsonObject)Wrapped()["params"]!.DeepClone();
        flatParameters.Remove("mode");
        var flat = GrokAskUserQuestions.Parse(flatParameters);
        Assert.Equal(2, flat.Questions.Count);
        Assert.Equal("Which scope?", flat.Questions[0].Text);
        Assert.Equal("default", flat.Mode);
        Assert.Equal("p-ui", flat.Questions[0].Options[0].Preview);
    }

    [Fact]
    public void BuildElicitation_Maps_Single_Multi_And_Previews()
    {
        var (elicitation, meta) = GrokAskUserQuestions.BuildElicitation(GrokAskUserQuestions.Parse(Wrapped()));

        Assert.Equal("Answer the following 2 questions", Json.StrOf(elicitation, "message"));
        Assert.Equal("form", Json.StrOf(elicitation, "mode"));
        var props = Json.Obj(Json.Obj(elicitation["requestedSchema"])!["properties"])!;
        Assert.Equal(2, props.Count);

        var single = Json.Obj(props["Which scope?"])!;
        Assert.Equal("string", Json.StrOf(single, "type"));
        var rows = (JsonArray)single["oneOf"]!;
        Assert.Equal(2, rows.Count);
        Assert.Equal("render only", Json.StrOf(Json.Obj(rows[0])!, "description"));

        var multi = Json.Obj(props["Which files?"])!;
        Assert.Equal("array", Json.StrOf(multi, "type"));
        Assert.Equal(2, ((JsonArray)Json.Obj(multi["items"])!["oneOf"]!).Count);

        Assert.Equal("Which scope?", meta[0].AnswerKey);
        Assert.Equal("p-ui", meta[0].Previews["UI"]);
        Assert.True(meta[1].Multi);
    }

    [Fact]
    public void Duplicate_Question_Text_Keeps_One_Answer_Key_Per_Field()
    {
        var request = new GrokAskUserQuestions.Request(null, null, "default",
        [
            new GrokAskUserQuestions.Question("", "Same?", false, []),
            new GrokAskUserQuestions.Question("", "Same?", false, []),
        ]);
        var (elicitation, meta) = GrokAskUserQuestions.BuildElicitation(request);
        var props = Json.Obj(Json.Obj(elicitation["requestedSchema"])!["properties"])!;
        Assert.Equal(2, props.Count);
        Assert.Contains("Same?#2", props.Select(kv => kv.Key));
        Assert.Equal("Same?", meta[1].AnswerKey);
    }

    [Fact]
    public void Accept_Maps_Labels_Previews_And_Multi_Selection()
    {
        var (_, meta) = GrokAskUserQuestions.BuildElicitation(GrokAskUserQuestions.Parse(Wrapped()));
        var content = new JsonObject
        {
            ["Which scope?"] = "UI",
            ["Which files?"] = new JsonArray("a.txt", "b.txt"),
        };

        var response = GrokAskUserQuestions.BuildResponse(meta, "accept", "plan", content);

        Assert.Equal("accepted", Json.StrOf(response, "outcome"));
        var answers = Json.Obj(response["answers"])!;
        Assert.Equal("UI", Json.Str(answers["Which scope?"]![0]));
        Assert.Equal(2, ((JsonArray)answers["Which files?"]!).Count);
        var annotations = Json.Obj(response["annotations"])!;
        Assert.Equal("p-ui", Json.StrOf(Json.Obj(annotations["Which scope?"])!, "preview"));
    }

    [Fact]
    public void Accept_Maps_Freeform_Text_To_Other_Plus_Notes()
    {
        var (_, meta) = GrokAskUserQuestions.BuildElicitation(GrokAskUserQuestions.Parse(Wrapped()));
        var content = new JsonObject { ["Which scope?"] = "只有界面" };

        var response = GrokAskUserQuestions.BuildResponse(meta, "accept", "default", content);

        var answers = Json.Obj(response["answers"])!;
        Assert.Equal("Other", Json.Str(answers["Which scope?"]![0]));
        var note = Json.Obj(Json.Obj(response["annotations"])!["Which scope?"])!;
        Assert.Equal("只有界面", Json.StrOf(note, "notes"));
    }

    [Fact]
    public void Blank_Accept_Reports_Cancelled()
    {
        var (_, meta) = GrokAskUserQuestions.BuildElicitation(GrokAskUserQuestions.Parse(Wrapped()));
        var response = GrokAskUserQuestions.BuildResponse(meta, "accept", "default", new JsonObject());
        Assert.Equal("cancelled", Json.StrOf(response, "outcome"));
    }

    [Fact]
    public void Decline_In_Plan_Mode_Skips_Interview_With_Partial_Answers()
    {
        var (_, meta) = GrokAskUserQuestions.BuildElicitation(GrokAskUserQuestions.Parse(Wrapped()));
        var response = GrokAskUserQuestions.BuildResponse(meta, "decline", "plan",
            new JsonObject { ["Which scope?"] = "Core" });

        Assert.Equal("skip_interview", Json.StrOf(response, "outcome"));
        Assert.Equal("Core", Json.StrOf(Json.Obj(response["partial_answers"])!, "Which scope?"));
    }

    [Fact]
    public void Decline_Or_Cancel_In_Default_Mode_Is_Cancelled()
    {
        var (_, meta) = GrokAskUserQuestions.BuildElicitation(GrokAskUserQuestions.Parse(Wrapped()));
        Assert.Equal("cancelled", Json.StrOf(
            GrokAskUserQuestions.BuildResponse(meta, "decline", "default", null), "outcome"));
        Assert.Equal("cancelled", Json.StrOf(
            GrokAskUserQuestions.BuildResponse(meta, "cancel", "plan", null), "outcome"));
    }
}
