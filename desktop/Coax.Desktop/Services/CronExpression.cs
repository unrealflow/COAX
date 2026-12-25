namespace Coax.Desktop.Services;

/// <summary>
/// cron 表达式（对齐 cronExpr.ts 116 行）：5 段「分 时 日 月 周」，支持
/// <c>*</c> / 数字 / 范围 <c>a-b</c> / 步长 <c>*/n</c> 与 <c>a-b/n</c> / 列表 <c>a,b</c>。
/// 周字段 0 与 7 都是周日；日与周同时受限时按 Vixie cron 的「或」语义。
/// </summary>
public sealed class CronExpression
{
    /// <summary>Next 的搜索上限：超过即视为「永不匹配」（如 2 月 30 日）。</summary>
    private const int MaxSearchYears = 8;

    private readonly bool[] _minutes;  // 0..59
    private readonly bool[] _hours;    // 0..23
    private readonly bool[] _days;     // 1..31
    private readonly bool[] _months;   // 1..12
    private readonly bool[] _weekdays; // 0..6（0=周日）
    private readonly bool _domStar;
    private readonly bool _dowStar;

    private CronExpression(string text, bool[] minutes, bool[] hours, bool[] days, bool[] months,
        bool[] weekdays, bool domStar, bool dowStar)
    {
        Text = text;
        _minutes = minutes;
        _hours = hours;
        _days = days;
        _months = months;
        _weekdays = weekdays;
        _domStar = domStar;
        _dowStar = dowStar;
    }

    public string Text { get; }

    public static bool TryParse(string text, out CronExpression? expr, out string? error)
    {
        expr = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "The cron expression is empty";
            return false;
        }

        var parts = text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
        {
            error = $"Expected 5 fields (minute hour day month weekday), got {parts.Length}";
            return false;
        }

        var minutes = new bool[60];
        var hours = new bool[24];
        var days = new bool[32];
        var months = new bool[13];
        var weekdays = new bool[8];

        if (!ParseField(parts[0], 0, 59, minutes, out _, out error)) return false;
        if (!ParseField(parts[1], 0, 23, hours, out _, out error)) return false;
        if (!ParseField(parts[2], 1, 31, days, out var domStar, out error)) return false;
        if (!ParseField(parts[3], 1, 12, months, out _, out error)) return false;
        if (!ParseField(parts[4], 0, 7, weekdays, out var dowStar, out error)) return false;

        // 7 与 0 同为周日；DayOfWeek 用 0..6 索引。
        if (weekdays[7]) weekdays[0] = true;

        expr = new CronExpression(text.Trim(), minutes, hours, days, months, weekdays, domStar, dowStar);
        return true;
    }

    /// <summary>严格晚于 from 的下一次触发时刻，按本地时间计算；无可匹配时间返回 <see cref="DateTimeOffset.MaxValue"/>。</summary>
    public DateTimeOffset Next(DateTimeOffset from)
    {
        var local = from.ToLocalTime();
        var cur = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified)
            .AddMinutes(1);
        var limit = cur.AddYears(MaxSearchYears);

        while (cur < limit)
        {
            if (!_months[cur.Month])
            {
                cur = new DateTime(cur.Year, cur.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
                continue;
            }
            if (!MatchDay(cur))
            {
                cur = cur.Date.AddDays(1);
                continue;
            }
            if (!_hours[cur.Hour])
            {
                cur = new DateTime(cur.Year, cur.Month, cur.Day, cur.Hour, 0, 0, DateTimeKind.Unspecified).AddHours(1);
                continue;
            }
            if (!_minutes[cur.Minute])
            {
                cur = cur.AddMinutes(1);
                continue;
            }
            try
            {
                return new DateTimeOffset(cur);
            }
            catch (ArgumentException)
            {
                // 夏令时跳变造成的不存在本地时刻：跳过这一分钟。
                cur = cur.AddMinutes(1);
            }
        }

        return DateTimeOffset.MaxValue;
    }

    public bool Matches(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return _months[local.Month]
               && MatchDay(local.DateTime)
               && _hours[local.Hour]
               && _minutes[local.Minute];
    }

    private bool MatchDay(DateTime dt)
    {
        var dom = _days[dt.Day];
        var dow = _weekdays[(int)dt.DayOfWeek];
        if (_domStar) return dow;
        if (_dowStar) return dom;
        return dom || dow;
    }

    private static bool ParseField(string field, int min, int max, bool[] set, out bool isStar, out string? error)
    {
        isStar = field.Trim() == "*";
        error = null;
        var local = new bool[max + 1];

        foreach (var raw in field.Split(','))
        {
            var item = raw.Trim();
            if (item.Length == 0)
            {
                error = $"Empty field: {field}";
                return false;
            }

            var step = 1;
            var body = item;
            var slash = item.IndexOf('/');
            if (slash >= 0)
            {
                if (!int.TryParse(item[(slash + 1)..], out step) || step <= 0)
                {
                    error = $"Invalid step: {item}";
                    return false;
                }
                body = item[..slash];
            }

            int from, to;
            if (body == "*")
            {
                from = min;
                to = max;
            }
            else
            {
                var dash = body.IndexOf('-');
                if (dash >= 0)
                {
                    if (!int.TryParse(body[..dash], out from) || !int.TryParse(body[(dash + 1)..], out to))
                    {
                        error = $"Cannot parse the range: {item}";
                        return false;
                    }
                    if (from > to)
                    {
                        error = $"Range start is after its end: {item}";
                        return false;
                    }
                }
                else
                {
                    if (!int.TryParse(body, out from))
                    {
                        error = $"Cannot parse: {item}";
                        return false;
                    }
                    to = from;
                }
            }

            if (from < min || to > max)
            {
                error = $"Out of range [{min},{max}]: {item}";
                return false;
            }

            for (var v = from; v <= to; v += step) local[v] = true;
        }

        Array.Clear(set);
        for (var v = min; v <= max; v++) if (local[v]) set[v] = true;
        return true;
    }
}
