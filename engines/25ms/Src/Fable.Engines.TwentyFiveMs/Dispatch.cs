using Fable.Luau.Runtime;
using Fable.Luau.Syntax;

namespace Fable.Engines.TwentyFiveMs;

/// <summary>
/// The interpreter found in a source layer, described only by structure: the innermost loop holding the opcode comparisons,
/// the factory that turns a program into a closure, and the places that start a program with no captured variables.
/// </summary>
public sealed class Dispatch : LoopCapture
{
    private const int MinimumHandlers = 12;

    public required FunctionBody Function { get; init; }
    public required FunctionBody Factory { get; init; }
    /// <summary>The function returned by the factory; the dispatcher runs inside it.</summary>
    public required FunctionBody Activation { get; init; }
    public required int CapturesArgument { get; init; }
    /// <summary>Enclosing blocks of the loop, innermost first, with the statement that leads to it.</summary>
    public required IReadOnlyList<(Block Block, Stmt Child, Stmt? Owner)> Levels { get; init; }
    /// <summary>The variable advanced by one at the start of every step.</summary>
    public required Symbol ProgramCounter { get; init; }
    public HashSet<TableExpr> BoxSites { get; } = [];
    /// <summary>The field under which the interpreter keeps the length of a value list.</summary>
    public Expr? PackKey { get; init; }

    public static Dispatch? Find(Chunk chunk)
    {
        var parents = new Dictionary<Node, Node>(ReferenceEqualityComparer.Instance);
        var comparisons = new Dictionary<Stmt, int>(ReferenceEqualityComparer.Instance);
        foreach (var node in SyntaxTraversal.Descendants(chunk.Main))
        {
            foreach (var child in SyntaxTraversal.Children(node)) parents[child] = node;
        }
        foreach (var node in SyntaxTraversal.Descendants(chunk.Main))
        {
            if (node is not BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge } test) continue;
            if (!(IsOpcode(test.Left) || IsOpcode(test.Right))) continue;
            for (Node? at = node; at is not null && at is not FunctionBody; at = parents.GetValueOrDefault(at))
                if (at is WhileStmt or RepeatStmt) comparisons[(Stmt)at] = comparisons.GetValueOrDefault((Stmt)at) + 1;
        }
        if (comparisons.Count == 0) return null;
        var most = comparisons.Values.Max();
        if (most < MinimumHandlers) return null;
        foreach (var loop in comparisons.Where(p => p.Value * 10 >= most * 9).OrderBy(p => p.Key.Span.Length).Select(p => p.Key))
            if (Describe(chunk, loop, parents) is { } found) return found;
        return null;
    }

    /// <summary>Opcodes are drawn from a large space, unlike small structural constants.</summary>
    private static bool IsOpcode(Expr expr) => expr is NumberExpr { Value: >= 16 };

    private static Dispatch? Describe(Chunk chunk, Stmt loop, Dictionary<Node, Node> parents)
    {
        var levels = new List<(Block, Stmt, Stmt?)>();
        var path = new List<Node> { loop };
        Stmt child = loop;
        FunctionBody? function = null;
        for (var at = parents[loop]; ; at = parents[at])
        {
            path.Add(at);
            if (at is Block block)
            {
                var owner = parents[block];
                levels.Add((block, child, owner as Stmt));
                if (owner is FunctionBody body) { function = body; break; }
            }
            else if (at is Stmt statement) child = statement;
        }

        var bodies = new Dictionary<Symbol, FunctionBody>();
        var roots = new List<(CallExpr Outer, CallExpr Inner)>();
        foreach (var node in SyntaxTraversal.Descendants(chunk.Main))
            switch (node)
            {
                case LocalFunctionStmt f: bodies[f.Name] = f.Body; break;
                case AssignStmt { Targets: [NameExpr { Symbol: { } s }], Values: [FunctionExpr f] }: bodies[s] = f.Body; break;
                case LocalStmt { Names: [var s], Values: [FunctionExpr f] }: bodies[s] = f.Body; break;
                case CallExpr { Function: CallExpr inner } outer when Strip(inner.Function) is NameExpr { Symbol: not null } && inner.Arguments.Any(a => a is TableExpr { Fields.Count: 0 }): roots.Add((outer, inner)); break;
            }

        FunctionBody? factory = null;
        var starts = new List<(CallExpr Outer, CallExpr Inner)>();
        foreach (var root in roots)
            if (bodies.TryGetValue(((NameExpr)Strip(root.Inner.Function)).Symbol!, out var body) && Encloses(body, function!) && (factory is null || factory == body))
            { factory = body; starts.Add(root); }
        if (factory is null) return null;

        var activation = function!;
        while (activation.Parent is { } up && up != factory) activation = up;

        var stepBody = loop is WhileStmt w ? w.Body : ((RepeatStmt)loop).Body;
        var counters = stepBody.Statements.Select(Increment).OfType<Symbol>().Distinct().ToArray();
        if (counters.Length != 1) return null;

        // "if i <= list[count] then x = list[i] end" reads an optional value; reading past the end gives the same nil, and an open
        // tuple can then supply the value whatever its length.
        foreach (var test in SyntaxTraversal.Descendants(activation).OfType<IfStmt>())
            if (test is { Else: null, Clauses: [(var condition, { Statements: [AssignStmt { Targets: [NameExpr], Values: [IndexExpr { Target: NameExpr { Symbol: { } list }, Key: NameExpr { Symbol: { } position } }] }] } clause)] }
                && condition is BinaryExpr { Op: BinaryOp.Le or BinaryOp.Ge } bound && (bound.Op == BinaryOp.Le ? bound.Left : bound.Right) is NameExpr { Symbol: { } index } && index == position
                && (bound.Op == BinaryOp.Le ? bound.Right : bound.Left) is IndexExpr { Target: NameExpr { Symbol: { } measured } } && measured == list)
                test.Clauses[0] = (new BoolExpr(true), clause);

        var dispatch = new Dispatch
        {
            Loop = loop, Function = function!, Factory = factory, Activation = activation, Levels = levels, ProgramCounter = counters[0],
            PackKey = SyntaxTraversal.Descendants(factory.Parent ?? factory).OfType<TableExpr>()
                .FirstOrDefault(t => t.Fields is [{ Kind: not TableFieldKind.Positional }, { Kind: TableFieldKind.Positional, Value: VarargExpr }])?.Fields[0].Key is { } key ? Strip(key) : null,
            CapturesArgument = starts[0].Inner.Arguments.FindIndex(a => a is TableExpr { Fields.Count: 0 }),
        };
        foreach (var node in path) dispatch.Path.Add(node);
        foreach (var start in starts)
        {
            dispatch.Roots.Add(start.Outer);
            // The handler that starts another program: the closest enclosing "opcode == constant" clause, or the else of "opcode ~= constant".
            for (var at = parents[start.Outer]; at is not FunctionBody; at = parents[at])
                if (at is Block clause && parents[clause] is IfStmt test
                    && (test.Else == clause ? test.Clauses[^1].Condition is BinaryExpr { Op: BinaryOp.Ne } other ? other : null : test.Clauses.FirstOrDefault(c => c.Body == clause).Condition is BinaryExpr { Op: BinaryOp.Eq } same ? same : null) is { } comparison
                    && (comparison.Left is NumberExpr { Value: >= 1000 } || comparison.Right is NumberExpr { Value: >= 1000 })) { dispatch.RootClauses.Add(clause); break; }
        }
        // A captured variable is a one-element table in the variable table; "{nil}" cells made at entry show which table that is.
        var sites = new List<(Symbol Table, TableExpr Site)>();
        foreach (var node in SyntaxTraversal.Descendants(activation))
            if (node is AssignStmt assign)
                for (var i = 0; i < assign.Targets.Count && i < assign.Values.Count; i++)
                    if (assign.Targets[i] is IndexExpr { Target: NameExpr { Symbol: { } table } } && assign.Values[i] is TableExpr { Fields: [{ Kind: TableFieldKind.Positional, Value: NilExpr or NameExpr }] } site) sites.Add((table, site));
        var variables = sites.Where(s => s.Site.Fields[0].Value is NilExpr).Select(s => s.Table).ToHashSet();
        foreach (var (table, site) in sites) if (variables.Count == 0 || variables.Contains(table)) dispatch.BoxSites.Add(site);
        return dispatch;
    }

    private static Expr Strip(Expr expr) => expr is ParenExpr p ? Strip(p.Inner) : expr;

    private static bool Encloses(FunctionBody outer, FunctionBody inner)
    {
        for (var at = inner; at is not null; at = at.Parent) if (at == outer) return true;
        return false;
    }

    internal bool Contains(FunctionBody body) => Encloses(Activation, body);

    private static Symbol? Increment(Stmt statement) => statement switch
    {
        CompoundAssignStmt { Op: BinaryOp.Add, Target: NameExpr { Symbol: { } s }, Value: NumberExpr { Value: 1 } } => s,
        AssignStmt { Targets: [NameExpr { Symbol: { } s }], Values: [BinaryExpr { Op: BinaryOp.Add } sum] }
            when sum.Left is NameExpr l && l.Symbol == s && sum.Right is NumberExpr { Value: 1 } || sum.Right is NameExpr r && r.Symbol == s && sum.Left is NumberExpr { Value: 1 } => s,
        _ => null,
    };
}
