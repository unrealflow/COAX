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

    private static bool Contains(byte[] haystack, byte[] needle)
    {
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
