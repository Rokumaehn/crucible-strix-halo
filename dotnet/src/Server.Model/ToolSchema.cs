namespace Server.Model;

// Validates common tool argument schema rules without an extra dependency (server/tool_schema.py).
// Schemas and values use the object? convention from JsonValue.cs: a schema is a bool (allow/deny all) or a
// Dictionary<string, object?>; integers are long, floats double. category() reuses JsonValue.Category.
public static class ToolSchema
{
    private static readonly HashSet<string> SupportedTypes =
        new(StringComparer.Ordinal) { "string", "integer", "number", "boolean", "object", "array", "null" };

    // Follows local "#/..." $ref chains to the schema they name, bounding the chain at 32 links.
    public static object? Resolve(object? schema, object? root, WorkBudget budget, int depth = 0)
    {
        budget.Visit();
        if (depth > WorkBudget.MaxReferenceChain) throw new ValueError("schema reference chain exceeds 32 levels");
        if (schema is Dictionary<string, object?> dict && dict.ContainsKey("$ref"))
        {
            if (dict["$ref"] is not string r || !r.StartsWith("#/", StringComparison.Ordinal))
                throw new ValueError("only local JSON schema references are supported");
            object? target = root;
            foreach (var part in r[2..].Split('/'))
            {
                budget.Visit();
                var key = part.Replace("~1", "/").Replace("~0", "~");
                if (target is not Dictionary<string, object?> node || !node.ContainsKey(key))
                    throw new ValueError("a local schema reference is missing");
                target = node[key];
            }
            return Resolve(target, root, budget, depth + 1);
        }
        return schema;
    }

    // The set of JSON types a schema declares (empty when unconstrained). Cached per (root, schema) identity.
    public static HashSet<string> Types(object? schema, object? root, WorkBudget budget, int depth = 0)
    {
        var key = new MemoKey(root, schema);
        var cached = budget.Memo("types", key, depth, () => SchemaTypes(schema, root, depth, budget));
        return new HashSet<string>(cached, StringComparer.Ordinal);
    }

    private static HashSet<string> SchemaTypes(object? schema, object? root, int depth, WorkBudget budget)
    {
        schema = Resolve(schema, root, budget);
        if (schema is not Dictionary<string, object?> dict) return new HashSet<string>(StringComparer.Ordinal);
        if (dict.TryGetValue("type", out var declared) && declared is not null)
        {
            var choices = declared is List<object?> dl ? dl : new List<object?> { declared };
            foreach (var item in choices)
                if (item is not string s || !SupportedTypes.Contains(s))
                    throw new ValueError("unsupported JSON schema type");
            return new HashSet<string>(choices.OfType<string>(), StringComparer.Ordinal);
        }
        List<object?>? branches = null;
        if (dict.ContainsKey("anyOf")) branches = dict["anyOf"] as List<object?>;
        else if (dict.ContainsKey("oneOf")) branches = dict["oneOf"] as List<object?>;
        if (branches is { Count: > 0 })
        {
            // A branch without a type (true, {}, a const) takes any type: then so does the whole anyOf.
            var found = branches.Select(b => Types(b, root, budget, depth + 1)).ToList();
            if (found.Any(f => f.Count == 0)) return new HashSet<string>(StringComparer.Ordinal);
            var union = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in found) union.UnionWith(f);
            return union;
        }
        if (dict.ContainsKey("properties")) return new HashSet<string>(StringComparer.Ordinal) { "object" };
        return new HashSet<string>(StringComparer.Ordinal);
    }

    // Validates one schema node and everything it references, memoised so shared/cyclic subschemas run once.
    public static void CheckSchema(object? schema, object? root, WorkBudget budget, int depth = 0)
    {
        var key = new MemoKey(root, schema);
        budget.Memo("schema", key, depth, () =>
        {
            ValidateSchemaNode(schema, root, depth, budget);
            return 0;
        });
    }

    private static void ValidateSchemaNode(object? schema, object? root, int depth, WorkBudget budget)
    {
        if (schema is bool) return;
        if (schema is not Dictionary<string, object?> dict) throw new ValueError("a schema must be an object or boolean");
        Types(schema, root, budget); // validates the declared type(s)
        var resolved = Resolve(schema, root, budget);
        if (!ReferenceEquals(resolved, schema)) CheckSchema(resolved, root, budget, depth + 1);

        var required = dict.TryGetValue("required", out var req) ? req : new List<object?>();
        if (required is not List<object?> reqList || reqList.Any(k => k is not string))
            throw new ValueError("schema required must be a list of names");
        var properties = dict.TryGetValue("properties", out var props) ? props : new Dictionary<string, object?>();
        if (properties is not Dictionary<string, object?> propDict) throw new ValueError("schema properties must be an object");

        var children = new List<object?>(propDict.Values);
        foreach (var defKey in new[] { "$defs", "definitions" })
            if (dict.ContainsKey(defKey))
            {
                if (dict[defKey] is not Dictionary<string, object?> defDict) throw new ValueError("schema definitions must be an object");
                children.AddRange(defDict.Values);
            }
        foreach (var altKey in new[] { "anyOf", "oneOf", "allOf" })
            if (dict.ContainsKey(altKey))
            {
                if (dict[altKey] is not List<object?> altList || altList.Count == 0) throw new ValueError("schema alternatives must be nonempty lists");
                children.AddRange(altList);
            }
        foreach (var singleKey in new[] { "additionalProperties", "not", "additionalItems" })
            if (dict.ContainsKey(singleKey)) children.Add(dict[singleKey]);
        if (dict.ContainsKey("items"))
        {
            if (dict["items"] is List<object?> itemList) children.AddRange(itemList);
            else children.Add(dict["items"]);
        }
        foreach (var child in children) CheckSchema(child, root, budget, depth + 1);

        foreach (var numKey in new[] { "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum" })
            if (dict.ContainsKey(numKey) && !(dict[numKey] is long or double))
                throw new ValueError("schema numeric bounds must be numbers");
        foreach (var sizeKey in new[] { "minItems", "maxItems", "minLength", "maxLength", "minProperties", "maxProperties" })
            if (dict.ContainsKey(sizeKey) && !(dict[sizeKey] is long sizeLong && sizeLong >= 0))
                throw new ValueError("schema size bounds must be nonnegative integers");
        if (dict.ContainsKey("enum") && (dict["enum"] is not List<object?> enumList || enumList.Count == 0))
            throw new ValueError("schema enum must be a nonempty list");
    }

    // Whether a value satisfies a schema. scope identifies the parser call and path the position within it,
    // so the matches cache never conflates two occurrences of the same subschema.
    public static bool Matches(object? value, object? schema, object? root, WorkBudget budget,
        int depth = 0, int? scope = null, IReadOnlyList<object?>? path = null)
    {
        scope ??= budget.NewInstance();
        var keyPath = path ?? (IReadOnlyList<object?>)Array.Empty<object?>();
        var key = new MemoKey(root, schema, scope.Value, keyPath);
        return budget.Memo("matches", key, depth, () => MatchSchemaNode(value, schema, root, depth, budget, scope.Value, keyPath));
    }

    private static bool MatchSchemaNode(object? value, object? schema, object? root, int depth, WorkBudget budget, int scope, IReadOnlyList<object?> path)
    {
        schema = Resolve(schema, root, budget);
        if (schema is bool b) return b;
        if (schema is not Dictionary<string, object?> dict) throw new ValueError("a schema must be an object or boolean");
        var declared = Types(schema, root, budget);
        var actual = JsonValue.Category(value);
        if (declared.Count > 0 && !declared.Contains(actual) && !(actual == "integer" && declared.Contains("number"))) return false;
        if (dict.ContainsKey("enum"))
        {
            var enumList = dict["enum"] as List<object?>;
            if (enumList == null || !enumList.Any(item => SameJson(value, item, budget, depth))) return false;
        }
        if (dict.ContainsKey("const") && !SameJson(value, dict["const"], budget, depth)) return false;
        if (dict.ContainsKey("anyOf"))
        {
            var parts = dict["anyOf"] as List<object?>;
            if (parts != null && !parts.Any(p => Matches(value, p, root, budget, depth + 1, scope, path))) return false;
        }
        if (dict.ContainsKey("allOf"))
        {
            var parts = dict["allOf"] as List<object?>;
            if (parts != null && !parts.All(p => Matches(value, p, root, budget, depth + 1, scope, path))) return false;
        }
        if (dict.ContainsKey("oneOf"))
        {
            var parts = dict["oneOf"] as List<object?>;
            if (parts != null && parts.Count(p => Matches(value, p, root, budget, depth + 1, scope, path)) != 1) return false;
        }
        if (dict.ContainsKey("not") && Matches(value, dict["not"], root, budget, depth + 1, scope, path)) return false;
        if (value is Dictionary<string, object?> vd) return ObjectMatches(vd, dict, root, depth, budget, scope, path);
        if (value is List<object?> vl) return ArrayMatches(vl, dict, root, depth, budget, scope, path);
        if (value is string vs) return StringMatches(vs, dict);
        if (value is long or double) return NumberMatches(value, dict);
        return true;
    }

    private static bool ObjectMatches(Dictionary<string, object?> value, Dictionary<string, object?> schema,
        object? root, int depth, WorkBudget budget, int scope, IReadOnlyList<object?> path)
    {
        var required = schema.TryGetValue("required", out var req) ? req as List<object?> : null;
        if (required != null && required.Any(k => k is not string ks || !value.ContainsKey(ks))) return false;
        var properties = schema.TryGetValue("properties", out var props) ? props as Dictionary<string, object?> : null;
        foreach (var (key, item) in value)
        {
            object? child;
            if (properties != null && properties.ContainsKey(key)) child = properties[key];
            else if (schema.ContainsKey("additionalProperties")) child = schema["additionalProperties"];
            else child = true;
            if (!Matches(item, child, root, budget, depth + 1, scope, With(path, key))) return false;
        }
        return value.Count >= Bound(schema, "minProperties", 0) && value.Count <= Bound(schema, "maxProperties", value.Count);
    }

    private static bool ArrayMatches(List<object?> value, Dictionary<string, object?> schema,
        object? root, int depth, WorkBudget budget, int scope, IReadOnlyList<object?> path)
    {
        if (!(Bound(schema, "minItems", 0) <= value.Count && value.Count <= Bound(schema, "maxItems", value.Count))) return false;
        var items = schema.TryGetValue("items", out var it) ? it : (object?)true;
        var prefix = schema.TryGetValue("prefixItems", out var pf) ? pf as List<object?> : null;
        if (prefix != null)
        {
            // JSON Schema 2020-12: prefixItems checks the first items, and items checks only the items after them.
            for (var i = 0; i < value.Count; i++)
                if (!Matches(value[i], i < prefix.Count ? prefix[i] : items, root, budget, depth + 1, scope, With(path, (long)i))) return false;
            return true;
        }
        if (items is List<object?> itemList)
        {
            for (var i = 0; i < value.Count; i++)
            {
                var child = i < itemList.Count ? itemList[i] : schema.ContainsKey("additionalItems") ? schema["additionalItems"] : (object?)true;
                if (!Matches(value[i], child, root, budget, depth + 1, scope, With(path, (long)i))) return false;
            }
            return true;
        }
        for (var i = 0; i < value.Count; i++)
            if (!Matches(value[i], items, root, budget, depth + 1, scope, With(path, (long)i))) return false;
        return true;
    }

    private static bool StringMatches(string value, Dictionary<string, object?> schema)
    {
        // The template advertises patterns; untrusted regular expressions are never run here.
        var len = CodePointLength(value);
        return Bound(schema, "minLength", 0) <= len && len <= Bound(schema, "maxLength", len);
    }

    // Structural JSON equality: integer and number compare equal when numerically equal (5 == 5.0).
    public static bool SameJson(object? left, object? right, WorkBudget budget, int depth = 0)
    {
        budget.Visit(depth);
        var first = JsonValue.Category(left);
        var second = JsonValue.Category(right);
        if (first != second && !(first == "integer" && second == "number") && !(first == "number" && second == "integer")) return false;
        if (left is Dictionary<string, object?> ld)
        {
            if (right is not Dictionary<string, object?> rd || ld.Count != rd.Count) return false;
            foreach (var (key, item) in ld)
                if (!rd.ContainsKey(key) || !SameJson(item, rd[key], budget, depth + 1)) return false;
            return true;
        }
        if (left is List<object?> ll)
        {
            if (right is not List<object?> rl || ll.Count != rl.Count) return false;
            for (var i = 0; i < ll.Count; i++)
                if (!SameJson(ll[i], rl[i], budget, depth + 1)) return false;
            return true;
        }
        return ScalarEquals(left, right);
    }

    private static bool NumberMatches(object? value, Dictionary<string, object?> schema)
    {
        var v = AsDouble(value);
        if (schema.ContainsKey("minimum") && v < AsDouble(schema["minimum"])) return false;
        if (schema.ContainsKey("maximum") && v > AsDouble(schema["maximum"])) return false;
        if (schema.ContainsKey("exclusiveMinimum") && v <= AsDouble(schema["exclusiveMinimum"])) return false;
        if (schema.ContainsKey("exclusiveMaximum") && v >= AsDouble(schema["exclusiveMaximum"])) return false;
        return true;
    }

    private static bool ScalarEquals(object? left, object? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (left is bool lb) return right is bool rb && lb == rb;
        if (left is string ls) return right is string rs && string.Equals(ls, rs, StringComparison.Ordinal);
        if (IsNumber(left) && IsNumber(right)) return AsDouble(left) == AsDouble(right);
        return false;
    }

    private static bool IsNumber(object? v) => v is long or double;

    private static double AsDouble(object? v) => v is long l ? l : v is double d ? d : throw new ValueError("expected a number");

    private static long Bound(Dictionary<string, object?> d, string key, long fallback) =>
        d.TryGetValue(key, out var v) && v is long l ? l : fallback;

    private static IReadOnlyList<object?> With(IReadOnlyList<object?>? path, object? element) =>
        new List<object?>(path ?? Array.Empty<object?>()) { element };

    // Python len(str) counts code points; .NET string.Length counts UTF-16 units, so pair surrogates as one.
    private static int CodePointLength(string s)
    {
        var count = 0;
        for (var i = 0; i < s.Length; i++)
        {
            count++;
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
        }
        return count;
    }
}