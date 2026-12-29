using Fable.Luau.Syntax;

namespace Fable.Luau.Syntax;

public static class SyntaxTraversal
{
    public static IEnumerable<Node> Descendants(Node root, bool enterFunctions = true)
    {
        var stack = new Stack<Node>(); var children = new List<Node>();
        stack.Push(root);
        while (stack.TryPop(out var current))
        {
            yield return current;
            if (!enterFunctions && current is FunctionBody && !ReferenceEquals(root, current)) continue;
            // Last child first, so that the first one is on top.
            children.Clear(); children.AddRange(Children(current));
            for (var i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);
        }
    }

    public static IEnumerable<Node> Children(Node node) => node switch
    {
        FunctionBody n => [n.Body],
        Block n => n.Statements,
        LocalStmt n => n.Values,
        AssignStmt n => n.Targets.Concat(n.Values),
        CompoundAssignStmt n => [n.Target, n.Value],
        CallStmt n => [n.Call],
        DoStmt n => [n.Body],
        WhileStmt n => [n.Condition, n.Body],
        RepeatStmt n => [n.Body, n.Condition],
        IfStmt n => n.Clauses.SelectMany(c => new Node[] { c.Condition, c.Body }).Concat(n.Else is null ? [] : new Node[] { n.Else }),
        NumericForStmt n => new Node[] { n.Start, n.Limit }.Concat(n.Step is null ? [] : new Node[] { n.Step }).Append(n.Body),
        GenericForStmt n => n.Values.Cast<Node>().Append(n.Body),
        FunctionStmt n => [n.Target, n.Body],
        LocalFunctionStmt n => [n.Body],
        ReturnStmt n => n.Values,
        IndexExpr n => [n.Target, n.Key],
        CallExpr n => new Node[] { n.Function }.Concat(n.Arguments),
        MethodCallExpr n => new Node[] { n.Target }.Concat(n.Arguments),
        ParenExpr n => [n.Inner],
        CastExpr n => [n.Inner],
        NameExpr or NumberExpr or StringExpr or NilExpr or BoolExpr => [],
        BinaryExpr n => [n.Left, n.Right],
        UnaryExpr n => [n.Operand],
        IfExpr n => n.Clauses.SelectMany(c => new Node[] { c.Condition, c.Value }).Append(n.Else),
        InterpolatedStringExpr n => n.Parts,
        FunctionExpr n => [n.Body],
        TableExpr n => n.Fields,
        TableField n => n.Key is null ? [n.Value] : [n.Key, n.Value],
        _ => [],
    };

    public static string? Path(Expr expr) => expr switch
    {
        NameExpr { Symbol: null } n => n.Name,
        IndexExpr { Key: StringExpr k } n when Path(n.Target) is { } parent => parent + "." + k.Value.ToLatin1(),
        ParenExpr n => Path(n.Inner),
        CastExpr n => Path(n.Inner),
        _ => null,
    };
}
