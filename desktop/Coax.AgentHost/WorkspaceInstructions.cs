using System.Text;

namespace Coax.AgentHost;

internal static class WorkspaceInstructions
{
    private const int MaxChars = 16 * 1024;

    private static readonly string[] CoreCandidates =
    [
        "AGENTS.md",
        "CLAUDE.md",
        Path.Combine(".claude", "CLAUDE.md"),
        Path.Combine(".github", "copilot-instructions.md"),
    ];

    internal static string Load(string? workingDirectory, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory)) return "";
        var sections = new List<string>();
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = Path.GetFullPath(workingDirectory);
        var chain = new Stack<string>();
        while (!string.IsNullOrWhiteSpace(current))
        {
            chain.Push(current);
            var parent = Directory.GetParent(current);
            if (parent is null) break;
            current = parent.FullName;
        }
        while (chain.Count > 0)
        {
            var directory = chain.Pop();
            if (!seenDirectories.Add(directory)) continue;
            if (CoreCandidates.Any(candidate => File.Exists(Path.Combine(directory, candidate)))) continue;
            var path = Path.Combine(directory, "agent.md");
            if (!File.Exists(path)) continue;
            var content = Read(path, log);
            if (content.Length == 0) continue;
            sections.Add("File: " + path + Environment.NewLine + content);
        }
        return string.Join(Environment.NewLine + Environment.NewLine, sections);
    }

    private static string Read(string path, Action<string>? log)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[MaxChars + 1];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = reader.Read(buffer, read, buffer.Length - read);
                if (count <= 0) break;
                read += count;
            }
            var text = new string(buffer, 0, read).Trim();
            if (read <= MaxChars) return text;
            return text[..MaxChars].TrimEnd() + "\n\n…（agent.md 已截断：超过 " + MaxChars + " 字符）";
        }
        catch (Exception ex)
        {
            log?.Invoke("工作区 agent.md 读取失败（继续）：" + path + "：" + ex.Message);
            return "";
        }
    }
}
