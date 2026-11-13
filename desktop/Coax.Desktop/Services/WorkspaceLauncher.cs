using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// 工作区（Coax 的启动目录 <c>--cwd</c>）的最近列表与新窗口启动。
/// 清单落在 <c>~/.chatacp/coax-workspaces.json</c>，与主题包 / agents 同目录；
/// 取证运行由 <c>CHATACP_HOME</c> 重定向，不会污染用户配置。
/// </summary>
public static class WorkspaceLauncher
{
    private const int MaxRecent = 8;

    public static string StorePath => Path.Combine(ThemePackService.ChatAcpHome, "coax-workspaces.json");

    public static IReadOnlyList<string> Recent()
    {
        try
        {
            if (!File.Exists(StorePath)) return [];
            if (JsonNode.Parse(File.ReadAllText(StorePath)) is not JsonObject root) return [];
            if (root["recent"] is not JsonArray list) return [];
            return list
                .Select(node => node is JsonValue value && value.TryGetValue<string>(out var path) ? path : null)
                .OfType<string>()
                .Select(Normalize)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxRecent)
                .ToArray();
        }
        catch
        {
            // 坏清单只影响「最近工作区」，不能拖垮启动。
            return [];
        }
    }

    /// <summary>把目录放到最近列表首位；不存在或不是目录的路径会被忽略。</summary>
    public static void Remember(string? directory)
    {
        var full = Normalize(directory);
        if (full is null) return;
        var list = new List<string> { full };
        list.AddRange(Recent().Where(path => !string.Equals(path, full, StringComparison.OrdinalIgnoreCase)));
        try
        {
            var parent = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            var root = new JsonObject
            {
                ["recent"] = new JsonArray(list.Take(MaxRecent)
                    .Select(path => (JsonNode?)JsonValue.Create(path))
                    .ToArray()),
            };
            File.WriteAllText(StorePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 配置目录不可写时仍可打开工作区，只是不记历史。
        }
    }

    /// <summary>规范化成存在的绝对目录；空串、坏路径、文件都返回 null。</summary>
    public static string? Normalize(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        try
        {
            var full = Path.GetFullPath(directory);
            // TrimEndingDirectorySeparator 保留盘符根（D:\），普通目录去掉末尾分隔符。
            return Directory.Exists(full) ? Path.TrimEndingDirectorySeparator(full) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 在新窗口打开工作区：复用当前安装位置与 agent 配置，只换 <c>--cwd</c>。
    /// 当前实例若是 <c>--mock</c> 起的，新窗口也带 <c>--mock</c>，开发期不会误连真实 agent。
    /// </summary>
    public static bool TryOpenNewWindow(string directory, out string? error)
    {
        error = null;
        var full = Normalize(directory);
        if (full is null)
        {
            error = "目录不存在：" + directory;
            return false;
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            error = "取不到当前进程路径";
            return false;
        }

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = full,
                UseShellExecute = false,
            };

            // 开发期可能以 `dotnet Coax.Desktop.dll` 启动：先补回入口程序集再传参数。
            if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location;
                if (string.IsNullOrEmpty(entry))
                {
                    error = "取不到入口程序集";
                    return false;
                }
                start.ArgumentList.Add(entry);
            }

            start.ArgumentList.Add("--cwd");
            start.ArgumentList.Add(full);
            if (Program.UseMockAgent) start.ArgumentList.Add("--mock");
            if (Program.AgentPath is { Length: > 0 } agentPath)
            {
                start.ArgumentList.Add("--agent-path");
                start.ArgumentList.Add(agentPath);
            }
            if (Program.AgentId is { Length: > 0 } agentId)
            {
                start.ArgumentList.Add("--agent");
                start.ArgumentList.Add(agentId);
            }

            Process.Start(start);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>菜单里显示的工作区名：末级目录名；盘符根目录（如 <c>D:\</c>）保留完整路径。</summary>
    public static string DisplayName(string path)
    {
        var name = Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? path : name;
    }
}
