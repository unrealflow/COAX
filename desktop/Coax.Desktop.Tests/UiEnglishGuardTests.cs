using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 界面文案守卫：COAX 自身界面 chrome（标签 / 按钮 / 菜单 / 工具提示 / 占位符 / 空态 / 状态行）
/// 只用英文；发给 agent 的提示词、会话流正文、写盘日志不在此守卫范围。
/// XAML 覆盖全部界面文案来源；纯展示型 C# 文案文件单独列出。
/// </summary>
public sealed class UiEnglishGuardTests
{
    private static readonly Regex Cjk = new("[\\u3400-\\u4dbf\\u4e00-\\u9fff\\uf900-\\ufaff]", RegexOptions.Compiled);

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void Xaml_Visible_Text_Is_English_Only()
    {
        var appRoot = Path.Combine(Root(), "desktop", "Coax.Desktop");
        var problems = new List<string>();
        foreach (var file in Directory.EnumerateFiles(appRoot, "*.axaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                continue;
            var body = Regex.Replace(File.ReadAllText(file), "<!--.*?-->", "", RegexOptions.Singleline);
            var lines = body.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (!Cjk.IsMatch(lines[i])) continue;
                problems.Add($"{Path.GetRelativePath(appRoot, file)}:{i + 1}: {lines[i].Trim()}");
            }
        }

        Assert.True(problems.Count == 0, "界面 XAML 含中文：\n" + string.Join("\n", problems.Take(40)));
    }

    [Fact]
    public void Display_Text_Sources_Are_English_Only()
    {
        string[] files =
        [
            Path.Combine("Services", "SettingsText.cs"),
            Path.Combine("Services", "ShortcutTable.cs"),
            Path.Combine("ViewModels", "ShortcutCatalog.cs"),
        ];
        var appRoot = Path.Combine(Root(), "desktop", "Coax.Desktop");
        var problems = new List<string>();
        foreach (var rel in files)
        {
            var path = Path.Combine(appRoot, rel);
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
                if (!Cjk.IsMatch(lines[i])) continue;
                problems.Add($"{rel}:{i + 1}: {lines[i].Trim()}");
            }
        }

        Assert.True(problems.Count == 0, "展示文案含中文：\n" + string.Join("\n", problems.Take(40)));
    }
}
