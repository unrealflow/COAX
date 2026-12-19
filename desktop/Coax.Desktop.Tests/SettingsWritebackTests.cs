using System;
using System.IO;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// X-03：设置开关与终端外观写回的文件键名 / 取值保持不变；终端保存提示在写盘成功 / 失败与
/// 重新打开设置面板时按磁盘状态刷新。
/// </summary>
public sealed class SettingsWritebackTests : IDisposable
{
    private readonly string? _previousHome;
    private readonly string _home;

    public SettingsWritebackTests()
    {
        _previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        _home = Path.Combine(Path.GetTempPath(), "coax-settings-writeback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("CHATACP_HOME", _home);
    }

    public void Dispose()
    {
        SharedConfig.AgentsCacheEnabledForTest = true;
        Environment.SetEnvironmentVariable("CHATACP_HOME", _previousHome);
        TerminalSettings.Load();
        try { Directory.Delete(_home, true); } catch (Exception) { /* 测试清理 */ }
    }

    private JsonObject ReadJson(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(_home, name)))!.AsObject();

    [Fact]
    public void Agents_Keys_Written_By_Settings_Toggles_Keep_Names_And_Values()
    {
        // 既有无关字段应当原样保留（开关只写自己拥有的键）。
        var seed = SharedConfig.Load("agents.json");
        seed.Set(JsonValue.Create("dark"), "theme", "uiTheme");
        seed.Set(JsonValue.Create(3), "workers", "maxWorkers");
        Assert.True(seed.Save());

        var agents = SharedConfig.Load("agents.json");
        agents.Set(JsonValue.Create(true), "terminal", "snapshot");
        agents.Set(JsonValue.Create(true), "terminal", "history");
        agents.Set(JsonValue.Create(true), "computerUse", "enabled");
        agents.Set(JsonValue.Create("elicit"), "computerUse", "consent");
        agents.Set(JsonValue.Create(true), "workers", "primaryCreateLock");
        Assert.True(agents.Save());

        var disk = ReadJson("agents.json");
        Assert.True(disk["terminal"]!["snapshot"]!.GetValue<bool>());
        Assert.True(disk["terminal"]!["history"]!.GetValue<bool>());
        Assert.True(disk["computerUse"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("elicit", disk["computerUse"]!["consent"]!.GetValue<string>());
        Assert.True(disk["workers"]!["primaryCreateLock"]!.GetValue<bool>());
        Assert.Equal("dark", disk["theme"]!["uiTheme"]!.GetValue<string>());
        Assert.Equal(3, disk["workers"]!["maxWorkers"]!.GetValue<int>());

        // 开关命令本身必须以同一组 section / key 写回（源码钉住，防止 Toggle* 写错键名）。
        // 运行开关里的批准档位 / 写守卫 / 界面动效只作用于本次运行，不写盘。
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "desktop", "Coax.Desktop")))
            root = root.Parent;
        Assert.NotNull(root);
        string Source(string file) =>
            File.ReadAllText(Path.Combine(root!.FullName, "desktop", "Coax.Desktop", "ViewModels", file));
        var settings = Source("MainWindowViewModel.Settings.cs");
        var computerUse = Source("MainWindowViewModel.ComputerUse.cs");
        var overlays = Source("MainWindowViewModel.Overlays.cs");
        Assert.Contains("_agentsConfig.Set(JsonValue.Create(TerminalSnapshotEnabled), \"terminal\", \"snapshot\");", settings);
        Assert.Contains("_agentsConfig.Set(JsonValue.Create(ShellIntegrationEnabled), \"terminal\", \"history\");", settings);
        Assert.Contains("_autoContinueConfig.Set(JsonValue.Create(enabled), \"enabled\");", settings);
        Assert.Contains("_agentsConfig.Set(JsonValue.Create(ComputerUseEnabled), \"computerUse\", \"enabled\");", computerUse);
        Assert.Contains("_agentsConfig.Set(JsonValue.Create(ComputerUseConsent), \"computerUse\", \"consent\");", computerUse);
        Assert.Contains("_agentsConfig.Set(locked, \"workers\", \"primaryCreateLock\");", overlays);
    }

    [Fact]
    public void AutoContinue_Enabled_Key_Keeps_Name_And_Value()
    {
        var config = SharedConfig.Load("auto-continue.json");
        config.Set(JsonValue.Create(true), "enabled");
        Assert.True(config.Save());

        var disk = ReadJson("auto-continue.json");
        Assert.True(disk["enabled"]!.GetValue<bool>());

        var again = SharedConfig.Load("auto-continue.json");
        again.Set(JsonValue.Create(false), "enabled");
        Assert.True(again.Save());
        Assert.False(ReadJson("auto-continue.json")["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void Terminal_Appearance_Apply_Writes_Existing_Keys_And_Preserves_Unrelated_Keys()
    {
        var seed = SharedConfig.Load(TerminalSettings.FileName);
        seed.Set(JsonValue.Create(false), "terminal", "shellIntegration");
        seed.Set(JsonValue.Create("pwsh"), "terminal", "defaultProfile");
        seed.Set(JsonValue.Create("keep"), "unrelated", "marker");
        Assert.True(seed.Save());
        TerminalSettings.Load();

        var saved = TerminalSettings.Apply("Consolas", 14, 1.3, false, false, "pwsh",
            ignoreBracketedPasteMode: true, pasteWarning: false, bellDuration: 250,
            rightClickBehavior: "paste", cursorStyle: "bar", cursorBlink: false,
            ambiguousIsWide: true, unicodeVersion: 15, rescaleOverlappingGlyphs: true);
        Assert.True(saved);

        var disk = ReadJson(TerminalSettings.FileName);
        var terminal = disk["terminal"]!.AsObject();
        Assert.Equal("Consolas", terminal["fontFamily"]!.GetValue<string>());
        Assert.Equal(14, terminal["fontSize"]!.GetValue<double>());
        Assert.Equal(1.3, terminal["lineHeight"]!.GetValue<double>());
        Assert.False(terminal["minContrast"]!.GetValue<bool>());
        Assert.False(terminal["closeConfirm"]!.GetValue<bool>());
        Assert.Equal("pwsh", terminal["defaultProfile"]!.GetValue<string>());
        Assert.True(terminal["ignoreBracketedPasteMode"]!.GetValue<bool>());
        Assert.False(terminal["pasteWarning"]!.GetValue<bool>());
        Assert.Equal(250, terminal["bellDuration"]!.GetValue<double>());
        Assert.Equal("paste", terminal["rightClickBehavior"]!.GetValue<string>());
        Assert.Equal("bar", terminal["cursorStyle"]!.GetValue<string>());
        Assert.False(terminal["cursorBlink"]!.GetValue<bool>());
        Assert.True(terminal["ambiguousIsWide"]!.GetValue<bool>());
        Assert.Equal(15, terminal["unicodeVersion"]!.GetValue<int>());
        Assert.True(terminal["rescaleOverlappingGlyphs"]!.GetValue<bool>());
        // 终端外观写回不覆盖其它终端键与无关键。
        Assert.False(terminal["shellIntegration"]!.GetValue<bool>());
        Assert.Equal("keep", disk["unrelated"]!["marker"]!.GetValue<string>());
    }

    [Fact]
    public void Terminal_Dirty_Comparison_Matches_Disk_And_Tracks_Apply_Success_And_Failure()
    {
        TerminalSettings.Load();
        Assert.False(TerminalSettings.DiffersFromDisk(TerminalSettings.DefaultFontFamily, 0, 1.0,
            true, true, false, true, 120, "default", "auto", true));
        Assert.True(TerminalSettings.DiffersFromDisk(TerminalSettings.DefaultFontFamily, 16, 1.0,
            true, true, false, true, 120, "default", "auto", true));

        Assert.True(TerminalSettings.Apply("Consolas", 16, 1.0, true, true, "",
            false, true, 120, "default", "auto", true));
        Assert.False(TerminalSettings.DiffersFromDisk("Consolas", 16, 1.0, true, true, false, true, 120,
            "default", "auto", true));

        // 写盘失败（损坏文件不覆盖）：Apply 返回 false，当前值仍与磁盘不一致，保存提示保持未保存。
        File.WriteAllText(Path.Combine(_home, TerminalSettings.FileName), "{ not valid json");
        Assert.False(TerminalSettings.Apply("Consolas", 18, 1.0, true, true, "",
            false, true, 120, "default", "auto", true));
        Assert.True(TerminalSettings.DiffersFromDisk("Consolas", 18, 1.0, true, true, false, true, 120,
            "default", "auto", true));
    }
}
