using Fable.Luau.Syntax;
using LuaBlock = Fable.Luau.Syntax.Block;

namespace Fable.Decompiler;

/// <summary>
/// Luau allows 200 locals at once in a function. Scopes the author wrote with <c>do ... end</c> are not in the bytecode, so a long
/// script can exceed that after recovery; the locals past the limit then live in one table. Runs after naming.
/// </summary>
internal static class LocalLimit
{
    public const int Allowed = 180;

    public static void Apply(FunctionBody main)
    {
        foreach (var function in SyntaxTraversal.Descendants(main).OfType<FunctionBody>().Prepend(main).Distinct().ToArray()) Spill(function, main);
    }

    private static int Peak(LuaBlock block)
    {
        int here = 0, peak = 0;
        foreach (var statement in block.Statements)
        {
            var inner = statement switch
            {
                DoStmt s => Peak(s.Body), WhileStmt s => Peak(s.Body), RepeatStmt s => Peak(s.Body),
                NumericForStmt s => Peak(s.Body) + 4, GenericForStmt s => Peak(s.Body) + 3 + s.Variables.Count,
                IfStmt s => Math.Max(s.Clauses.Max(c => Peak(c.Body)), s.Else is null ? 0 : Peak(s.Else)), _ => 0,
            };
            here += statement switch { LocalStmt s => s.Names.Count, LocalFunctionStmt => 1, _ => 0 };
            peak = Math.Max(peak, here + inner);
        }
        return peak;
    }

    private static void Spill(FunctionBody function, FunctionBody main)
    {
        var excess = Peak(function.Body) + function.Parameters.Count - Allowed;
        if (excess <= 0) return;
        // shortcut: only the function's outermost locals move; one nested block with more than 180 of its own would still be too large.
        var list = function.Body.Statements;
        var declared = list.SelectMany(s => s switch { LocalStmt l => l.Names, LocalFunctionStmt f => [f.Name], _ => Enumerable.Empty<Symbol>() }).ToArray();
        var moved = declared.TakeLast(Math.Min(declared.Length, excess + 1)).ToHashSet();
        var taken = SyntaxTraversal.Descendants(main).SelectMany(n => n is NameExpr e ? [e.Symbol?.Name ?? e.Name] : Rebinder.Bound(n).Select(s => s.Name)).ToHashSet();
        var name = "locals"; for (var n = 2; taken.Contains(name); n++) name = "locals" + n;
        var table = new Symbol(name, int.MinValue) { Owner = function };
        var keys = new Dictionary<Symbol, string>(); var unique = new HashSet<string>();
        foreach (var symbol in moved) { var key = symbol.Name; for (var n = 2; !unique.Add(key); n++) key = symbol.Name + n; keys[symbol] = key; }
        Expr Slot(Symbol symbol) => new IndexExpr(new NameExpr("", table), Emitter.Text(keys[symbol]));

        for (var i = 0; i < list.Count; i++)
            switch (list[i])
            {
                case LocalStmt s when s.Names.Any(moved.Contains):
                    // A declaration that is only partly moved moves whole.
                    foreach (var symbol in s.Names.Where(moved.Add)) { var key = symbol.Name; for (var n = 2; !unique.Add(key); n++) key = symbol.Name + n; keys[symbol] = key; }
                    list[i] = new AssignStmt(s.Names.Select(Slot).ToList(), s.Values.Count > 0 ? s.Values : [new NilExpr()]);
                    break;
                case LocalFunctionStmt s when moved.Contains(s.Name): list[i] = new FunctionStmt(Slot(s.Name), s.Body); break;
            }
        Rebinder.Run(function, e => e is NameExpr { Symbol: { } symbol } && moved.Contains(symbol) ? Slot(symbol) : null);
        list.Insert(0, new LocalStmt([table], [new TableExpr([])], false));
    }
}
