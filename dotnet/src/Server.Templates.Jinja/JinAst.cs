namespace Server.Templates.Jinja;

// Template node tree (statements + text/output).
public abstract record Node;
public sealed record TextNode(string Text) : Node;
public sealed record RawNode(string Text) : Node;
public sealed record OutputNode(Expr Expr) : Node;

// set: single name (Target), namespace/dict attribute (Target + Attribute), or tuple targets.
public sealed record SetNode(string? Target, string? Attribute, IReadOnlyList<string>? TargetNames, Expr Value) : Node;

public sealed record IfNode(IReadOnlyList<(Expr Cond, List<Node> Body)> Branches, List<Node>? Else) : Node;
public sealed record ForNode(IReadOnlyList<string> Targets, Expr Iterable, List<Node> Body, List<Node>? Else) : Node;
public sealed record MacroNode(string Name, List<(string, Expr?)> Parameters, List<Node> Body) : Node;
public sealed record FilterNode(string Name, List<Expr> Args, List<Node> Body) : Node;

// Expression tree.
public abstract record Expr;
public sealed record LiteralExpr(object? Value) : Expr;
public sealed record NameExpr(string Name) : Expr;
public sealed record ListExpr(List<Expr> Items) : Expr;
public sealed record TupleExpr(List<Expr> Items) : Expr;
public sealed record DictExpr(List<(Expr Key, Expr Value)> Entries) : Expr;
public sealed record UnaryExpr(string Op, Expr E) : Expr;
public sealed record BinaryExpr(string Op, Expr L, Expr R) : Expr;
public sealed record CondExpr(Expr Cond, Expr Then, Expr? Else) : Expr;
public sealed record FilterExpr(Expr Target, string Name, List<Expr> Args) : Expr;
public sealed record TestExpr(Expr Target, string Name, List<Expr> Args, bool Negated) : Expr;
public sealed record GetAttrExpr(Expr Target, string Name) : Expr;
public sealed record GetItemExpr(Expr Target, Expr Index) : Expr;
public sealed record SliceExpr(Expr Target, Expr? Start, Expr? Stop, Expr? Step) : Expr;
public sealed record CallExpr(Expr Callee, List<Expr> Args, List<(string, Expr)> Kw) : Expr;
