namespace Coax.Desktop.Services;

/// <summary>
/// 发送前的图片整形计划：是否缩图、目标边长与编码质量。
/// <para>
/// 口径对齐 dsh 0.2.3-alpha.1 / 0.3.0-rc.1：按尺寸与字节上限缩图，<b>磁盘原文件不动</b>，
/// 只有进 prompt 的那份是缩过的。COAX 的图片走 ACP inline base64，10 MiB 原图 = 13.3 MiB 字符串，
/// 既拖慢请求也会白白吃掉 agent 的上下文预算。
/// </para>
/// <para>
/// 这里只做判定与重编码（<see cref="Apply"/>），真正的读盘仍由 <c>ComposerViewModel</c> 在线程池里做。
/// </para>
/// </summary>
public static class ImageSendPolicy
{
    /// <summary>长边上限（像素）：主流视觉模型的最长边都在 1568 附近，再大只是白烧 token。</summary>
    public const int MaxEdge = 1568;

    /// <summary>单图字节上限：超过就重编码（与 composer 的 10 MiB 硬上限分开，这是「性能」阈值）。</summary>
    public const long MaxBytes = 1024L * 1024L;

    /// <summary>整形后的 JPEG 质量上限（100 = 不降质）。</summary>
    public const int MaxQuality = 92;

    /// <summary>按需降质时用的质量。</summary>
    public const int ReducedQuality = 78;

    /// <summary>整形计划。宽 / 高为 0 表示读不出像素尺寸（WebP 等），此时只按字节规则降质。</summary>
    public readonly record struct Plan(bool Scale, int Width, int Height, int Quality);

    public static Plan For(int width, int height, long bytes)
    {
        if (width <= 0 || height <= 0)
        {
            // 尺寸未知：只在字节超限时降质，绝不放大。
            return bytes > MaxBytes
                ? new Plan(true, 0, 0, ReducedQuality)
                : new Plan(false, 0, 0, MaxQuality);
        }

        var edge = System.Math.Max(width, height);
        if (edge <= MaxEdge && bytes <= MaxBytes) return new Plan(false, width, height, MaxQuality);

        if (edge <= MaxEdge)
        {
            // 边长没问题、字节超限：保尺寸、降质量（截图类图片降质收益最大）。
            return new Plan(true, width, height, ReducedQuality);
        }

        var scale = (double)MaxEdge / edge;
        var targetWidth = System.Math.Max(1, (int)System.Math.Round(width * scale));
        var targetHeight = System.Math.Max(1, (int)System.Math.Round(height * scale));
        var quality = bytes > MaxBytes ? ReducedQuality : MaxQuality;
        return new Plan(true, targetWidth, targetHeight, quality);
    }

    /// <summary>
    /// 按计划重编码。返回 <c>(bytes, base64, width, height, scaled)</c>；计划不需要整形、
    /// 解码失败、或重编码反而更大时原样返回输入 —— 宁可发原图也不能把图弄坏或变大，
    /// 更不能让「整形」这一步把附加流程搞失败。依赖 SkiaSharp（Avalonia.Skia 的传递依赖）。
    /// </summary>
    public static (byte[] Bytes, string Base64, int Width, int Height, bool Scaled) Apply(
        byte[] raw, string base64, int width, int height, Plan plan)
    {
        if (!plan.Scale) return (raw, base64, width, height, false);
        try
        {
            using var decoded = SkiaSharp.SKBitmap.Decode(raw);
            if (decoded is null) return (raw, base64, width, height, false);
            SkiaSharp.SKBitmap output = decoded;
            try
            {
                if (plan.Width > 0 && plan.Height > 0
                    && (plan.Width != decoded.Width || plan.Height != decoded.Height))
                {
#pragma warning disable CS0618 // SKFilterQuality 过时，但按既有口径选 Medium
                    output = decoded.Resize(new SkiaSharp.SKImageInfo(plan.Width, plan.Height),
                        SkiaSharp.SKFilterQuality.Medium);
#pragma warning restore CS0618
                }
                // 统一输出 JPEG：PNG 无损，照片类附件重编码收益几乎全在格式上。
                using var encoded = output.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, plan.Quality);
                if (encoded is null) return (raw, base64, width, height, false);
                var bytes = encoded.ToArray();
                if (bytes.Length == 0 || bytes.Length >= raw.Length) return (raw, base64, width, height, false);
                return (bytes, System.Convert.ToBase64String(bytes), output.Width, output.Height, true);
            }
            finally
            {
                if (!ReferenceEquals(output, decoded)) output.Dispose();
            }
        }
        catch (System.Exception)
        {
            // 截断文件 / 罕见色彩配置：退回原图，附加流程不该因此失败。
            return (raw, base64, width, height, false);
        }
    }
}
