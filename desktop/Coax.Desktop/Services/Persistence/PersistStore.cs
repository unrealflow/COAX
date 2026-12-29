using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Persistence;

/// <summary>持久化文件读取三态（B1-4）。</summary>
public enum PersistLoadStatus
{
    Missing,
    Ok,
    Corrupt,
}

public sealed record PersistLoad<T>(PersistLoadStatus Status, T Value, string? QuarantinedPath);

/// <summary>
/// 统一持久化引擎（B1-4 / P-02）：跨进程锁 + 锁内重读 + rev 校验与重试 + 原子写 + 损坏隔离。
/// 所有存储共用同一份规则，避免各自保留固定 <c>.tmp</c>、静默 catch 或损坏后覆盖。
/// </summary>
public static class PersistStore
{
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(2);

    /// <summary>读取文件；缺失返回默认实例，解析失败隔离损坏文件并返回默认实例（记录日志）。</summary>
    public static PersistLoad<T> Load<T>(string path, Func<string, T> parse, Func<T> createDefault,
        Action<string>? log = null)
    {
        if (!File.Exists(path))
            return new PersistLoad<T>(PersistLoadStatus.Missing, createDefault(), null);
        string text;
        try
        {
            text = File.ReadAllText(path, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            log?.Invoke($"[persist] 读取失败 {path}：{ex.Message}");
            return new PersistLoad<T>(PersistLoadStatus.Corrupt, createDefault(), null);
        }
        try
        {
            return new PersistLoad<T>(PersistLoadStatus.Ok, parse(text), null);
        }
        catch (Exception ex)
        {
            var quarantined = AtomicFile.TryQuarantine(path);
            log?.Invoke(quarantined is null
                ? $"[persist] 文件损坏且隔离失败 {path}：{ex.Message}"
                : $"[persist] 文件损坏已隔离 {path} → {quarantined}：{ex.Message}");
            return new PersistLoad<T>(PersistLoadStatus.Corrupt, createDefault(), quarantined);
        }
    }

    /// <summary>
    /// 锁内读改写：取写锁 → 重读磁盘（损坏先隔离再按默认实例重建）→ 变更 → rev+1 原子写回 →
    /// 回读校验 rev；若写前发现磁盘 rev 已被外部改写（非协作写入者）则重试最多 <paramref name="maxAttempts"/> 次。
    /// 写盘异常向上抛出，目标文件保持上一份完整内容。
    /// <para><paramref name="lockTimeout"/> 默认 <see cref="DefaultLockTimeout"/>（2 s）；
    /// 并发写者上百个时排队会超过它，调用方按自己的写者规模放宽。</para>
    /// </summary>
    public static T Mutate<T>(string path, Func<string, T> parse, Func<T> createDefault,
        Func<T, T> mutate, Func<T, long, string> serialize, Func<T, long> getRev,
        int maxAttempts = 3, Action<string>? log = null, TimeSpan? lockTimeout = null)
    {
        if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        Exception? lastConflict = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            using var scope = AtomicFile.Acquire(path, lockTimeout ?? DefaultLockTimeout);
            T current;
            long oldRev;
            if (!File.Exists(path))
            {
                current = createDefault();
                oldRev = 0;
            }
            else
            {
                try
                {
                    current = parse(File.ReadAllText(path, new UTF8Encoding(false)));
                    oldRev = getRev(current);
                }
                catch (Exception ex)
                {
                    var quarantined = AtomicFile.TryQuarantine(path);
                    log?.Invoke(quarantined is null
                        ? $"[persist] 锁内读取损坏且隔离失败 {path}：{ex.Message}"
                        : $"[persist] 锁内读取损坏已隔离 {path} → {quarantined}：{ex.Message}");
                    current = createDefault();
                    oldRev = 0;
                }
            }

            var next = mutate(current);
            // 写前再核一次 rev：非协作写入者在 mutate 期间改过文件则放弃本次结果重试。
            if (File.Exists(path))
            {
                try
                {
                    var disk = parse(File.ReadAllText(path, new UTF8Encoding(false)));
                    if (getRev(disk) != oldRev)
                    {
                        lastConflict = new IOException("persist: revision changed during mutate");
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    lastConflict = ex;
                    continue;
                }
            }

            var newRev = oldRev + 1;
            AtomicFile.WriteAllText(path, serialize(next, newRev));
            try
            {
                var verify = parse(File.ReadAllText(path, new UTF8Encoding(false)));
                if (getRev(verify) == newRev) return verify;
                lastConflict = new IOException("persist: revision verify failed");
            }
            catch (Exception ex)
            {
                lastConflict = ex;
            }
        }
        throw new IOException($"persist: 写后校验失败或 rev 冲突（已重试 {maxAttempts} 次）：{path}", lastConflict);
    }

    /// <summary>锁内整体替换（rev 自增）；写盘失败向上抛出。</summary>
    public static T Replace<T>(string path, Func<string, T> parse, Func<T> createDefault, T value,
        Func<T, long, string> serialize, Func<T, long> getRev, Action<string>? log = null) =>
        Mutate(path, parse, createDefault, _ => value, serialize, getRev, 3, log);

    /// <summary>读 JSON 对象根；非对象视作损坏（抛 <see cref="System.Text.Json.JsonException"/>）。</summary>
    public static JsonObject ParseJsonObject(string text) =>
        JsonNode.Parse(text) as JsonObject ?? throw new System.Text.Json.JsonException("root is not a JSON object");

    public static long GetJsonRev(JsonObject root) =>
        root["__rev"] is JsonValue value && value.TryGetValue<long>(out var rev) ? rev : 0;

    public static string SerializeJson(JsonObject root, long rev)
    {
        root["__rev"] = rev;
        return root.ToJsonString();
    }
}
