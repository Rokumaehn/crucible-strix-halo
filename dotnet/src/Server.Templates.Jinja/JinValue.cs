using System.Globalization;
using System.Text;

namespace Server.Templates.Jinja;

// Raised by the raise_exception global (and by malformed templates). The HTTP layer maps it to a
// 400 ApiError, mirroring server/template.py raise_template_error.
public sealed class JinTemplateException(string message) : Exception(message);

// A Jinja undefined value: falsy, prints as the empty string, supports `is undefined` and
// |default, and yields undefined for any further attribute/index access.
public sealed class JinUndefined(string name = "")
{
    public string Name { get; } = name;
}

public sealed class JinList(List<object?> items)
{
    public List<object?> Items { get; } = items;
    public JinList() : this(new List<object?>()) { }
}

public sealed class JinTuple(object?[] items)
{
    public object?[] Items { get; } = items;
}

// Insertion-ordered mapping (Python dict): iteration order and tojson output depend on it.
public sealed class JinDict
{
    private readonly Dictionary<string, object?> _map = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();

    public int Count => _order.Count;
    public IReadOnlyList<string> Keys => _order;
    public bool Has(string key) => _map.ContainsKey(key);
    public bool TryGet(string key, out object? value) => _map.TryGetValue(key, out value);

    public void Set(string key, object? value)
    {
        if (!_map.ContainsKey(key)) _order.Add(key);
        _map[key] = value;
    }

    public IEnumerable<KeyValuePair<string, object?>> Pairs()
    {
        foreach (var key in _order) yield return new(key, _map[key]);
    }
}

public sealed class JinNamespace
{
    private readonly Dictionary<string, object?> _attrs = new(StringComparer.Ordinal);
    public bool TryGet(string name, out object? value) => _attrs.TryGetValue(name, out value);
    public void Set(string name, object? value) => _attrs[name] = value;
}

// A callable value: a global (raise_exception, namespace), a bound string method, or any builtin.
public sealed class JinCallable(Func<object?[], IReadOnlyDictionary<string, object?>, object?> invoke, string name = "")
{
    public string Name { get; } = name;
    public object? Invoke(object?[] args, IReadOnlyDictionary<string, object?> kwargs) => invoke(args, kwargs);
}

// The loop object exposed as `loop` inside a for body.
public sealed class JinLoop(int length, int index0, object? prev, object? next)
{
    public int Length { get; } = length;
    public int Index0 { get; } = index0;
    public object? Prev { get; } = prev;
    public object? Next { get; } = next;

    public bool TryGet(string name, out object? value)
    {
        switch (name)
        {
            case "index0": value = (long)Index0; return true;
            case "index": value = (long)(Index0 + 1); return true;
            case "first": value = Index0 == 0; return true;
            case "last": value = Index0 == Length - 1; return true;
            case "length": value = (long)Length; return true;
            case "revindex": value = (long)(Length - Index0); return true;
            case "revindex0": value = (long)(Length - Index0 - 1); return true;
            case "previtem": value = Prev; return true;
            case "nextitem": value = Next; return true;
            default: value = null; return false;
        }
    }
}

// Python/Jinja value semantics over the runtime object graph.
public static class JinOps
{
    public static bool IsUndefined(object? v) => v is JinUndefined;

    public static bool Truthy(object? v) => v switch
    {
        null => false,
        JinUndefined => false,
        bool b => b,
        long l => l != 0,
        double d => d != 0,
        string s => s.Length > 0,
        JinList list => list.Items.Count > 0,
        JinTuple tuple => tuple.Items.Length > 0,
        JinDict dict => dict.Count > 0,
        _ => true,
    };

    private static bool IsNumber(object? v) => v is bool or long or double;

    private static double AsDouble(object? v) => v switch
    {
        bool b => b ? 1 : 0,
        long l => l,
        double d => d,
        _ => throw new InvalidOperationException("not a number"),
    };

    // Python str() for the values this template can print.
    public static string ToStr(object? v) => v switch
    {
        null => "None",
        JinUndefined => "",
        bool b => b ? "True" : "False",
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => FormatFloat(d),
        string s => s,
        JinList list => "[" + string.Join(", ", list.Items.Select(ToRepr)) + "]",
        JinTuple tuple => "(" + string.Join(", ", tuple.Items.Select(ToRepr)) +
                           (tuple.Items.Length == 1 ? ",)" : ")"),
        JinDict dict => "{" + string.Join(", ", dict.Pairs().Select(p => ToRepr(p.Key) + ": " + ToRepr(p.Value))) + "}",
        JinCallable f => $"<function {f.Name}>",
        _ => v.ToString() ?? "",
    };

    // str() used by `~` and by output: undefined renders as the empty string.
    public static string ToStrSoft(object? v) => v is JinUndefined ? "" : ToStr(v);

    private static string ToRepr(object? v) => v switch
    {
        string s => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'",
        bool b => b ? "True" : "False",
        null => "None",
        _ => ToStr(v),
    };

    private static string FormatFloat(double d)
    {
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('e') || text.Contains("NaN") || text.Contains("Infinity")
            ? text : text + ".0";
    }

    public static bool Equal(object? a, object? b)
    {
        if (a is JinUndefined || b is JinUndefined) return ReferenceEquals(a, b);
        if (a is null || b is null) return a is null && b is null;
        if (IsNumber(a) && IsNumber(b)) return AsDouble(a) == AsDouble(b);
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.Ordinal);
        if (a is JinList la && b is JinList lb) return SequenceEqual(la.Items, lb.Items);
        if (a is JinTuple ta && b is JinTuple tb) return SequenceEqual(ta.Items, tb.Items);
        if (a is JinDict da && b is JinDict db)
        {
            if (da.Count != db.Count) return false;
            foreach (var (k, v) in da.Pairs())
                if (!db.TryGet(k, out var other) || !Equal(v, other)) return false;
            return true;
        }
        return ReferenceEquals(a, b);
    }

    private static bool SequenceEqual(IReadOnlyList<object?> a, IReadOnlyList<object?> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++) if (!Equal(a[i], b[i])) return false;
        return true;
    }

    public static int Compare(object? a, object? b)
    {
        if (IsNumber(a) && IsNumber(b)) return AsDouble(a).CompareTo(AsDouble(b));
        if (a is string sa && b is string sb) return string.CompareOrdinal(sa, sb);
        throw new InvalidOperationException("unsupported comparison");
    }

    public static long Length(object? v) => v switch
    {
        string s => s.Length,
        JinList list => list.Items.Count,
        JinTuple tuple => tuple.Items.Length,
        JinDict dict => dict.Count,
        _ => throw new InvalidOperationException("object has no length"),
    };

    public static IEnumerable<object?> Iterate(object? v) => v switch
    {
        JinList list => list.Items,
        JinTuple tuple => tuple.Items,
        JinDict dict => dict.Keys.Cast<object?>(),
        string s => s.Select(c => (object?)c.ToString()),
        _ => throw new InvalidOperationException("object is not iterable"),
    };

    public static bool IsIterable(object? v) =>
        v is JinList or JinTuple or JinDict or string;

    public static bool Contains(object? container, object? item) => container switch
    {
        JinDict dict => item is string key && dict.Has(key),
        JinList list => list.Items.Any(e => Equal(e, item)),
        JinTuple tuple => tuple.Items.Any(e => Equal(e, item)),
        string s when item is string sub => s.Contains(sub, StringComparison.Ordinal),
        _ => false,
    };

    public static object? GetItem(object? obj, object? key)
    {
        switch (obj)
        {
            case JinUndefined:
                return obj;
            case JinDict dict when key is string k:
                return dict.TryGet(k, out var v) ? v : new JinUndefined(k);
            case JinList list when key is long li:
                {
                    var i = li < 0 ? list.Items.Count + li : li;
                    return i >= 0 && i < list.Items.Count ? list.Items[(int)i] : new JinUndefined();
                }
            case JinTuple tuple when key is long ti:
                {
                    var i = ti < 0 ? tuple.Items.Length + ti : ti;
                    return i >= 0 && i < tuple.Items.Length ? tuple.Items[(int)i] : new JinUndefined();
                }
            case string s when key is long si:
                {
                    var i = si < 0 ? s.Length + si : si;
                    return i >= 0 && i < s.Length ? s[(int)i].ToString() : new JinUndefined();
                }
            default:
                return new JinUndefined();
        }
    }

    public static object? GetAttr(object? obj, string name) => obj switch
    {
        JinUndefined => obj,
        JinNamespace ns => ns.TryGet(name, out var nv) ? nv : new JinUndefined(name),
        JinLoop loop => loop.TryGet(name, out var lv) ? lv : new JinUndefined(name),
        JinDict dict => dict.TryGet(name, out var dv) ? dv : new JinUndefined(name),
        string s => StringMethod(s, name),
        _ => new JinUndefined(name),
    };

    public static object? Slice(object? obj, object? start, object? stop, object? step)
    {
        var st = step is long sl ? (int)sl : 1;
        if (st == 0) throw new InvalidOperationException("slice step cannot be zero");
        var seq = obj switch
        {
            JinList list => list.Items,
            JinTuple tuple => tuple.Items.ToList(),
            string s => s.Select(c => (object?)c.ToString()).ToList(),
            _ => null,
        };
        if (seq is null) throw new InvalidOperationException("not sliceable");
        var n = seq.Count;
        var (lo, hi) = SliceIndices(start, stop, st, n);
        var result = new List<object?>();
        if (st > 0) for (var i = lo; i < hi; i += st) result.Add(seq[i]);
        else for (var i = lo; i > hi; i += st) result.Add(seq[i]);
        return obj switch
        {
            JinList => new JinList(result),
            JinTuple => new JinTuple(result.ToArray()),
            _ => new string(result.SelectMany(x => (string)x!).ToArray()),
        };
    }

    // Python slice.indices(n): normalize start/stop (with negatives) and clamp to the range.
    private static (int lo, int hi) SliceIndices(object? start, object? stop, int step, int n)
    {
        int Norm(long x) => (int)(x < 0 ? x + n : x);
        if (step > 0)
        {
            var lo = start is long s0 ? Math.Clamp(Norm(s0), 0, n) : 0;
            var hi = stop is long t0 ? Math.Clamp(Norm(t0), 0, n) : n;
            return (lo, hi);
        }
        else
        {
            var lo = start is long s1 ? Math.Clamp(Norm(s1), -1, n - 1) : n - 1;
            var hi = stop is long t1 ? Math.Clamp(Norm(t1), -1, n - 1) : -1;
            return (lo, hi);
        }
    }

    public static object? Add(object? a, object? b)
    {
        if (a is string sa && b is string sb) return sa + sb;
        if (a is JinList la && b is JinList lb) return new JinList([.. la.Items, .. lb.Items]);
        if (a is JinTuple ta && b is JinTuple tb) return new JinTuple([.. ta.Items, .. tb.Items]);
        if (IsNumber(a) && IsNumber(b)) return Num(a, b, (x, y) => x + y);
        throw new InvalidOperationException("unsupported operand type(s) for +");
    }

    public static object? Sub(object? a, object? b)
    {
        if (IsNumber(a) && IsNumber(b)) return Num(a, b, (x, y) => x - y);
        throw new InvalidOperationException("unsupported operand type(s) for -");
    }

    public static object? Mul(object? a, object? b)
    {
        if (a is string sa && b is long lb) return string.Concat(Enumerable.Repeat(sa, (int)Math.Max(0, lb)));
        if (a is long la && b is string sb) return string.Concat(Enumerable.Repeat(sb, (int)Math.Max(0, la)));
        if (a is JinList list && b is long n) return new JinList(Enumerable.Repeat(0, (int)Math.Max(0, n)).SelectMany(_ => list.Items).ToList());
        if (IsNumber(a) && IsNumber(b)) return Num(a, b, (x, y) => x * y);
        throw new InvalidOperationException("unsupported operand type(s) for *");
    }

    public static object? FloorDiv(object? a, object? b)
    {
        if (IsNumber(a) && IsNumber(b))
        {
            var r = Math.Floor(AsDouble(a) / AsDouble(b));
            return IsInt(a) && IsInt(b) ? (long)r : r;
        }
        throw new InvalidOperationException("unsupported operand type(s) for //");
    }

    public static object? Div(object? a, object? b)
    {
        if (IsNumber(a) && IsNumber(b)) return AsDouble(a) / AsDouble(b);
        throw new InvalidOperationException("unsupported operand type(s) for /");
    }

    public static object? Mod(object? a, object? b)
    {
        if (a is string fmt) return FormatPercent(fmt, b);
        if (IsNumber(a) && IsNumber(b))
        {
            var r = AsDouble(a) % AsDouble(b);
            return IsInt(a) && IsInt(b) ? (long)r : r;
        }
        throw new InvalidOperationException("unsupported operand type(s) for %");
    }

    private static object FormatPercent(string fmt, object? arg)
    {
        var args = arg is JinTuple t ? t.Items : [arg];
        var sb = new StringBuilder();
        var ai = 0;
        for (var i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] == '%' && i + 1 < fmt.Length && fmt[i + 1] == 's')
            {
                sb.Append(ToStr(args[ai++]));
                i++;
            }
            else if (fmt[i] == '%' && i + 1 < fmt.Length && fmt[i + 1] == 'd')
            {
                sb.Append(Convert.ToInt64(AsDouble(args[ai++])).ToString(CultureInfo.InvariantCulture));
                i++;
            }
            else sb.Append(fmt[i]);
        }
        return sb.ToString();
    }

    public static object? Neg(object? a)
    {
        if (a is bool b) return -(long)(b ? 1 : 0);
        if (a is long l) return -l;
        if (a is double d) return -d;
        throw new InvalidOperationException("bad operand type for unary -");
    }

    private static bool IsInt(object? v) => v is bool or long;

    private static object Num(object? a, object? b, Func<double, double, double> op)
    {
        var r = op(AsDouble(a), AsDouble(b));
        if (IsInt(a) && IsInt(b))
        {
            var asLong = (long)r;
            if (asLong == r) return asLong;
        }
        return r;
    }

    private static JinCallable? StringMethod(string s, string name) => name switch
    {
        "startswith" => new JinCallable((a, _) => a.Length > 0 && a[0] is string p && s.StartsWith(p, StringComparison.Ordinal), name),
        "endswith" => new JinCallable((a, _) => a.Length > 0 && a[0] is string p && s.EndsWith(p, StringComparison.Ordinal), name),
        "strip" => new JinCallable((a, _) => a.Length > 0 && a[0] is string c ? s.Trim(c.ToCharArray()) : s.Trim(), name),
        "lstrip" => new JinCallable((_, _) => s.TrimStart(), name),
        "rstrip" => new JinCallable((_, _) => s.TrimEnd(), name),
        "upper" => new JinCallable((_, _) => s.ToUpperInvariant(), name),
        "lower" => new JinCallable((_, _) => s.ToLowerInvariant(), name),
        "title" => new JinCallable((_, _) => ToTitleCase(s), name),
        "capitalize" => new JinCallable((_, _) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant(), name),
        "find" => new JinCallable((a, _) => (long)(a.Length > 0 && a[0] is string p ? s.IndexOf(p, StringComparison.Ordinal) : -1), name),
        "replace" => new JinCallable((a, _) => a.Length >= 2 && a[0] is string o && a[1] is string r ? s.Replace(o, r) : s, name),
        "join" => new JinCallable((a, _) => a.Length > 0 ? string.Concat(Iterate(a[0]).Select(ToStrSoft)) : s, name),
        _ => null,
    };

    private static string ToTitleCase(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s.ToLowerInvariant(), "(^|\\s)(\\p{L})",
            m => m.Groups[1].Value + char.ToUpperInvariant(m.Groups[2].Value[0]));
}
