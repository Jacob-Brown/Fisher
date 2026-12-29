using Fable.Luau;
using Fable.Luau.Syntax;
using LuaBlock = Fable.Luau.Syntax.Block;

namespace Fable.Decompiler;

/// <summary>Declares every variable in the innermost block that contains all of its uses.</summary>
internal static class Declarations
{
    public static void Place(FunctionBody main) => Function(main, [], main);

    private static void Function(FunctionBody body, HashSet<Symbol> outer, FunctionBody owner)
    {
        var declared = new HashSet<Symbol>(outer);
        declared.UnionWith(body.Parameters);
        foreach (var node in SyntaxTraversal.Descendants(body.Body, false)) declared.UnionWith(Bound(node));
        Block(body.Body, declared, owner);
        // Every variable of an enclosing function that a nested one uses is declared by now.
        foreach (var node in SyntaxTraversal.Descendants(body.Body, false).ToArray())
            if (node is FunctionBody inner) Function(inner, declared, inner);
    }

    /// <summary>Symbols each statement of a block mentions, including inside nested functions.</summary>
    private static void Block(LuaBlock block, HashSet<Symbol> declared, FunctionBody owner)
    {
        var list = block.Statements;
        var mentions = list.Select(s => SyntaxTraversal.Descendants(s).OfType<NameExpr>().Where(n => n.Symbol?.Owner == owner).Select(n => n.Symbol!).ToHashSet()).ToList();
        var bound = list.SelectMany(s => SyntaxTraversal.Descendants(s)).SelectMany(Bound).ToHashSet();
        var where = new Dictionary<Symbol, List<int>>();
        for (var i = 0; i < list.Count; i++) foreach (var symbol in mentions[i]) if (!declared.Contains(symbol) && !bound.Contains(symbol)) (where.TryGetValue(symbol, out var at) ? at : where[symbol] = []).Add(i);

        var before = new Dictionary<int, List<Symbol>>();
        foreach (var (symbol, at) in where)
        {
            var first = list[at[0]];
            var assignsHere = first is AssignStmt s && s.Targets.Any(t => t is NameExpr { Symbol: { } n } && n == symbol);
            // Only one statement mentions it: a nested block can declare it, unless the statement repeats and keeps its value.
            if (at.Count == 1 && !assignsHere && Nested(first, symbol)) continue;
            declared.Add(symbol);
            if (assignsHere && CanDeclare((AssignStmt)first, symbol, where, declared, at[0])) continue;
            (before.TryGetValue(at[0], out var hoisted) ? hoisted : before[at[0]] = []).Add(symbol);
        }

        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i] is AssignStmt assign && assign.Targets.All(t => t is NameExpr { Symbol: { } n } && where.TryGetValue(n, out var at) && at[0] == i && !(before.TryGetValue(i, out var h) && h.Contains(n))))
                list[i] = assign.Targets is [NameExpr { Symbol: { } name }] && assign.Values is [FunctionExpr function]
                    ? new LocalFunctionStmt(name, function.Body) : new LocalStmt(assign.Targets.Select(t => ((NameExpr)t).Symbol!).ToList(), assign.Values, false);
            if (before.TryGetValue(i, out var names)) list.Insert(i, new LocalStmt(names, [], false));
        }
        foreach (var statement in list)
            foreach (var inner in Inner(statement)) Block(inner, declared, owner);
    }

    private static bool CanDeclare(AssignStmt assign, Symbol symbol, Dictionary<Symbol, List<int>> where, HashSet<Symbol> declared, int index)
    {
        if (assign.Targets.Any(t => t is not NameExpr { Symbol: { } n } || !where.TryGetValue(n, out var at) || at[0] != index)) return false;
        // A function may refer to itself; any other initialiser sees the outer scope.
        return assign.Values is [FunctionExpr] || !assign.Values.Any(v => assign.Targets.Any(t => Emitter.Mentions(v, ((NameExpr)t).Symbol!)));
    }

    /// <summary>True when one nested block of the statement contains every mention.</summary>
    private static bool Nested(Stmt statement, Symbol symbol)
    {
        var inside = Inner(statement).Where(b => Emitter.Mentions(b, symbol)).ToArray();
        if (inside.Length == 0) return false;
        var header = statement switch
        {
            IfStmt s => s.Clauses.Any(c => Emitter.Mentions(c.Condition, symbol)),
            WhileStmt s => Emitter.Mentions(s.Condition, symbol),
            NumericForStmt s => Emitter.Mentions(s.Start, symbol) || Emitter.Mentions(s.Limit, symbol) || s.Step is not null && Emitter.Mentions(s.Step, symbol),
            GenericForStmt s => s.Values.Any(v => Emitter.Mentions(v, symbol)),
            _ => false,
        };
        if (header) return false;
        // Data flow guarantees a value assigned before use in each arm; an arm reading it first sees nil either way.
        return true;
    }

    private static IEnumerable<Symbol> Bound(Node node) => node switch
    {
        NumericForStmt f => [f.Variable],
        GenericForStmt f => f.Variables,
        LocalStmt l => l.Names,
        LocalFunctionStmt l => [l.Name],
        _ => [],
    };

    private static IEnumerable<LuaBlock> Inner(Stmt statement) => statement switch
    {
        DoStmt s => [s.Body], WhileStmt s => [s.Body], RepeatStmt s => [s.Body], NumericForStmt s => [s.Body], GenericForStmt s => [s.Body],
        IfStmt s => s.Clauses.Select(c => c.Body).Concat(s.Else is null ? [] : new[] { s.Else }),
        _ => [],
    };
}
