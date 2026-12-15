using System.Collections.Generic;
using System.IO;
using System.Linq;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// <see cref="SuperagentModelCatalog"/> 的解析口径（设计文档 §10.5）：
/// 内置覆盖项 / 非 Messages 后端跳过、双来源去重、baseURL 规范化、坏配置降级。
/// </summary>
public sealed class SuperagentModelCatalogTests
{
    private const string GrokToml = """
        [models]
        default = "myflickerbridge-claude-myflicker-gpt-6-sol"

        [model.builtin-override]
        api_key = "sk-builtin"

        [model.glm]
        model = "glm-5.3-flash"
        base_url = "http://127.0.0.1:8080/v1"
        api_backend = "chat_completions"
        api_key = "sk-chat"

        [model.myflickerbridge-claude-myflicker-gpt-6-sol]
        model = "CLAUDE-MYFLICKER-GPT_6_SOL"
        base_url = "http://127.0.0.1:17889/v1"
        name = "MyFlicker GPT-6-Sol"
        api_key = "sk-grok"
        api_backend = "messages"
        context_window = 262144
        max_completion_tokens = 128000

        [model.myflickerbridge-claude-myflicker-gpt-6-sol.extra_headers]
        x-api-key = "sk-grok"
        anthropic-version = "2023-06-01"
        """;

    private const string DshYaml = """
        llm-pi-ai:
          providers:
            myflickerbridge:
              displayName: 'MyFlicker Official Bridge'
              api: 'anthropic-messages'
              baseURL: 'HTTP://127.0.0.1:17889/v1/'
              apiKey: 'sk-dsh'
              models:
                - id: 'CLAUDE-MYFLICKER-GPT_6_SOL'
                  name: 'MyFlicker GPT-6-Sol'
                  contextWindow: 262144
                  reasoningEfforts:
                    low: 'low'
                    high: 'high'
                - id: 'CLAUDE_5'
                  name: 'MyFlicker Claude 5'
                  contextWindow: 200000
        """;

    [Fact]
    public void Grok_Builtin_Override_And_Chat_Completions_Are_Skipped()
    {
        var models = SuperagentModelCatalog.Parse(GrokToml, null, null, null, null, out var diagnostics);
        var model = Assert.Single(models);
        Assert.Equal("CLAUDE-MYFLICKER-GPT_6_SOL", model.ModelId);
        Assert.Equal("http://127.0.0.1:17889|CLAUDE-MYFLICKER-GPT_6_SOL", model.Key);
        Assert.Equal("http://127.0.0.1:17889/v1", model.BaseUrl);
        Assert.Equal(SuperagentModel.SourceGrok, model.Source);
        Assert.Equal(262144, model.ContextWindow);
        Assert.Equal(128000, model.MaxOutputTokens);
        Assert.Equal("sk-grok", model.ApiKey);
        Assert.Equal("2023-06-01", model.ExtraHeaders["anthropic-version"]);
        Assert.Equal(1, diagnostics.Skipped["grok-builtin-override"]);
        Assert.Equal(1, diagnostics.Skipped["grok-api-backend-not-messages"]);
        Assert.Equal(1, diagnostics.GrokEntries);
    }

    [Fact]
    public void Same_Model_From_Grok_And_Dsh_Is_Merged()
    {
        var models = SuperagentModelCatalog.Parse(GrokToml, DshYaml, null, null, null, out var diagnostics);
        Assert.Equal(2, models.Count);
        var merged = Assert.Single(models, m => m.ModelId == "CLAUDE-MYFLICKER-GPT_6_SOL");
        Assert.Equal(SuperagentModel.SourceMerged, merged.Source);
        Assert.Equal("http://127.0.0.1:17889/v1", merged.BaseUrl);
        Assert.Equal("sk-grok", merged.ApiKey);
        Assert.Equal(2, merged.ReasoningEfforts.Count);
        Assert.Equal("high", merged.ReasoningEfforts["high"]);
        Assert.Equal(1, diagnostics.DuplicateMerges);
        Assert.Equal(1, diagnostics.GrokEntries);
        Assert.Equal(2, diagnostics.DshEntries);
        // Grok 来源排在 dsh 前面。
        Assert.Equal("CLAUDE-MYFLICKER-GPT_6_SOL", models[0].ModelId);
    }

    [Fact]
    public void Grok_V1_Prefix_And_Dsh_Bare_Host_Are_The_Same_Endpoint()
    {
        const string grok = """
            [model.a]
            model = "CLAUDE_5"
            base_url = "http://127.0.0.1:17889/v1"
            api_backend = "messages"
            api_key = "sk-grok"
            """;
        const string dsh = """
            llm-pi-ai:
              providers:
                myflickerbridge:
                  api: 'anthropic-messages'
                  baseURL: 'http://127.0.0.1:17889'
                  apiKey: 'sk-dsh'
                  models:
                    - id: 'CLAUDE_5'
            """;

        var merged = Assert.Single(SuperagentModelCatalog.Parse(grok, dsh, null, null, null, out var diagnostics));
        Assert.Equal(SuperagentModel.SourceMerged, merged.Source);
        Assert.Equal("http://127.0.0.1:17889/v1", merged.BaseUrl);
        Assert.Equal(1, diagnostics.DuplicateMerges);
    }

    [Fact]
    public void BaseUrl_Trailing_Slash_Host_Case_And_Duplicate_V1_Are_Normalized()
    {
        const string toml = """
            [model.a]
            model = "CLAUDE_5"
            base_url = "http://127.0.0.1:17889/v1/"
            api_backend = "messages"
            api_key = "sk-a"

            [model.b]
            model = "CLAUDE_5"
            base_url = "HTTP://127.0.0.1:17889/v1/v1"
            api_backend = "messages"
            api_key = "sk-b"
            """;

        var model = Assert.Single(SuperagentModelCatalog.Parse(toml, null, null, null));
        Assert.Equal("http://127.0.0.1:17889/v1", model.BaseUrl);
        Assert.Equal("http://127.0.0.1:17889|CLAUDE_5", model.Key);
        Assert.Equal("sk-a", model.ApiKey);
    }

    [Fact]
    public void Env_Key_Array_Resolves_First_NonEmpty_Variable_And_Is_Not_Logged()
    {
        const string toml = """
            [model.byenv]
            model = "CLAUDE_5"
            base_url = "http://127.0.0.1:17889/v1"
            api_backend = "messages"
            env_key = ["COAX_MISSING_KEY", "COAX_TEST_KEY"]
            """;

        string? Env(string name) => name == "COAX_TEST_KEY" ? "sk-from-env" : null;
        var model = Assert.Single(SuperagentModelCatalog.Parse(toml, null, null, null, Env));
        Assert.Equal("sk-from-env", model.ApiKey);
        Assert.Equal("COAX_TEST_KEY", model.ApiKeyEnv);
        Assert.DoesNotContain("sk-from-env", model.ToString(), StringComparison.Ordinal);

        _ = SuperagentModelCatalog.Parse(toml, null, null, null, Env, out var diagnostics);
        Assert.DoesNotContain("sk-from-env", diagnostics.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Dsh_ApiKeyEnv_Falls_Back_To_Credentials_Refs()
    {
        const string yaml = """
            llm-pi-ai:
              providers:
                myflickerbridge:
                  api: 'anthropic-messages'
                  baseURL: 'http://127.0.0.1:17889'
                  apiKeyEnv: 'MYFLICKERBRIDGE_API_KEY'
                  models:
                    - id: 'CLAUDE_5'
            """;
        const string credentials = """
            version: 1
            refs:
              MYFLICKERBRIDGE_API_KEY: 'sk-from-refs'
            """;

        var model = Assert.Single(SuperagentModelCatalog.Parse(null, yaml, credentials, null));
        Assert.Equal("sk-from-refs", model.ApiKey);
        Assert.Equal("MYFLICKERBRIDGE_API_KEY", model.ApiKeyEnv);
        Assert.Equal("http://127.0.0.1:17889|CLAUDE_5", model.Key);
    }

    [Fact]
    public void Broken_Toml_And_Yaml_Degrade_To_Empty_List()
    {
        var models = SuperagentModelCatalog.Parse("[[[", "llm-pi-ai:\n  providers: [oops", "refs: [", null, null, out var diagnostics);
        Assert.Empty(models);
        Assert.Equal(SuperagentCatalogDiagnostics.Empty.Skipped.Count, diagnostics.Skipped.Count);
    }

    [Fact]
    public void Deep_Yaml_Stops_At_Depth_Limit_Instead_Of_Overflowing()
    {
        var builder = new System.Text.StringBuilder("llm-pi-ai:\n");
        for (var i = 0; i < 80; i++)
            builder.Append(new string(' ', 2 + i * 2)).Append("k").Append(i).Append(":\n");

        var models = SuperagentModelCatalog.Parse(null, builder.ToString(), null, null, null, out var diagnostics);
        Assert.Empty(models);
        Assert.Contains("dsh-yaml-depth-limit", diagnostics.Skipped.Keys);
    }

    [Fact]
    public void Unterminated_Toml_Value_Stops_At_Next_Table_Header()
    {
        const string toml = """
            [model.broken]
            model = "BROKEN"
            base_url = "http://127.0.0.1:17889/v1"
            api_backend = "messages"
            env_key = ["COAX_A",

            [model.ok]
            model = "CLAUDE_5"
            base_url = "http://127.0.0.1:17889/v1"
            api_backend = "messages"
            api_key = "sk-ok"
            """;

        var models = SuperagentModelCatalog.Parse(toml, null, null, null, null, out var diagnostics);
        Assert.Equal(2, models.Count);
        var ok = Assert.Single(models, m => m.ModelId == "CLAUDE_5");
        Assert.Equal("sk-ok", ok.ApiKey);
        var broken = Assert.Single(models, m => m.ModelId == "BROKEN");
        Assert.Null(broken.ApiKey);
        Assert.Equal(1, diagnostics.Skipped["grok-unterminated-value"]);
    }

    [Fact]
    public void Bak_File_Is_Used_When_Settings_Is_Missing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-superagent-catalog-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.yaml.001.bak"), """
                llm-pi-ai:
                  providers:
                    myflickerbridge:
                      api: 'anthropic-messages'
                      baseURL: 'http://127.0.0.1:17889'
                      apiKey: 'sk-bak'
                      models:
                        - id: 'CLAUDE_5'
                """);

            var model = Assert.Single(SuperagentModelCatalog.Parse(null, null, null, dir, null, out var diagnostics));
            Assert.Equal("CLAUDE_5", model.ModelId);
            Assert.Equal("sk-bak", model.ApiKey);
            Assert.EndsWith("settings.yaml.001.bak", diagnostics.DshSettingsFile, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 临时目录被占用 */ }
        }
    }
}
