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
            CrashDump.Note("token=abc123 note");
            var path = CrashDump.Write(new InvalidOperationException("boom token=abc123"),
                "unit-test");
            Assert.True(File.Exists(path));
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.Equal(typeof(InvalidOperationException).FullName, json["exceptionType"]!.GetValue<string>());
            Assert.DoesNotContain("abc123", File.ReadAllText(path));
            // A5: when dbghelp produced a dump, it must carry the MDMP header.
            if (json["minidump"]?.GetValue<string>() is { Length: > 0 } dumpPath)
            {
                Assert.True(File.Exists(dumpPath));
                var header = new byte[4];
                using var stream = File.OpenRead(dumpPath);
                Assert.Equal(4, stream.Read(header, 0, 4));
                Assert.Equal("MDMP", System.Text.Encoding.ASCII.GetString(header));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("COAX_CRASH_DIR", previous);
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }
}
