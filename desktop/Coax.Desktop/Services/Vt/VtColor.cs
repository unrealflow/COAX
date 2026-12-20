using System.Globalization;

namespace Coax.Desktop.Services;

/// <summary>终端颜色解析与 ANSI 调色板（U-06 自 VtScreen 拆出的纯函数，行为等价）。</summary>
internal static class VtColor
{
    internal static string RgbSpec(byte r, byte g, byte b) =>
        $"rgb:{r * 257:X4}/{g * 257:X4}/{b * 257:X4}";

    /// <summary>X11 颜色规格：<c>rgb:R/G/B</c>（1–4 位十六进制）或 <c>#RGB</c> / <c>#RRGGBB</c>。</summary>
    internal static bool TryParseColor(string spec, out (byte R, byte G, byte B) rgb)
    {
        rgb = default;
        if (spec.StartsWith("rgb:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = spec[4..].Split('/');
            if (parts.Length != 3) return false;
            if (!ushort.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
                !ushort.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
                !ushort.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                return false;
            rgb = (To8(r), To8(g), To8(b));
            return true;
        }
        if (spec.StartsWith('#'))
        {
            var hex = spec[1..];
            if (hex.Length == 3 &&
                byte.TryParse(hex.AsSpan(0, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r3) &&
                byte.TryParse(hex.AsSpan(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g3) &&
                byte.TryParse(hex.AsSpan(2, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b3))
            {
                rgb = ((byte)(r3 * 17), (byte)(g3 * 17), (byte)(b3 * 17));
                return true;
            }
            if (hex.Length == 6 &&
                byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r6) &&
                byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g6) &&
                byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b6))
            {
                rgb = (r6, g6, b6);
                return true;
            }
        }
        return false;
    }

    internal static byte To8(ushort value) => value > 255 ? (byte)Math.Clamp(value / 257, 0, 255) : (byte)value;

    internal static bool IsRgb(int v, out byte r, out byte g, out byte b)
    {
        if ((v & VtScreen.RgbMask) != 0)
        {
            r = (byte)((v >> 16) & 0xFF);
            g = (byte)((v >> 8) & 0xFF);
            b = (byte)(v & 0xFF);
            return true;
        }
        r = g = b = 0;
        return false;
    }

    /// <summary>ANSI 0-255 调色板（16 基色 + 6×6×6 立方 + 24 级灰），返回 RGB。</summary>
    internal static (byte r, byte g, byte b) Palette(int idx)
    {
        if (idx < 16) return Base16[idx];
        if (idx < 232)
        {
            var v = idx - 16;
            var r = v / 36; var g = (v % 36) / 6; var b = v % 6;
            return ((byte)(r * 255 / 5), (byte)(g * 255 / 5), (byte)(b * 255 / 5));
        }
        var gray = (idx - 232) * 10 + 8;
        return ((byte)gray, (byte)gray, (byte)gray);
    }

    private static readonly (byte r, byte g, byte b)[] Base16 =
    [
        (0, 0, 0), (128, 0, 0), (0, 128, 0), (128, 128, 0),
        (0, 0, 128), (128, 0, 128), (0, 128, 128), (192, 192, 192),
        (128, 128, 128), (255, 0, 0), (0, 255, 0), (255, 255, 0),
        (0, 128, 255), (255, 0, 255), (0, 255, 255), (255, 255, 255),
    ];
}
