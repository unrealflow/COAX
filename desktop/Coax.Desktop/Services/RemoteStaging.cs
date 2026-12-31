using Coax.Acp.Remote;

namespace Coax.Desktop.Services;

/// <summary>
/// SSH 模式下把本机剪贴板/附件暂存到远端临时目录，返回远端 agent 可读的路径。
/// 本机模式直接返回原路径。
/// </summary>
public static class RemoteStaging
{
    public static bool IsRemote => SshRemote.Current is { IsConnected: true };

    private static string RemoteTempDir(SshRemote remote) =>
        Path.Combine(remote.Profile.LocalAppData, "Temp");

    /// <summary>把粘图片节写到远端临时目录（本身已是 PNG 等目标格式字节）。</summary>
    public static string StagePasteImage(byte[] bytes, string extension = ".png")
    {
        var remote = SshRemote.Current!;
        var name = $"coax-paste-{DateTime.Now:HHmmssfff}-{Guid.NewGuid().ToString("N")[..6]}{extension}";
        var path = Path.Combine(RemoteTempDir(remote), name);
        remote.WriteBytes(path, bytes);
        return path;
    }

    /// <summary>本机路径在远端不存在时，把内容上传到远端临时目录并返回远端路径。</summary>
    public static string StageLocalFile(string localPath)
    {
        if (!IsRemote) return localPath;
        var remote = SshRemote.Current!;
        try
        {
            if (remote.Exists(localPath)) return localPath;
        }
        catch (Exception)
        {
            // 远端探测失败时继续尝试上传。
        }
        try
        {
            if (!File.Exists(localPath)) return localPath;
            var bytes = File.ReadAllBytes(localPath);
            var safeName = Path.GetFileName(localPath);
            if (string.IsNullOrEmpty(safeName)) safeName = "file";
            var name = $"coax-upload-{DateTime.Now:HHmmssfff}-{Guid.NewGuid().ToString("N")[..6]}-{safeName}";
            var path = Path.Combine(RemoteTempDir(remote), "coax-paste", name);
            remote.WriteBytes(path, bytes);
            return path;
        }
        catch (Exception)
        {
            return localPath;
        }
    }

    public static Task<string> StageLocalFileAsync(string localPath) => Task.Run(() => StageLocalFile(localPath));

    public static Task<string> StagePasteImageAsync(byte[] bytes, string extension = ".png") =>
        Task.Run(() => StagePasteImage(bytes, extension));
}
