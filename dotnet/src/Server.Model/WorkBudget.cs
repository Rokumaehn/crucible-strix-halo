using System.Runtime.CompilerServices;
using System.Text;

namespace Server.Model;

// Bounds schema work and keeps caches local to one request or model output (server/schema_limits.py).
public sealed class WorkBudget
{
    public const int MaxWork = 16384;
    public const int MaxDepth = 64;
    public const int MaxNodes = 4096;
    public const int MaxBytes = 128 * 1024;
    public const int MaxReferences = 512;
    public const int MaxReferenceChain = 32;

    private int _remaining = MaxWork;
    private int _nodes;
    private int _bytes;
    private int _references;
    private int _instance;
    private readonly Dictionary<string, Dictionary<MemoKey, MemoEntry>> _caches = new(StringComparer.Ordinal)
    {
        ["schema"] = [],
        ["types"] = [],
        ["matches"] = [],
    };
    private readonly HashSet<(string Kind, MemoKey Key)> _active = [];
    private readonly List<Frame> _frames = [];

    public void Visit(int depth = 0)
    {
        if (depth > MaxDepth) throw new ValueError("schema nesting exceeds 64 levels");
        if (--_remaining < 0) throw new ValueError("schema work budget exceeded");
        foreach (var frame in _frames) frame.Max = Math.Max(frame.Max, depth);
    }

    // Mirrors WorkBudget.memo: charge work for the subtree, serve repeats from the per-kind cache, and
    // refuse re-entrant (cyclic) keys. Height records how deep compute() went so a cache hit can charge
    // the same work it cost to produce.
    public T Memo<T>(string kind, MemoKey key, int depth, Func<T> compute)
    {
        Visit(depth);
        var cache = _caches[kind];
        if (cache.TryGetValue(key, out var entry))
        {
            Visit(depth + entry.Height);
            return (T)entry.Result!;
        }
        var active = (kind, key);
        if (!_active.Add(active)) throw new ValueError("cyclic schema references are not supported");
        var frame = new Frame { Start = depth, Max = depth };
        _frames.Add(frame);
        try
        {
            var result = compute();
            cache[key] = new MemoEntry(result, frame.Max - depth);
            return result;
        }
        finally
        {
            _frames.RemoveAt(_frames.Count - 1);
            _active.Remove(active);
        }
    }

    // Separate parser calls can reuse scalar identities, so matches keys off a scope counter and path.
    public int NewInstance() => ++_instance;

    public void Inspect(object? schema)
    {
        var pending = new List<(object? Value, int Depth)> { (schema, 0) };
        while (pending.Count > 0)
        {
            var (value, depth) = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            Visit(depth);
            _nodes++;
            if (_nodes > MaxNodes) throw new ValueError("schema node limit exceeded");
            var children = value is Dictionary<string, object?> d ? 2 * d.Count : value is List<object?> l ? l.Count : 0;
            if (_nodes + pending.Count + children > MaxNodes) throw new ValueError("schema node limit exceeded");
            if (value is Dictionary<string, object?> dict)
            {
                if (dict.ContainsKey("$ref"))
                {
                    _references++;
                    if (_references > MaxReferences) throw new ValueError("schema reference limit exceeded");
                }
                foreach (var pair in dict)
                {
                    pending.Add((pair.Key, depth + 1));
                    pending.Add((pair.Value, depth + 1));
                }
            }
            else if (value is List<object?> list)
            {
                foreach (var item in list) pending.Add((item, depth + 1));
            }
        }
        _bytes += Encoding.UTF8.GetByteCount(JsonRender.ToText(schema));
        if (_bytes > MaxBytes) throw new ValueError("schema text exceeds the shared 128 KiB limit");
    }

    private readonly record struct MemoEntry(object? Result, int Height);

    private sealed class Frame
    {
        public int Start;
        public int Max;
    }
}

// A memo cache key. Root and schema are compared by reference (mirroring Python's id()); scope and path
// by value. Path elements are property-name strings or array-index longs; null path means types/check_schema.
public readonly struct MemoKey : IEquatable<MemoKey>
{
    public readonly object? Root;
    public readonly object? Schema;
    public readonly int Scope;
    public readonly IReadOnlyList<object?>? Path;

    public MemoKey(object? root, object? schema, int scope = 0, IReadOnlyList<object?>? path = null)
    {
        Root = root;
        Schema = schema;
        Scope = scope;
        Path = path;
    }

    public bool Equals(MemoKey other) =>
        ReferenceEquals(Root, other.Root) && ReferenceEquals(Schema, other.Schema) &&
        Scope == other.Scope && PathsEqual(Path, other.Path);

    public override bool Equals(object? obj) => obj is MemoKey key && Equals(key);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Root is null ? 0 : RuntimeHelpers.GetHashCode(Root));
        hash.Add(Schema is null ? 0 : RuntimeHelpers.GetHashCode(Schema));
        hash.Add(Scope);
        if (Path is not null)
        {
            hash.Add(Path.Count);
            foreach (var part in Path)
                hash.Add(part is string s ? StringComparer.Ordinal.GetHashCode(s) : part is long l ? l.GetHashCode() : 0);
        }
        return hash.ToHashCode();
    }

    private static bool PathsEqual(IReadOnlyList<object?>? left, IReadOnlyList<object?>? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
            if (!PartsEqual(left[i], right[i])) return false;
        return true;
    }

    private static bool PartsEqual(object? left, object? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (left is string ls) return right is string rs && string.Equals(ls, rs, StringComparison.Ordinal);
        if (left is long ll) return right is long rl && ll == rl;
        return false;
    }
}