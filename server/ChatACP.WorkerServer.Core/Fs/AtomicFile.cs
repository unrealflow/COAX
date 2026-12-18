using System.Text;

namespace ChatACP.WorkerServer.Core.Fs;

/// <summary>
/// Core 侧共享原子写（B1-4 / P-03）：同目录 GUID 临时文件 → Flush(true) → 有界退避换名。
/// 与桌面端 <c>Coax.Desktop.Services.AtomicFile</c> 语义一致（该实现在桌面程序集，Core 不能反向引用，
/// 因此按同一口径保留一份；桌面侧测试钩子只存在于桌面实现）。
/// </summary>
public static class AtomicFile
{
    private static readonly int[] MoveRetryDelaysMs = [10, 20, 30, 50, 80, 80, 80];

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("n")[..8];
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            MoveWithRetry(temp, path);
            var hook = AfterWriteForTest;
            AfterWriteForTest = null;
            hook?.Invoke(path);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { /* 清理失败不掩盖原错误 */ }
            throw;
        }
    }

    public static void WriteAllText(string path, string content) =>
        WriteAllBytes(path, new UTF8Encoding(false).GetBytes(content));

    private static void MoveWithRetry(string temp, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            BeforeMoveAttemptForTest?.Invoke(attempt);
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                                       attempt < MoveRetryDelaysMs.Length)
            {
                Thread.Sleep(MoveRetryDelaysMs[attempt]);
            }
        }
    }

    /// <summary>回归注入：每次换名尝试前调用，参数为尝试序号（从 0 开始）。</summary>
    internal static Action<int>? BeforeMoveAttemptForTest;

    /// <summary>回归注入：原子替换成功后执行一次。</summary>
    internal static Action<string>? AfterWriteForTest;
}
