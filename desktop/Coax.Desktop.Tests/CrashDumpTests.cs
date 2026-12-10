using System.Diagnostics;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class CrashDumpTests
{
    [Theory]
    [InlineData("Authorization: Bearer abcdef1234567890", "abcdef1234567890")]
    [InlineData("token=super-secret-value", "super-secret-value")]
    [InlineData("password: hunter2", "hunter2")]
    public void RedactRemovesCredentialValues(string input, string secret)
    {
        var redacted = CrashDump.Redact(input);
        Assert.DoesNotContain(secret, redacted);
        Assert.Contains("***", redacted);
    }

    [Fact]
    public void KeepsHarmlessText()
    {
        Assert.Equal("cron 到点：daily-summary", CrashDump.Redact("cron 到点：daily-summary"));
    }

    [Fact]
    public void WritesReadableDumpWithoutSecrets()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-crash-test-" + Guid.NewGuid().ToString("n"));
        var previous = Environment.GetEnvironmentVariable("COAX_CRASH_DIR");
        Environment.SetEnvironmentVariable("COAX_CRASH_DIR", dir);
        try
        {
            // 唯一凭据：JSON 侧车与 .dmp 二进制都不得出现。
            var secret = "unit-test-secret-" + Guid.NewGuid().ToString("n");
            CrashDump.Note("token=" + secret + " note");
            var path = CrashDump.Write(new InvalidOperationException("boom token=" + secret),
                "unit-test");
            Assert.True(File.Exists(path));
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.Equal(typeof(InvalidOperationException).FullName, json["exceptionType"]!.GetValue<string>());
            Assert.DoesNotContain(secret, File.ReadAllText(path));

            // A5：Windows 上必须真的生成可打开的最小 dump，并且二进制里不含凭据。
            if (OperatingSystem.IsWindows())
            {
                var dumpPath = json["minidump"]?.GetValue<string>();
                Assert.False(string.IsNullOrEmpty(dumpPath), "minidump must be produced on Windows");
                Assert.True(File.Exists(dumpPath));
                Assert.True(json["minidumpScrubbed"]?.GetValue<bool>() ?? false,
                    "minidump must be scrubbed before landing");

                var bytes = File.ReadAllBytes(dumpPath!);
                using var stream = File.OpenRead(dumpPath!);
                var header = new byte[4];
                Assert.Equal(4, stream.Read(header, 0, 4));
                Assert.Equal("MDMP", System.Text.Encoding.ASCII.GetString(header));
                Assert.False(Contains(bytes, System.Text.Encoding.UTF8.GetBytes(secret)),
                    "dump must not contain the credential as UTF-8");
                Assert.False(Contains(bytes, System.Text.Encoding.Unicode.GetBytes(secret)),
                    "dump must not contain the credential as UTF-16LE");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("COAX_CRASH_DIR", previous);
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    /// <summary>
    /// A5：用调试器实际打开受控转储。文件头 / 凭据检查不能证明「可打开」，
    /// 这里调用本机 cdb（Windows Kits 调试器；<c>COAX_CDB</c> 可覆盖），
    /// 断言它识别出 dump 并读出模块列表。无调试器的机器（如 CI）直接跳过。
    /// </summary>
    [Fact]
    public void MinidumpOpensInDebugger()
    {
        var cdb = FindCdb();
        if (cdb is null) return;

        var dir = Path.Combine(Path.GetTempPath(), "coax-crash-cdb-" + Guid.NewGuid().ToString("n"));
        var previous = Environment.GetEnvironmentVariable("COAX_CRASH_DIR");
        Environment.SetEnvironmentVariable("COAX_CRASH_DIR", dir);
        try
        {
            var json = CrashDump.Write(new InvalidOperationException("cdb-open"), "unit-test");
            var dump = Path.ChangeExtension(json, ".dmp");
            Assert.True(File.Exists(dump), "minidump must exist before opening it");

            var start = new ProcessStartInfo(cdb)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-z", dump!, "-c", "!lmi;q" })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(120_000), "cdb did not exit");
            var output = stdout + stderr;
            Console.WriteLine($"[A5] cdb opened dump bytes={new FileInfo(dump!).Length} " +
                              $"exit={process.ExitCode} debuggerBanner={output.Contains("Windows Debugger", StringComparison.OrdinalIgnoreCase)}");
            Assert.Contains("Windows Debugger", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Loading Dump File", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Module", output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COAX_CRASH_DIR", previous);
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    private static string? FindCdb()
    {
        var overridePath = Environment.GetEnvironmentVariable("COAX_CDB");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(overridePath)) candidates.Add(overridePath);
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     @"C:\Program Files (x86)", @"C:\Program Files",
                 })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            candidates.Add(Path.Combine(root, "Windows Kits", "10", "Debuggers", "x64", "cdb.exe"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    private static bool Contains(byte[] haystack, byte[] needle)    {
        var limit = haystack.Length - needle.Length;
        for (var i = 0; i <= limit; i++)
        {
            var hit = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { hit = false; break; }
            }
            if (hit) return true;
        }
        return false;
    }
}
