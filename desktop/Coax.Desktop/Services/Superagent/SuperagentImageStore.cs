using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 一个回合里的用户附图引用：文件在 <c>&lt;store&gt;\images</c> 下，<see cref="File"/> 只是文件名。
/// <para>
/// 图片字节不进 <c>session.json</c>：每回合写盘会重写整份 JSON，把 base64 内联进去会让长会话的
/// 每次保存都多写几 MB。侧车文件按内容哈希命名（同一张图重复发送只占一份），保留量见
/// <see cref="SuperagentStore.MaxRetainedImageBytes"/>。
/// </para>
/// </summary>
public sealed record SuperagentTurnImage(
    string File,
    string MimeType,
    long Bytes,
    int Width,
    int Height);

/// <summary>Super agent 附图侧车存储（<c>%LOCALAPPDATA%\Coax\superagent\images</c>）。</summary>
public sealed class SuperagentImageStore
{
    private readonly string _dir;
    private readonly object _gate;

    /// <summary>图片目录与 <see cref="SuperagentStore"/> 共用同一把锁：保存回合时会顺带清理未引用文件。</summary>
    public SuperagentImageStore(string root, object gate)
    {
        _dir = Path.Combine(root, "images");
        _gate = gate;
    }

    public string DirectoryPath => _dir;

    /// <summary>写入整形后的图片字节（已存在同名内容时跳过），返回可落盘 / 可重放的引用。</summary>
    public SuperagentTurnImage Save(byte[] bytes, string mimeType, int width, int height)
    {
        var name = Convert.ToHexStringLower(SHA256.HashData(bytes))[..32] + ExtensionFor(mimeType);
        var full = Path.Combine(_dir, name);
        try
        {
            lock (_gate)
            {
                if (!Directory.Exists(_dir)) Directory.CreateDirectory(_dir);
                if (!File.Exists(full)) File.WriteAllBytes(full, bytes);
            }
        }
        catch (Exception ex)
        {
            // 写盘失败不阻断发送：本轮仍把图发给模型，只是重启后无法重放这张图。
            Trace.WriteLine($"[superagent-store] 附图落盘失败 {name}: {ex.Message}");
        }
        return new SuperagentTurnImage(name, mimeType, bytes.LongLength, width, height);
    }

    /// <summary>引用对应的绝对路径；文件名不合法（越界 / 目录片段）时返回 null。</summary>
    public string? Resolve(SuperagentTurnImage image)
    {
        if (string.IsNullOrWhiteSpace(image.File)) return null;
        if (!string.Equals(Path.GetFileName(image.File), image.File, StringComparison.Ordinal)) return null;
        return Path.Combine(_dir, image.File);
    }

    /// <summary>读出重放用的字节；文件缺失 / 不可读时返回 null（重放跳过该图并继续）。</summary>
    public byte[]? Read(SuperagentTurnImage image)
    {
        if (Resolve(image) is not { } full) return null;
        try
        {
            return File.Exists(full) ? File.ReadAllBytes(full) : null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[superagent-store] 附图读取失败 {image.File}: {ex.Message}");
            return null;
        }
    }

    /// <summary>删除本快照不再引用的图片文件；只动图片目录下的直接文件。</summary>
    public void Prune(IReadOnlyCollection<string> keep)
    {
        try
        {
            lock (_gate)
            {
                if (!Directory.Exists(_dir)) return;
                foreach (var path in Directory.EnumerateFiles(_dir))
                {
                    if (!keep.Contains(Path.GetFileName(path))) File.Delete(path);
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[superagent-store] 附图清理失败：{ex.Message}");
        }
    }

    private static string ExtensionFor(string mimeType) => mimeType.ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/bmp" => ".bmp",
        _ => ".png",
    };
}
