using System;

namespace ChatACP.WorkerServer.Core.Workers;

/// <summary>
/// 反向文件桥（<c>fs/read_text_file</c> / <c>fs/write_text_file</c>）与写管线的文件系统适配点。
/// 默认为本机文件系统；SSH 远端模式由 Coax.Acp 的 SshRemote 注入远端实现，
/// 让 <c>WritePipeline</c> / <c>TextCodec</c> / <c>WorkspacePolicy</c> 的守卫语义在远端路径上照常运行。
/// </summary>
public static class HostIo
{
    public static bool IsRemote => ReadBytesHook is not null;

    public static Func<string, bool>? FileExistsHook { get; set; }
    public static Func<string, bool>? DirectoryExistsHook { get; set; }
    public static Func<string, bool>? ExistsHook { get; set; }

    /// <summary>读整份字节；文件不存在返回 null。</summary>
    public static Func<string, byte[]?>? ReadBytesHook { get; set; }

    public static Action<string, byte[]>? WriteBytesHook { get; set; }
    public static Action<string, byte[]>? AppendBytesHook { get; set; }
    public static Action<string>? CreateDirectoryHook { get; set; }
    public static Func<string, HostFileEntry[]>? ListFilesHook { get; set; }
    public static Action<string>? DeleteFileHook { get; set; }
    public static Action<string, string>? MoveHook { get; set; }

    public static bool FileExists(string path) =>
        FileExistsHook is { } hook ? hook(path) : File.Exists(path);

    public static bool DirectoryExists(string path) =>
        DirectoryExistsHook is { } hook ? hook(path) : Directory.Exists(path);

    public static bool Exists(string path) =>
        ExistsHook is { } hook ? hook(path) : File.Exists(path) || Directory.Exists(path);

    public static byte[]? ReadBytes(string path) =>
        ReadBytesHook is { } hook ? hook(path) : File.Exists(path) ? File.ReadAllBytes(path) : null;

    public static void WriteBytes(string path, byte[] bytes)
    {
        if (WriteBytesHook is { } hook) hook(path, bytes);
        else File.WriteAllBytes(path, bytes);
    }

    public static void AppendBytes(string path, byte[] bytes)
    {
        if (AppendBytesHook is { } hook) hook(path, bytes);
        else
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(bytes, 0, bytes.Length);
        }
    }

    public static void CreateDirectory(string path)
    {
        if (CreateDirectoryHook is { } hook) hook(path);
        else Directory.CreateDirectory(path);
    }

    public static HostFileEntry[] ListFiles(string dir)
    {
        if (ListFilesHook is { } hook) return hook(dir);
        var result = new List<HostFileEntry>();
        foreach (var file in Directory.GetFiles(dir))
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists) continue;
                result.Add(new HostFileEntry(file, info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
            }
            catch (Exception)
            {
                // 文件在枚举期间消失：跳过
            }
        }
        return result.ToArray();
    }

    public static void DeleteFile(string path)
    {
        if (DeleteFileHook is { } hook) hook(path);
        else File.Delete(path);
    }

    public static void Move(string from, string to)
    {
        if (MoveHook is { } hook) hook(from, to);
        else File.Move(from, to);
    }
}

/// <summary>文件清单项（工作流库扫描用）：绝对路径 + 字节数 + 修改时间 Unix 毫秒。</summary>
public readonly record struct HostFileEntry(string Path, long Length, long LastWriteUtcTicksMs);
