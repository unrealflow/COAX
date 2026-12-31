using Avalonia.Media.Imaging;

namespace Coax.Desktop.Services.Ui;

/// <summary>图片解码入口（Avalonia 类型留在 Services.Ui；ViewModel 只拿句柄）。</summary>
public static class UiImageLoader
{
    /// <summary>高质量降采样解码；失败返回 null（不退回原尺寸，避免超大图 OOM）。</summary>
    public static UiImage? LoadHighQuality(string path, int width)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return UiImage.Wrap(Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.HighQuality));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从内存字节解码（SSH 远端文件走这里）。</summary>
    public static UiImage? LoadHighQualityBytes(byte[] data, int width)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            return UiImage.Wrap(Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.HighQuality));
        }
        catch
        {
            return null;
        }
    }
}
