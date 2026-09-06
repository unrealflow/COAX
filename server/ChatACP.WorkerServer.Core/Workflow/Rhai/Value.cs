// value.cs — Rhai runtime value types for the ChatACP Rhai subset interpreter.
// Port of src/acp-module/workers/rhai/value.ts.
// RhaiValue is a tagged class covering: unit, int, float, bool, string, char,
// array, map, fn. RhaiMap preserves insertion order (dict + ordered key list,
// mirroring the TS `__orderedKeys` mechanism).

using System.Text;

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public enum RhaiKind { Unit, Int, Float, Bool, Str, Char, Array, Map, Fn }

public sealed class RhaiMap
{
    private readonly Dictionary<string, RhaiValue> _dict = new();
    private readonly List<string> _orderedKeys = new();

    public int Count => _dict.Count;
    public IReadOnlyList<string> OrderedKeys => _orderedKeys;

    public bool Has(string key) => _dict.ContainsKey(key);
    public RhaiValue? Get(string key) => _dict.TryGetValue(key, out var v) ? v : null;

    public void Set(string key, RhaiValue val)
    {
        if (!_dict.ContainsKey(key)) _orderedKeys.Add(key);
        _dict[key] = val;
    }

    public bool Delete(string key)
    {
        if (_dict.Remove(key))
        {
            _orderedKeys.Remove(key);
            return true;
        }
        return false;
    }

    public void Clear()
    {
        _dict.Clear();
        _orderedKeys.Clear();
    }
}

public sealed class RhaiFn
{
    public string? Name;
    public IReadOnlyList<string> Params = [];
    public Block Body = Block.Empty;
    public RhaiValues.RhaiScope? Closure;
    public bool IsHost;
    public Func<RhaiValue[], CancellationToken, Task<RhaiValue>>? HostCall;
}

public sealed class RhaiValue
{
    public RhaiKind Kind { get; }
    public long I { get; }              // int
    public double D { get; }            // float
    public bool B { get; }              // bool
    public string S { get; set; }       // string / char（trim/clear/pop 原地变异）
    public List<RhaiValue> A { get; }   // array
    public RhaiMap M { get; }           // map
    public RhaiFn F { get; }            // fn

    private RhaiValue(RhaiKind kind, long i = 0, double d = 0, bool b = false, string? s = null,
        List<RhaiValue>? a = null, RhaiMap? m = null, RhaiFn? f = null)
    {
        Kind = kind; I = i; D = d; B = b;
        S = s ?? ""; A = a ?? []; M = m ?? new RhaiMap(); F = f ?? new RhaiFn();
    }

    public static readonly RhaiValue Unit = new(RhaiKind.Unit);

    public static RhaiValue Int(long v) =>
        new(RhaiKind.Int, i: v);
    public static RhaiValue Float(double v) => new(RhaiKind.Float, d: v);
    public static RhaiValue Bool(bool v) => new(RhaiKind.Bool, b: v);
    public static RhaiValue Str(string v) => new(RhaiKind.Str, s: v);
    public static RhaiValue Char(string v) => new(RhaiKind.Char, s: v);
    public static RhaiValue Arr(List<RhaiValue> v) => new(RhaiKind.Array, a: v);
    public static RhaiValue Map(RhaiMap m) => new(RhaiKind.Map, m: m);
    public static RhaiValue Fn(RhaiFn f) => new(RhaiKind.Fn, f: f);

    /// <summary>intVal(n)：非整数值自动落为 float（TS intVal 同构）。</summary>
    public static RhaiValue FromNumber(double d) =>
        d == Math.Floor(d) && !double.IsInfinity(d) &&
        d >= long.MinValue && d <= long.MaxValue
            ? Int((long)d)
            : Float(d);

    public bool IsStringy => Kind is RhaiKind.Str or RhaiKind.Char;
}

public static class RhaiValues
{
    public static bool IsTruthy(RhaiValue v) => v.Kind switch
    {
        RhaiKind.Unit => false,
        RhaiKind.Bool => v.B,
        RhaiKind.Int => v.I != 0,
        RhaiKind.Float => v.D != 0,
        RhaiKind.Str or RhaiKind.Char => v.S.Length > 0,
        RhaiKind.Array => v.A.Count > 0,
        RhaiKind.Map => v.M.Count > 0,
        RhaiKind.Fn => true,
        _ => false,
    };

    public static bool RhaiEquals(RhaiValue a, RhaiValue b, int depth = 0)
    {
        if (depth > RhaiLimits.MaxValueDepth)
            throw new RhaiRuntimeException("value nesting exceeds maximum depth");
        if (a.Kind != b.Kind)
        {
            if (a.Kind is RhaiKind.Int or RhaiKind.Float && b.Kind is RhaiKind.Int or RhaiKind.Float)
                return a.Kind == RhaiKind.Int ? a.I == b.D : a.D == b.I;
            return false;
        }
        switch (a.Kind)
        {
            case RhaiKind.Unit: return true;
            case RhaiKind.Int: return a.I == b.I;
            case RhaiKind.Float: return a.D == b.D;
            case RhaiKind.Bool: return a.B == b.B;
            case RhaiKind.Str or RhaiKind.Char: return a.S == b.S;
            case RhaiKind.Array:
                if (a.A.Count != b.A.Count) return false;
                for (int i = 0; i < a.A.Count; i++)
                    if (!RhaiEquals(a.A[i], b.A[i], depth + 1)) return false;
                return true;
            case RhaiKind.Map:
                if (a.M.Count != b.M.Count) return false;
                foreach (var k in a.M.OrderedKeys)
                {
                    var bv = b.M.Get(k);
                    if (bv is null) return false;
                    if (!RhaiEquals(a.M.Get(k)!, bv, depth + 1)) return false;
                }
                return true;
            case RhaiKind.Fn: return ReferenceEquals(a.F, b.F);
            default: return false;
        }
    }

    public static RhaiValue DeepClone(RhaiValue v, int depth = 0)
    {
        if (depth > RhaiLimits.MaxValueDepth)
            throw new RhaiRuntimeException("value nesting exceeds maximum depth");
        switch (v.Kind)
        {
            case RhaiKind.Array:
                var list = new List<RhaiValue>(v.A.Count);
                foreach (var el in v.A) list.Add(DeepClone(el, depth + 1));
                return RhaiValue.Arr(list);
            case RhaiKind.Map:
                var nm = new RhaiMap();
                foreach (var k in v.M.OrderedKeys) nm.Set(k, DeepClone(v.M.Get(k)!, depth + 1));
                return RhaiValue.Map(nm);
            case RhaiKind.Fn:
                var cloned = new RhaiFn
                {
                    Name = v.F.Name,
                    Params = new List<string>(v.F.Params),
                    Body = v.F.Body,
                    Closure = v.F.Closure is null ? null : CloneScope(v.F.Closure),
                    IsHost = v.F.IsHost,
                    HostCall = v.F.HostCall,
                };
                return RhaiValue.Fn(cloned);
            default:
                return v; // 不可变标量共享
        }
    }

    // ── scope ──────────────────────────────────────────────────

    public sealed class RhaiScope(RhaiScope? parent = null)
    {
        public Dictionary<string, RhaiValue> Vars = new();
        public HashSet<string> Consts = new();
        public RhaiScope? Parent = parent;
    }

    public static RhaiScope NewScope(RhaiScope? parent = null) => new(parent);

    public static RhaiValue? ScopeGet(RhaiScope scope, string name)
    {
        var s = scope;
        while (s is not null)
        {
            if (s.Vars.TryGetValue(name, out var v)) return v;
            s = s.Parent!;
        }
        return null;
    }

    public static bool ScopeSet(RhaiScope scope, string name, RhaiValue val)
    {
        var s = scope;
        while (s is not null)
        {
            if (s.Vars.ContainsKey(name))
            {
                if (s.Consts.Contains(name)) return false;
                s.Vars[name] = val;
                return true;
            }
            s = s.Parent!;
        }
        return false;
    }

    public static void ScopeDeclare(RhaiScope scope, string name, RhaiValue val, bool isConst = false)
    {
        scope.Vars[name] = val;
        if (isConst) scope.Consts.Add(name);
    }

    private static RhaiScope CloneScope(RhaiScope scope)
    {
        var cloned = NewScope(scope.Parent is null ? null : CloneScope(scope.Parent));
        foreach (var (k, v) in scope.Vars) cloned.Vars[k] = DeepClone(v);
        foreach (var c in scope.Consts) cloned.Consts.Add(c);
        return cloned;
    }

    // ── to_string for tests/debug ──────────────────────────────

    public static string Inspect(RhaiValue v)
    {
        var sb = new StringBuilder();
        AppendInspect(sb, v);
        return sb.ToString();
    }

    private static void AppendInspect(StringBuilder sb, RhaiValue v)
    {
        switch (v.Kind)
        {
            case RhaiKind.Unit: sb.Append("unit"); break;
            case RhaiKind.Int: sb.Append(v.I); break;
            case RhaiKind.Float: sb.Append(v.D); break;
            case RhaiKind.Bool: sb.Append(v.B ? "true" : "false"); break;
            case RhaiKind.Str or RhaiKind.Char: sb.Append(v.S); break;
            case RhaiKind.Array:
                sb.Append('[');
                for (int i = 0; i < v.A.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    AppendInspect(sb, v.A[i]);
                }
                sb.Append(']');
                break;
            case RhaiKind.Map:
                sb.Append("#{");
                bool first = true;
                foreach (var k in v.M.OrderedKeys)
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    sb.Append(k).Append(": ");
                    AppendInspect(sb, v.M.Get(k)!);
                }
                sb.Append('}');
                break;
            case RhaiKind.Fn: sb.Append(v.F.Name is null ? "Fn" : $"Fn({v.F.Name})"); break;
        }
    }
}
