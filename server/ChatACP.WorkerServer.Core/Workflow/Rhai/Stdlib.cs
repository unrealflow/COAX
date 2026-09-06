// stdlib.cs — Built-in functions and methods for the ChatACP Rhai subset.
// Port of src/acp-module/workers/rhai/stdlib.ts.
// String mutators (trim/clear/pop) modify the target value in place.

using System.Globalization;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public sealed class StdlibResult
{
    public required RhaiValue Value { get; init; }
}

public static class Stdlib
{
    public static string TypeOf(RhaiValue v) => v.Kind switch
    {
        RhaiKind.Unit => "()",
        RhaiKind.Int => "i64",
        RhaiKind.Float => "f64",
        RhaiKind.Bool => "bool",
        RhaiKind.Str => "string",
        RhaiKind.Char => "char",
        RhaiKind.Array => "array",
        RhaiKind.Map => "map",
        RhaiKind.Fn => "fn",
        _ => "()",
    };

    public static string ToStr(RhaiValue v, int depth = 0)
    {
        if (depth > RhaiLimits.MaxValueDepth) return "…";
        switch (v.Kind)
        {
            case RhaiKind.Unit: return "()";
            case RhaiKind.Int: return v.I.ToString(CultureInfo.InvariantCulture);
            case RhaiKind.Float: return JsNumberToString(v.D);
            case RhaiKind.Bool: return v.B ? "true" : "false";
            case RhaiKind.Str: return v.S;
            case RhaiKind.Char: return v.S;
            case RhaiKind.Array:
                return "[" + string.Join(", ", v.A.Select(el => ToStr(el, depth + 1))) + "]";
            case RhaiKind.Map:
            {
                var entries = v.M.OrderedKeys.Select(k => $"{k}: {ToStr(v.M.Get(k)!, depth + 1)}");
                return "#{" + string.Join(", ", entries) + "}";
            }
            case RhaiKind.Fn: return v.F.Name is null ? "Fn" : $"Fn({v.F.Name})";
            default: return "()";
        }
    }

    /// <summary>近似 JS String(number) 的最短表示（double 精度内对齐常用值）。</summary>
    public static string JsNumberToString(double d)
    {
        if (double.IsNaN(d)) return "NaN";
        if (double.IsPositiveInfinity(d)) return "Infinity";
        if (double.IsNegativeInfinity(d)) return "-Infinity";
        if (d == Math.Floor(d) && Math.Abs(d) < 1e21)
            return ((long)d).ToString(CultureInfo.InvariantCulture);
        return d.ToString("R", CultureInfo.InvariantCulture);
    }

    public static long LenOf(RhaiValue v) => v.Kind switch
    {
        RhaiKind.Str or RhaiKind.Char => v.S.Length,
        RhaiKind.Array => v.A.Count,
        RhaiKind.Map => v.M.Count,
        _ => 0,
    };

    public static string JsonEncode(RhaiValue v) =>
        RhaiToJs(v)?.ToJsonString(new System.Text.Json.JsonSerializerOptions()) ?? "null";

    public static JsonNode? RhaiToJs(RhaiValue v, int depth = 0)
    {
        if (depth > RhaiLimits.MaxValueDepth)
            throw new RhaiRuntimeException("value nesting exceeds maximum depth");
        switch (v.Kind)
        {
            case RhaiKind.Unit: return null;
            case RhaiKind.Int: return JsonValue.Create(v.I);
            case RhaiKind.Float: return JsonValue.Create(v.D);
            case RhaiKind.Bool: return JsonValue.Create(v.B);
            case RhaiKind.Str: return JsonValue.Create(v.S);
            case RhaiKind.Char: return JsonValue.Create(v.S);
            case RhaiKind.Array:
            {
                var arr = new JsonArray();
                foreach (var el in v.A) arr.Add(RhaiToJs(el, depth + 1));
                return arr;
            }
            case RhaiKind.Map:
            {
                var obj = new JsonObject();
                foreach (var k in v.M.OrderedKeys) obj[k] = RhaiToJs(v.M.Get(k)!, depth + 1);
                return obj;
            }
            case RhaiKind.Fn: return null;
            default: return null;
        }
    }

    public static string Fingerprint(string text)
    {
        int h1 = unchecked((int)0x811c9dc5);
        int h2 = 0x1000193;
        foreach (var ch in text)
        {
            int c = ch; // UTF-16 code unit（与 TS charCodeAt 对齐）
            h1 = unchecked((int)((uint)(h1 ^ c) * 0x01000193u));
            h2 = unchecked((int)((uint)(h2 ^ c) * 0x85ebca77u));
        }
        return ((uint)h1).ToString("x8", CultureInfo.InvariantCulture)
             + ((uint)h2).ToString("x8", CultureInfo.InvariantCulture);
    }

    // ── methods ────────────────────────────────────────────────

    public static StdlibResult? CallStringMethod(RhaiValue target, string name, IReadOnlyList<RhaiValue> args)
    {
        if (target.Kind is not (RhaiKind.Str or RhaiKind.Char)) return null;
        string s = target.S;
        switch (name)
        {
            case "sub_string":
            {
                long start = args.Count > 0 && args[0].Kind == RhaiKind.Int ? args[0].I : 0;
                long len = args.Count > 1 && args[1].Kind == RhaiKind.Int ? args[1].I : s.Length - start;
                return new StdlibResult { Value = RhaiValue.Str(JsSubstring(s, start, len)) };
            }
            case "split":
            {
                string sep = args.Count > 0 && args[0].IsStringy ? args[0].S : " ";
                if (sep.Length == 0)
                {
                    var chars = new List<RhaiValue>(s.Length);
                    foreach (var unit in s) chars.Add(RhaiValue.Str(unit.ToString()));
                    return new StdlibResult { Value = RhaiValue.Arr(chars) };
                }
                var parts = s.Split(sep);
                return new StdlibResult { Value = RhaiValue.Arr(parts.Select(RhaiValue.Str).ToList()) };
            }
            case "contains":
            {
                string sub = args.Count > 0 && args[0].IsStringy ? args[0].S : "";
                return new StdlibResult { Value = RhaiValue.Bool(s.Contains(sub, StringComparison.Ordinal)) };
            }
            case "starts_with":
            {
                string sub = args.Count > 0 && args[0].IsStringy ? args[0].S : "";
                return new StdlibResult { Value = RhaiValue.Bool(s.StartsWith(sub, StringComparison.Ordinal)) };
            }
            case "ends_with":
            {
                string sub = args.Count > 0 && args[0].IsStringy ? args[0].S : "";
                return new StdlibResult { Value = RhaiValue.Bool(s.EndsWith(sub, StringComparison.Ordinal)) };
            }
            case "replace":
            {
                string from = args.Count > 0 && args[0].IsStringy ? args[0].S : "";
                string to = args.Count > 1 && args[1].IsStringy ? args[1].S : "";
                if (from.Length == 0) return new StdlibResult { Value = RhaiValue.Str(s) };
                return new StdlibResult { Value = RhaiValue.Str(s.Replace(from, to, StringComparison.Ordinal)) };
            }
            case "to_upper": return new StdlibResult { Value = RhaiValue.Str(s.ToUpperInvariant()) };
            case "to_lower": return new StdlibResult { Value = RhaiValue.Str(s.ToLowerInvariant()) };
            case "to_string": return new StdlibResult { Value = RhaiValue.Str(s) };
            case "len": return new StdlibResult { Value = RhaiValue.Int(s.Length) };
            case "trim":
                target.S = s.Trim();
                return new StdlibResult { Value = RhaiValue.Unit };
            case "clear":
                target.S = "";
                return new StdlibResult { Value = RhaiValue.Unit };
            case "pop":
            {
                if (s.Length > 0)
                {
                    string c = s[^1].ToString();
                    target.S = s[..^1];
                    return new StdlibResult { Value = RhaiValue.Char(c) };
                }
                return new StdlibResult { Value = RhaiValue.Unit };
            }
            case "pad":
            {
                long n = args.Count > 0 && args[0].Kind == RhaiKind.Int ? args[0].I : 0;
                char ch = args.Count > 1 && args[1].IsStringy && args[1].S.Length > 0 ? args[1].S[0] : ' ';
                if (n > s.Length && n > RhaiLimits.MaxStringLen)
                    throw new RhaiRuntimeException("string exceeds maximum length");
                // n ≤ MaxStringLen 时 (int) 转换安全；PadRight 替代 O(n²) 的逐字符拼接
                string padded = n > s.Length ? s.PadRight((int)n, ch) : s;
                return new StdlibResult { Value = RhaiValue.Str(padded) };
            }
            default:
                return null;
        }
    }

    /// <summary>JS String.prototype.substring(start, end) 语义：负值钳 0、越界钳长度。</summary>
    public static string JsSubstring(string s, long start, long len)
    {
        long st = Math.Max(0, Math.Min(start, s.Length));
        long en = Math.Max(0, Math.Min(start + len, s.Length));
        if (st > en) (st, en) = (en, st);
        return s.Substring((int)st, (int)(en - st));
    }

    public static StdlibResult? CallArrayMethod(RhaiValue target, string name, IReadOnlyList<RhaiValue> args)
    {
        if (target.Kind != RhaiKind.Array) return null;
        var arr = target.A;
        switch (name)
        {
            case "push":
                if (arr.Count + args.Count > RhaiLimits.MaxArraySize)
                    throw new RhaiRuntimeException("array exceeds maximum size");
                // 存入前 DeepClone：阻断 `a.push(a)` 这类自引用（否则 DeepClone/ToStr 无限递归栈溢出）
                foreach (var a in args) arr.Add(RhaiValues.DeepClone(a));
                return new StdlibResult { Value = RhaiValue.Int(arr.Count) };
            case "pop":
            {
                if (arr.Count > 0)
                {
                    var last = arr[^1];
                    arr.RemoveAt(arr.Count - 1);
                    return new StdlibResult { Value = last };
                }
                return new StdlibResult { Value = RhaiValue.Unit };
            }
            case "shift":
            {
                if (arr.Count > 0)
                {
                    var first = arr[0];
                    arr.RemoveAt(0);
                    return new StdlibResult { Value = first };
                }
                return new StdlibResult { Value = RhaiValue.Unit };
            }
            case "get":
            {
                long i = args.Count > 0 && args[0].Kind == RhaiKind.Int ? args[0].I : -1;
                return new StdlibResult { Value = i >= 0 && i < arr.Count ? arr[(int)i] : RhaiValue.Unit };
            }
            case "set":
            {
                long i = args.Count > 0 && args[0].Kind == RhaiKind.Int ? args[0].I : -1;
                if (i >= 0 && i < arr.Count)
                    arr[(int)i] = RhaiValues.DeepClone(args.Count > 1 ? args[1] : RhaiValue.Unit);
                return new StdlibResult { Value = RhaiValue.Unit };
            }
            case "len": return new StdlibResult { Value = RhaiValue.Int(arr.Count) };
            case "extract":
            {
                long start = args.Count > 0 && args[0].Kind == RhaiKind.Int ? args[0].I : 0;
                long len = args.Count > 1 && args[1].Kind == RhaiKind.Int ? args[1].I : arr.Count - start;
                long st = Math.Max(0, Math.Min(start, arr.Count));
                long en = Math.Max(0, Math.Min(start + len, arr.Count));
                if (st > en) (st, en) = (en, st);
                return new StdlibResult { Value = RhaiValue.Arr(arr.GetRange((int)st, (int)(en - st))) };
            }
            case "reverse":
            {
                var copy = new List<RhaiValue>(arr);
                copy.Reverse();
                return new StdlibResult { Value = RhaiValue.Arr(copy) };
            }
            case "sort":
            {
                var copy = new List<RhaiValue>(arr);
                copy.Sort(CompareRhai);
                return new StdlibResult { Value = RhaiValue.Arr(copy) };
            }
            case "pad":
            {
                long n = args.Count > 0 && args[0].Kind == RhaiKind.Int ? args[0].I : 0;
                var val = args.Count > 1 ? args[1] : RhaiValue.Unit;
                if (n > arr.Count && n > RhaiLimits.MaxArraySize)
                    throw new RhaiRuntimeException("array exceeds maximum size");
                // 先克隆一次再填充：val 为目标数组自身（a.pad(n, a)）时取有限快照，避免自引用
                var fill = RhaiValues.DeepClone(val);
                while (arr.Count < n) arr.Add(fill);
                return new StdlibResult { Value = RhaiValue.Int(arr.Count) };
            }
            case "clear":
                arr.Clear();
                return new StdlibResult { Value = RhaiValue.Unit };
            default:
                return null;
        }
    }

    private static int CompareRhai(RhaiValue a, RhaiValue b)
    {
        if (a.Kind is RhaiKind.Int or RhaiKind.Float && b.Kind is RhaiKind.Int or RhaiKind.Float)
        {
            double da = a.Kind == RhaiKind.Int ? a.I : a.D;
            double db = b.Kind == RhaiKind.Int ? b.I : b.D;
            return da.CompareTo(db);
        }
        if (a.Kind == RhaiKind.Str && b.Kind == RhaiKind.Str)
            return string.CompareOrdinal(a.S, b.S);
        if (a.Kind == RhaiKind.Bool && b.Kind == RhaiKind.Bool)
            return a.B == b.B ? 0 : a.B ? 1 : -1;
        return 0;
    }

    public static StdlibResult? CallMapMethod(RhaiValue target, string name, IReadOnlyList<RhaiValue> args)
    {
        if (target.Kind != RhaiKind.Map) return null;
        var m = target.M;
        switch (name)
        {
            case "keys":
                return new StdlibResult { Value = RhaiValue.Arr(m.OrderedKeys.Select(RhaiValue.Str).ToList()) };
            case "len":
                return new StdlibResult { Value = RhaiValue.Int(m.Count) };
            case "clear":
                m.Clear();
                return new StdlibResult { Value = RhaiValue.Unit };
            default:
                return null;
        }
    }
}
