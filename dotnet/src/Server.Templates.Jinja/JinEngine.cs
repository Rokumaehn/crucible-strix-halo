using System.Text;

namespace Server.Templates.Jinja;

// A Jinja2-subset engine that renders the Qwen chat template byte-for-byte like jinja2's
// ImmutableSandboxedEnvironment(trim_blocks=True, lstrip_blocks=True) with the server's custom
// tojson filter and raise_exception global (server/template.py). It supports exactly the
// constructs that template uses: if/elif/else, for (+loop, tuple targets, else), set (name and
// namespace attribute), macro (with defaults, closing over the defining scope), filter, raw,
// inline conditionals, `~`, `in`/`not in`, `is`/`is not` tests, slicing, method calls, and the
// filters/tests/globals the environment provides.
public sealed class JinTemplate
{
    private readonly List<Node> _body;

    public JinTemplate(string source) => _body = new ChunkParser(source).Parse();

    public string Render(IReadOnlyDictionary<string, object?> context)
    {
        var globals = new Scope(null);
        foreach (var (key, value) in context) globals.Define(key, value);
        foreach (var (key, value) in Builtins) globals.Define(key, value);
        var output = new StringBuilder();
        new Runner(globals).RenderNodes(_body, globals, output);
        return output.ToString();
    }

    // ---- runtime ----

    private sealed class Scope(Scope? parent)
    {
        private readonly Dictionary<string, object?> _vars = new(StringComparer.Ordinal);
        public object? Lookup(string name) => _vars.TryGetValue(name, out var v) ? v : parent?.Lookup(name);
        public bool Has(string name) => _vars.ContainsKey(name) || parent?.Has(name) == true;
        public void Define(string name, object? value) => _vars[name] = value;
        public void Assign(string name, object? value)
        {
            if (_vars.ContainsKey(name)) { _vars[name] = value; return; }
            if (parent is not null && parent.Has(name)) { parent.Assign(name, value); return; }
            _vars[name] = value;
        }
    }

    private sealed class JinMacro(string name, List<(string, Expr?)> parameters, List<Node> body, Scope defining)
    {
        public string Name { get; } = name;
        public List<(string, Expr?)> Parameters { get; } = parameters;
        public List<Node> Body { get; } = body;
        public Scope Defining { get; } = defining;
    }

    private sealed class Runner(Scope globals)
    {
        private readonly Scope _globals = globals;

        public void RenderNodes(List<Node> nodes, Scope scope, StringBuilder sink)
        {
            foreach (var node in nodes) RenderNode(node, scope, sink);
        }

        private void RenderNode(Node node, Scope scope, StringBuilder sink)
        {
            switch (node)
            {
                case TextNode text:
                    sink.Append(text.Text);
                    break;
                case RawNode raw:
                    sink.Append(raw.Text);
                    break;
                case OutputNode output:
                    sink.Append(JinOps.ToStrSoft(Eval(output.Expr, scope)));
                    break;
                case SetNode set:
                    DoSet(set, scope);
                    break;
                case IfNode iff:
                    foreach (var (cond, body) in iff.Branches)
                        if (JinOps.Truthy(Eval(cond, scope))) { RenderNodes(body, scope, sink); return; }
                    if (iff.Else is not null) RenderNodes(iff.Else, scope, sink);
                    break;
                case ForNode forNode:
                    DoFor(forNode, scope, sink);
                    break;
                case MacroNode macro:
                    scope.Define(macro.Name, new JinMacro(macro.Name, macro.Parameters, macro.Body, scope));
                    break;
                case FilterNode filter:
                    {
                        var inner = new StringBuilder();
                        RenderNodes(filter.Body, scope, inner);
                        sink.Append(ApplyFilter(filter.Name, inner.ToString(),
                            filter.Args.Select(a => Eval(a, scope)).ToArray(), scope));
                        break;
                    }
            }
        }

        private void DoSet(SetNode set, Scope scope)
        {
            var value = Eval(set.Value, scope);
            if (set.TargetNames is not null)
            {
                var items = value is JinTuple t ? t.Items : value is JinList l ? l.Items.ToArray() : JinOps.Iterate(value).ToArray();
                for (var i = 0; i < set.TargetNames.Count; i++)
                    scope.Assign(set.TargetNames[i], i < items.Length ? items[i] : new JinUndefined());
            }
            else if (set.Attribute is not null)
            {
                var target = scope.Lookup(set.Target!) ?? new JinUndefined(set.Target!);
                if (target is JinNamespace ns) ns.Set(set.Attribute, value);
                else if (target is JinDict dict) dict.Set(set.Attribute, value);
                else throw new JinTemplateException($"Cannot set attribute '{set.Attribute}'");
            }
            else scope.Assign(set.Target!, value);
        }

        private void DoFor(ForNode forNode, Scope scope, StringBuilder sink)
        {
            var loopScope = new Scope(scope);
            var items = JinOps.Iterate(Eval(forNode.Iterable, scope)).ToList();
            if (items.Count == 0)
            {
                if (forNode.Else is not null) RenderNodes(forNode.Else, loopScope, sink);
                return;
            }
            for (var i = 0; i < items.Count; i++)
            {
                var prev = i > 0 ? items[i - 1] : new JinUndefined();
                var next = i < items.Count - 1 ? items[i + 1] : new JinUndefined();
                if (forNode.Targets.Count == 1) loopScope.Define(forNode.Targets[0], items[i]);
                else
                {
                    var parts = items[i] is JinTuple t ? t.Items : items[i] is JinList l ? l.Items.ToArray() : JinOps.Iterate(items[i]).ToArray();
                    for (var k = 0; k < forNode.Targets.Count; k++)
                        loopScope.Define(forNode.Targets[k], k < parts.Length ? parts[k] : new JinUndefined());
                }
                loopScope.Define("loop", new JinLoop(items.Count, i, prev, next));
                RenderNodes(forNode.Body, loopScope, sink);
            }
        }

        private object? Eval(Expr expr, Scope scope) => expr switch
        {
            LiteralExpr lit => lit.Value,
            NameExpr name => scope.Lookup(name.Name) ?? new JinUndefined(name.Name),
            ListExpr list => new JinList(list.Items.Select(e => Eval(e, scope)).ToList()),
            TupleExpr tuple => new JinTuple(tuple.Items.Select(e => Eval(e, scope)).ToArray()),
            DictExpr dict => BuildDict(dict, scope),
            UnaryExpr unary => EvalUnary(unary, scope),
            BinaryExpr binary => EvalBinary(binary, scope),
            CondExpr cond => JinOps.Truthy(Eval(cond.Cond, scope)) ? Eval(cond.Then, scope)
                : cond.Else is not null ? Eval(cond.Else, scope) : new JinUndefined(),
            FilterExpr filter => ApplyFilter(filter.Name, Eval(filter.Target, scope),
                filter.Args.Select(a => Eval(a, scope)).ToArray(), scope),
            TestExpr test => EvalTest(test, scope),
            GetAttrExpr attr => JinOps.GetAttr(Eval(attr.Target, scope), attr.Name),
            GetItemExpr item => JinOps.GetItem(Eval(item.Target, scope), Eval(item.Index, scope)),
            SliceExpr slice => JinOps.Slice(Eval(slice.Target, scope),
                slice.Start is null ? null : Eval(slice.Start, scope),
                slice.Stop is null ? null : Eval(slice.Stop, scope),
                slice.Step is null ? null : Eval(slice.Step, scope)),
            CallExpr call => EvalCall(call, scope),
            _ => throw new JinTemplateException("unsupported expression"),
        };

        private JinDict BuildDict(DictExpr dict, Scope scope)
        {
            var result = new JinDict();
            foreach (var (k, v) in dict.Entries) result.Set(JinOps.ToStr(Eval(k, scope)), Eval(v, scope));
            return result;
        }

        private object? EvalUnary(UnaryExpr unary, Scope scope) => unary.Op switch
        {
            "not" => !JinOps.Truthy(Eval(unary.E, scope)),
            "-" => JinOps.Neg(Eval(unary.E, scope)),
            "+" => Eval(unary.E, scope),
            _ => throw new JinTemplateException("bad unary"),
        };

        private object? EvalBinary(BinaryExpr binary, Scope scope)
        {
            var op = binary.Op;
            if (op == "and")
            {
                var l = Eval(binary.L, scope);
                return JinOps.Truthy(l) ? Eval(binary.R, scope) : l;
            }
            if (op == "or")
            {
                var l = Eval(binary.L, scope);
                return JinOps.Truthy(l) ? l : Eval(binary.R, scope);
            }
            var a = Eval(binary.L, scope);
            var b = Eval(binary.R, scope);
            return op switch
            {
                "==" => JinOps.Equal(a, b),
                "!=" => !JinOps.Equal(a, b),
                "<" => JinOps.Compare(a, b) < 0,
                "<=" => JinOps.Compare(a, b) <= 0,
                ">" => JinOps.Compare(a, b) > 0,
                ">=" => JinOps.Compare(a, b) >= 0,
                "in" => JinOps.Contains(b, a),
                "~" => JinOps.ToStrSoft(a) + JinOps.ToStrSoft(b),
                "+" => JinOps.Add(a, b),
                "-" => JinOps.Sub(a, b),
                "*" => JinOps.Mul(a, b),
                "//" => JinOps.FloorDiv(a, b),
                "%" => JinOps.Mod(a, b),
                "/" => JinOps.Div(a, b),
                _ => throw new JinTemplateException($"bad operator {op}"),
            };
        }

        private bool EvalTest(TestExpr test, Scope scope)
        {
            var value = Eval(test.Target, scope);
            var args = test.Args.Select(a => Eval(a, scope)).ToArray();
            var result = test.Name switch
            {
                "string" => value is string,
                "mapping" => value is JinDict,
                "number" => value is long or double,
                "integer" => value is long or bool,
                "iterable" => JinOps.IsIterable(value),
                "none" => value is null,
                "undefined" => value is JinUndefined,
                "defined" => value is not JinUndefined,
                "true" => value is bool bt && bt,
                "false" => value is bool bf && !bf,
                "in" => args.Length > 0 && JinOps.Contains(args[0], value),
                _ => throw new JinTemplateException($"unknown test {test.Name}"),
            };
            return test.Negated ? !result : result;
        }

        private object? EvalCall(CallExpr call, Scope scope)
        {
            var callee = Eval(call.Callee, scope);
            var args = call.Args.Select(a => Eval(a, scope)).ToArray();
            var kwargs = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (k, v) in call.Kw) kwargs[k] = Eval(v, scope);
            if (callee is JinCallable fn) return fn.Invoke(args, kwargs);
            if (callee is JinMacro macro) return InvokeMacro(macro, args, scope);
            throw new JinTemplateException($"{JinOps.ToStr(callee)} is not callable");
        }

        private object? InvokeMacro(JinMacro macro, object?[] args, Scope _)
        {
            var local = new Scope(macro.Defining);
            for (var i = 0; i < macro.Parameters.Count; i++)
            {
                var (name, defaultExpr) = macro.Parameters[i];
                local.Define(name, i < args.Length ? args[i]
                    : defaultExpr is not null ? Eval(defaultExpr, macro.Defining) : new JinUndefined(name));
            }
            var sb = new StringBuilder();
            RenderNodes(macro.Body, local, sb);
            return sb.ToString();
        }

        private object? ApplyFilter(string name, object? value, object?[] args, Scope scope) => name switch
        {
            "trim" => JinOps.ToStr(value).Trim(),
            "length" => JinOps.Length(value),
            "string" => JinOps.ToStr(value),
            "safe" => value,
            "tojson" => JinJson.ToJson(value),
            "items" => FilterItems(value),
            "default" => FilterDefault(value, args),
            "upper" => JinOps.ToStr(value).ToUpperInvariant(),
            "lower" => JinOps.ToStr(value).ToLowerInvariant(),
            "int" => args.Length > 0 && value is not long ? ToIntOr(value, args[0]) : ToIntOr(value, 0L),
            _ => throw new JinTemplateException($"unknown filter {name}"),
        };

        private static object ToIntOr(object? value, object? fallback) =>
            value is long l ? l : value is bool b ? (b ? 1L : 0L) : fallback ?? 0L;

        private static object? FilterDefault(object? value, object?[] args)
        {
            var fallback = args.Length > 0 ? args[0] : "";
            var boolean = args.Length > 1 && JinOps.Truthy(args[1]);
            return value is JinUndefined || (boolean && !JinOps.Truthy(value)) ? fallback : value;
        }

        private static JinList FilterItems(object? value)
        {
            var result = new JinList();
            if (value is JinDict dict)
                foreach (var (k, v) in dict.Pairs()) result.Items.Add(new JinTuple([k, v]));
            else foreach (var item in JinOps.Iterate(value)) result.Items.Add(item);
            return result;
        }
    }

    // ---- environment builtins ----

    private static readonly Dictionary<string, object?> Builtins = new(StringComparer.Ordinal)
    {
        ["raise_exception"] = new JinCallable((args, _) =>
            throw new JinTemplateException(args.Length > 0 ? JinOps.ToStrSoft(args[0]) : ""), "raise_exception"),
        ["namespace"] = new JinCallable((_, kwargs) =>
        {
            var ns = new JinNamespace();
            foreach (var (k, v) in kwargs) ns.Set(k, v);
            return ns;
        }, "namespace"),
    };
}
