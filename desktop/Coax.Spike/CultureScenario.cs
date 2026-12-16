using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Coax.Spike;

/// <summary>
/// 文化 / 时区行为探针：核对运行时看到的文化与本地时区是否和操作系统一致。
/// <c>InvariantGlobalization</c> / <c>InvariantTimezone</c> 会把二者固定成不变文化与 UTC，
/// 界面上的本地时刻、随区域设置的格式与排序都会随之改变，所以用 Win32 / 注册表的系统值做判据。
/// </summary>
public static class CultureScenario
{
    private const string TzKey = @"SYSTEM\CurrentControlSet\Control\TimeZoneInformation";

    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== scenario culture: 文化与本地时区 ===");

        var osLocale = UserDefaultLocaleName();
        var osZone = ReadString("TimeZoneKeyName");
        var osBias = ReadInt("ActiveTimeBias");
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        var zone = TimeZoneInfo.Local;
        var now = DateTimeOffset.Now;

        Console.WriteLine($"os locale   : {osLocale}");
        Console.WriteLine($"culture     : '{culture.Name}' / ui '{uiCulture.Name}'");
        Console.WriteLine($"os zone     : {osZone} (bias={osBias?.ToString() ?? "?"} min)");
        Console.WriteLine($"local zone  : '{zone.Id}' offset={now.Offset}");
        Console.WriteLine($"date 'd'    : {new DateTime(2026, 11, 27).ToString("d", culture)}");
        Console.WriteLine($"date 'D'    : {new DateTime(2026, 11, 27).ToString("D", culture)}");
        Console.WriteLine($"number N2   : {1234567.891.ToString("N2", culture)}");
        Console.WriteLine($"percent     : {0.5.ToString("P0", culture)}");
        Console.WriteLine($"upper 'i'   : '{'i'.ToString().ToUpper(culture)}'");
        var names = new[] { "b", "A", "á", "张", "王", "_x" };
        var sorted = names.ToList();
        sorted.Sort(StringComparer.CurrentCulture);
        Console.WriteLine($"collate     : {string.Join(" | ", sorted)}");

        if (!string.IsNullOrEmpty(osLocale) && !string.Equals(culture.Name, osLocale, StringComparison.OrdinalIgnoreCase))
            failures.Add($"culture: CurrentCulture='{culture.Name}' 与系统默认 '{osLocale}' 不一致");
        if (!string.IsNullOrEmpty(osLocale) && !string.Equals(uiCulture.Name, osLocale, StringComparison.OrdinalIgnoreCase))
            failures.Add($"culture: CurrentUICulture='{uiCulture.Name}' 与系统默认 '{osLocale}' 不一致");

        if (!string.IsNullOrEmpty(osZone) && !string.Equals(zone.Id, osZone, StringComparison.OrdinalIgnoreCase))
            failures.Add($"culture: 本地时区='{zone.Id}' 与系统时区 '{osZone}' 不一致");
        if (osBias is { } bias)
        {
            // 注册表 Bias 以「UTC 以西为正」的分钟数记录，UTC 偏移取其相反数。
            var expected = TimeSpan.FromMinutes(-bias);
            if (now.Offset != expected)
                failures.Add($"culture: DateTimeOffset.Now 偏移 {now.Offset} 与系统偏移 {expected} 不一致");
        }

        // 界面里用 ToLocalTime() → "HH:mm:ss"（消息与工具时间戳）：结果必须跟系统偏移一致。
        var localClock = DateTimeOffset.UtcNow.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var utcClock = DateTimeOffset.UtcNow.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        Console.WriteLine($"clock       : local={localClock} utc={utcClock}");
        Console.WriteLine();

        RunCultureMatrix(failures);
        RunTimeZones(failures);

        Console.WriteLine();
    }

    // 逐语言矩阵：期望值写死而不是拿同一个 CultureInfo 现算，才能证明产物里带了 ICU 区域数据。
    // InvariantGlobalization 下 GetCultureInfo("zh-CN") 等会退回不变文化，这里的每一条都会 FAIL。
    private static readonly (string Name, string LongDate, string Number, string Percent)[] CultureMatrix =
    {
        ("en-US", "Friday, November 27, 2026", "1,234,567.89", "50%"),
        ("zh-CN", "2026\u5E7411\u670827\u65E5\u661F\u671F\u4E94", "1,234,567.89", "50%"),
        ("ja-JP", "2026\u5E7411\u670827\u65E5\u91D1\u66DC\u65E5", "1,234,567.89", "50%"),
        ("de-DE", "Freitag, 27. November 2026", "1.234.567,89", "50 %"),
        ("fr-FR", "vendredi 27 novembre 2026", "1\u00A0234\u00A0567,89", "50 %"),
    };

    // Windows id 与 IANA id 都要能解析：InvariantTimezone 会让两者一起失效。
    private static readonly (string Id, string BaseOffset, string Local)[] ZoneMatrix =
    {
        ("China Standard Time", "08:00:00", "20:00:00"),
        ("Eastern Standard Time", "-05:00:00", "07:00:00"),
        ("Tokyo Standard Time", "09:00:00", "21:00:00"),
        ("Europe/Berlin", "01:00:00", "13:00:00"),
    };

    private static void RunCultureMatrix(List<string> failures)
    {
        Console.WriteLine("--- 逐语言（写死期望值，核对 ICU 区域数据）---");
        var date = new DateTime(2026, 11, 27);
        foreach (var row in CultureMatrix)
        {
            CultureInfo ci;
            try
            {
                ci = CultureInfo.GetCultureInfo(row.Name);
            }
            catch (Exception ex)
            {
                failures.Add($"culture: 取不到 CultureInfo '{row.Name}'：{ex.GetType().Name}");
                continue;
            }

            var longDate = date.ToString("D", ci);
            var number = 1234567.891.ToString("N2", ci);
            var percent = 0.5.ToString("P0", ci);
            Console.WriteLine($"{row.Name} | D='{longDate}' | N2='{number}' | P0='{percent}'");

            if (!string.Equals(longDate, row.LongDate, StringComparison.Ordinal))
                failures.Add($"culture: {row.Name} 长日期 '{longDate}' != '{row.LongDate}'");
            // 分组空白由系统 NLS 数据版本决定（U+00A0 / U+202F 都出现过）：只比较数字与分隔符。
            if (!string.Equals(NormalizeSpaces(number), NormalizeSpaces(row.Number), StringComparison.Ordinal))
                failures.Add($"culture: {row.Name} 数字 '{number}' != '{row.Number}'");
            if (!string.Equals(percent, row.Percent, StringComparison.Ordinal))
                failures.Add($"culture: {row.Name} 百分比 '{percent}' != '{row.Percent}'");
        }
    }

    /// <summary>各 Unicode 空白折成普通空格：分组分隔符随 Windows NLS 数据版本在 U+00A0 / U+202F 间变化。</summary>
    private static string NormalizeSpaces(string text) =>
        text.Replace('\u00A0', ' ').Replace('\u202F', ' ').Replace('\u2009', ' ');

    private static void RunTimeZones(List<string> failures)    {
        Console.WriteLine("--- 时区数据库（12:00Z 换算到各时区）---");
        var instant = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        foreach (var row in ZoneMatrix)
        {
            try
            {
                var info = TimeZoneInfo.FindSystemTimeZoneById(row.Id);
                var local = TimeZoneInfo.ConvertTime(instant, info);
                var localText = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                Console.WriteLine($"{row.Id} | base={info.BaseUtcOffset} | 12:00Z -> {localText}");

                var expectedBase = TimeSpan.Parse(row.BaseOffset, CultureInfo.InvariantCulture);
                if (info.BaseUtcOffset != expectedBase)
                    failures.Add($"culture: 时区 {row.Id} 基准偏移 {info.BaseUtcOffset} != {row.BaseOffset}");
                if (!string.Equals(localText, row.Local, StringComparison.Ordinal))
                    failures.Add($"culture: 时区 {row.Id} 12:00Z -> {localText} != {row.Local}");
            }
            catch (Exception ex)
            {
                failures.Add($"culture: 时区 {row.Id} 解析失败：{ex.GetType().Name}");
            }
        }
    }

    private static string? ReadString(string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TzKey);
            return key?.GetValue(name) as string;
        }
        catch (Exception) { return null; }
    }

    private static int? ReadInt(string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TzKey);
            return key?.GetValue(name) as int?;
        }
        catch (Exception) { return null; }
    }

    private static string UserDefaultLocaleName()
    {
        try
        {
            var buf = new char[85];
            var n = GetUserDefaultLocaleName(buf, buf.Length);
            return n > 1 ? new string(buf, 0, n - 1) : "";
        }
        catch (Exception) { return ""; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetUserDefaultLocaleName(char[] buffer, int size);
}
