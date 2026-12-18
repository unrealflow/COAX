using System.Text;
using System.Threading;

namespace Coax.Desktop.Services;

/// <summary>
/// 共享配置文件的原子替换：先写同目录的临时文件，再一次性换名覆盖目标。
/// 进程中断最多留下临时文件，目标文件保持上一份完整内容；不会出现半截 JSON。
/// </summary>
public static class AtomicFile
{
    // Windows 上 File.Move(overwrite: true) 遇到目标被其他读句柄占用时会抛
    // UnauthorizedAccessException / IOException（轮询读 session.json 等短窗口常见）；
    // 有界退避重试覆盖这些短窗口，最终仍失败再抛出。
    private static readonly int[] MoveRetryDelaysMs = [10, 20, 30, 50, 80, 80, 80];

    public static void WriteAllText(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("n")[..8];
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new UTF8Encoding(false).GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            // 同卷 rename 是原子的：目标存在时带覆盖标记，不存在时直接换名。
            MoveWithRetry(temp, path);
            // 回归注入：换名成功后执行一次，模拟非协作写入者把文件覆盖成无 rev / 空内容。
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

    /// <summary>
    /// 跨进程写锁：独占打开 <c>path + ".lock"</c>（<see cref="FileShare.None"/>）。
    /// 拿到锁的进程独占「读盘 → 合并 → 原子替换」这一段，另一个进程的写入会等它结束。
    /// 等待超时抛 <see cref="TimeoutException"/>：调用方必须放弃本次写入并报告，
    /// 不允许退化成无锁写盘，否则两个进程的读合并会互相覆盖。
    /// </summary>
    public static IDisposable Acquire(string path, TimeSpan timeout)
    {
        var lockPath = path + ".lock";
        var dir = Path.GetDirectoryName(lockPath);
        try
        {
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            throw new IOException($"无法准备写锁目录：{lockPath}", ex);
        }

        var deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
        while (true)
        {
            try
            {
                var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.None);
                return new LockScope(stream);
            }
            catch (IOException)
            {
                // 另一个进程持有锁：等一下再试。
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new TimeoutException($"没有权限获取写锁：{lockPath}", ex);
            }
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException($"写锁等待超时：{lockPath}");
            Thread.Sleep(15);
        }
    }

    private sealed class LockScope(FileStream stream) : IDisposable
    {
        public void Dispose()
        {
            try { stream.Dispose(); } catch (Exception) { /* 已释放 */ }
        }
    }

    /// <summary>定向回归注入：原子替换成功后执行一次（模拟非协作写入者在换名后覆盖）。</summary>
    internal static Action<string>? AfterWriteForTest;

    /// <summary>回归注入：每次 <c>File.Move</c> 尝试前调用，参数为尝试序号（从 0 开始）。</summary>
    internal static Action<int>? BeforeMoveAttemptForTest;

    /// <summary>
    /// 把无法解析的文件移到隔离名（保留原始字节），返回隔离后的路径。
    /// 损坏文件不再被「按空表处理 + 后续写入覆盖」抹掉。
    /// </summary>
    public static string? TryQuarantine(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var target = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + "-" +
                         Guid.NewGuid().ToString("n")[..8];
            File.Move(path, target, overwrite: false);
            return target;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
