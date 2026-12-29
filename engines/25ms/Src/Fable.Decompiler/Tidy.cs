using Fable.Luau;
using Fable.Luau.Syntax;
using LuaBlock = Fable.Luau.Syntax.Block;

namespace Fable.Decompiler;

/// <summary>Rewrites emitted syntax into the idioms a person would have written. Every rule preserves evaluation order.</summary>
internal static class Tidy
{
    private sealed class Counts { public int Reads, Writes; public bool Captured; public FunctionBody? Home; }

    // Per thread: several scripts may be cleaned up at once.
    [ThreadStatic] private static Dictionary<Symbol, Counts> _counts = null!;
    [ThreadStatic] private static bool _changed;

    public static void Run(FunctionBody main)
    {
        for (var round = 0; round < 60; round++)
        {
            _changed = false;
            _counts = Count(main);
            Function(main);
            if (!_changed) break;
        }
        StoreTuples(main);
        // "if x then x = value end return x" is "return x and value".
        foreach (var block in SyntaxTraversal.Descendants(main).OfType<LuaBlock>().ToArray())
            if (block.Statements is [.., IfStmt { Else: null, Clauses: [(NameExpr { Symbol: { } tested }, { Statements: [AssignStmt { Targets: [NameExpr { Symbol: { } set }], Values: [var value] }] })] }, ReturnStmt { Values: [NameExpr { Symbol: { } returned }] } last]
                && tested == set && set == returned && !SyntaxTraversal.Descendants(main).OfType<FunctionBody>().Any(f => f != tested.Owner && f != main && SyntaxTraversal.Descendants(f, false).OfType<NameExpr>().Any(n => n.Symbol == tested) && !SyntaxTraversal.Descendants(f, false).Contains(last)))
            {
                last.Values[0] = new BinaryExpr(BinaryOp.And, new NameExpr("", tested), value);
                block.Statements.RemoveAt(block.Statements.Count - 2);
            }
        Declarations.Place(main);
        while (Coalesce(main)) { }
        foreach (var block in SyntaxTraversal.Descendants(main).OfType<LuaBlock>().ToArray())
            for (var i = 0; i < block.Statements.Count; i++)
                if (block.Statements[i] is AssignStmt { Targets: [var target], Values: [BinaryExpr { Op: BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Mod or BinaryOp.Concat } step] }
                    && target is NameExpr or IndexExpr { Target: NameExpr, Key: StringExpr or NumberExpr or NameExpr } && Same(((AssignStmt)block.Statements[i]).Targets[0], step.Left))
                    block.Statements[i] = new CompoundAssignStmt(step.Op, ((AssignStmt)block.Statements[i]).Targets[0], step.Right);
    }

    /// <summary>Two names for one value, left by merging paths, become one variable again.</summary>
    private static bool Coalesce(FunctionBody main)
    {
        var captured = new HashSet<Symbol>();
        void Visit(Node node, FunctionBody owner)
        {
            if (node is FunctionBody body) owner = body;
            if (node is NameExpr { Symbol: { } symbol } && symbol.Owner != owner) captured.Add(symbol);
            foreach (var child in SyntaxTraversal.Children(node)) Visit(child, owner);
        }
        Visit(main, main);
        var uses = SyntaxTraversal.Descendants(main).OfType<NameExpr>().Where(n => n.Symbol is not null).GroupBy(n => n.Symbol!).ToDictionary(g => g.Key, g => g.Count());
        int Mentions(IEnumerable<Node> nodes, Symbol symbol) => nodes.SelectMany(n => SyntaxTraversal.Descendants(n)).Count(n => n is NameExpr e && e.Symbol == symbol);
        void Rename(IEnumerable<Node> nodes, Symbol from, Symbol to) { foreach (var name in nodes.SelectMany(n => SyntaxTraversal.Descendants(n)).OfType<NameExpr>()) if (name.Symbol == from) name.Symbol = to; }

        foreach (var block in SyntaxTraversal.Descendants(main).OfType<LuaBlock>().ToArray())
        {
            var list = block.Statements;
            // local y = value ... x = y end: build x directly.
            if (list is [.., AssignStmt { Targets: [NameExpr { Symbol: { } x }], Values: [NameExpr { Symbol: { } y }] }] && x != y && x.Owner == y.Owner && !captured.Contains(y))
            {
                var at = list.FindIndex(s => s is LocalStmt { Names: [var name], Values.Count: 1 } && name == y);
                if (at >= 0 && Mentions(list.Skip(at).SkipLast(1), x) == 0)
                {
                    list[at] = new AssignStmt([new NameExpr("", x)], ((LocalStmt)list[at]).Values);
                    list.RemoveAt(list.Count - 1); Rename(list.Skip(at), y, x);
                    return true;
                }
            }
            // local a = value; local b; if a then b = a else ... end: a and b are the same variable.
            for (var i = 0; i + 2 < list.Count; i++)
                if (list[i] is LocalStmt { Names: [var a], Values: [var first] } && list[i + 1] is LocalStmt { Names: [var b], Values: [] }
                    && list[i + 2] is IfStmt { Clauses: [(NameExpr { Symbol: { } tested }, { Statements: [AssignStmt { Targets: [NameExpr { Symbol: { } into }], Values: [NameExpr { Symbol: { } copied }] }] })], Else: { Statements: [AssignStmt { Targets: [NameExpr { Symbol: { } made }], Values: [var fresh] }, ..] } otherwise }
                    && tested == a && copied == a && into == b && made == b && uses[a] == 2 && Mentions([fresh], b) == 0)
                {
                    list[i] = new LocalStmt([b], [first], false);
                    list[i + 2] = new IfStmt([(new UnaryExpr(UnaryOp.Not, new NameExpr("", b)), otherwise)], null);
                    list.RemoveAt(i + 1);
                    return true;
                }
        }
        return false;
    }

    /// <summary>A whole tuple stored into an existing table, where no constructor could take it.</summary>
    private static void StoreTuples(FunctionBody main)
    {
        var number = -1_000_000;
        void Visit(Node node, FunctionBody owner)
        {
            if (node is FunctionBody body) owner = body;
            foreach (var child in SyntaxTraversal.Children(node).ToArray()) Visit(child, owner);
            if (node is not LuaBlock block) return;
            for (var i = 0; i < block.Statements.Count; i++)
            {
                if (block.Statements[i] is not CallStmt { Call: CallExpr { Function: NameExpr { Name: "$setlist" }, Arguments: [var table, var from, var values] } }) continue;
                var packed = new Symbol("packed", number--) { Owner = owner, Keep = true };
                NameExpr Packed() => new("", packed);
                Expr Library(string name) => new IndexExpr(new NameExpr("table", null), Emitter.Text(name));
                block.Statements[i] = new AssignStmt([Packed()], [new CallExpr(Library("pack"), [values])]);
                block.Statements.Insert(++i, new CallStmt(new CallExpr(Library("move"), [Packed(), new NumberExpr(1), new IndexExpr(Packed(), Emitter.Text("n")), from, table])));
            }
        }
        Visit(main, main);
    }

    // ---- facts ----------------------------------------------------------------------------------------------------

    private static Dictionary<Symbol, Counts> Count(FunctionBody main)
    {
        var counts = new Dictionary<Symbol, Counts>();
        Counts Of(Symbol symbol, FunctionBody at)
        {
            if (!counts.TryGetValue(symbol, out var c)) counts[symbol] = c = new() { Home = at };
            if (c.Home != at) c.Captured = true;
            return c;
        }
        void Visit(Node node, FunctionBody at)
        {
            switch (node)
            {
                case FunctionBody body when body != at: foreach (var p in body.Parameters) Of(p, body).Writes++; Visit(body.Body, body); return;
                case AssignStmt assign:
                    foreach (var target in assign.Targets) if (target is NameExpr { Symbol: { } s }) Of(s, at).Writes++; else Visit(target, at);
                    foreach (var value in assign.Values) Visit(value, at);
                    return;
                case NumericForStmt loop: Of(loop.Variable, at).Writes++; break;
                case GenericForStmt loop: foreach (var v in loop.Variables) Of(v, at).Writes++; break;
                case NameExpr { Symbol: { } symbol }: Of(symbol, at).Reads++; return;
            }
            foreach (var child in SyntaxTraversal.Children(node)) Visit(child, at);
        }
        foreach (var p in main.Parameters) Of(p, main).Writes++;
        Visit(main.Body, main);
        return counts;
    }

    private static bool IsTemporary(Symbol symbol) => !symbol.Keep && _counts.TryGetValue(symbol, out var c) && !c.Captured;

    // ---- expressions ----------------------------------------------------------------------------------------------

    internal static Expr Negate(Expr expr) => expr switch
    {
        UnaryExpr { Op: UnaryOp.Not } not => not.Operand,
        BoolExpr b => new BoolExpr(!b.Value),
        BinaryExpr { Op: BinaryOp.Eq } e => new BinaryExpr(BinaryOp.Ne, e.Left, e.Right),
        BinaryExpr { Op: BinaryOp.Ne } e => new BinaryExpr(BinaryOp.Eq, e.Left, e.Right),
        // not (a < b) differs from a >= b for NaN, so other comparisons keep their "not".
        _ => new UnaryExpr(UnaryOp.Not, expr),
    };

    private static bool Same(Expr a, Expr b) => (a, b) switch
    {
        (NameExpr x, NameExpr y) => x.Symbol == y.Symbol && (x.Symbol is not null || x.Name == y.Name),
        (StringExpr x, StringExpr y) => x.Value.Equals(y.Value),
        (NumberExpr x, NumberExpr y) => x.Value.Equals(y.Value),
        (BoolExpr x, BoolExpr y) => x.Value == y.Value,
        (NilExpr, NilExpr) => true,
        (IndexExpr x, IndexExpr y) => Same(x.Target, y.Target) && Same(x.Key, y.Key),
        _ => false,
    };

    private static bool IsPure(Expr expr) => expr switch
    {
        NameExpr or NilExpr or BoolExpr or NumberExpr or StringExpr or VarargExpr or FunctionExpr => true,
        ParenExpr e => IsPure(e.Inner),
        BinaryExpr e => IsPure(e.Left) && IsPure(e.Right),
        UnaryExpr e => IsPure(e.Operand),
        IfExpr e => e.Clauses.All(c => IsPure(c.Condition) && IsPure(c.Value)) && IsPure(e.Else),
        TableExpr e => e.Fields.All(f => (f.Key is null || IsPure(f.Key)) && IsPure(f.Value)),
        IndexExpr { Target: NameExpr { Symbol: null } library } => Library.Contains(library.Name),
        _ => false,
    };
    internal static readonly HashSet<string> Library = ["string", "table", "math", "bit32", "buffer", "coroutine", "task", "os", "debug", "utf8", "Enum", "Vector3", "Vector2", "CFrame", "Color3", "UDim2", "UDim", "Instance", "TweenInfo", "Ray", "Rect", "Region3", "RaycastParams", "OverlapParams", "BrickColor", "NumberRange", "NumberSequence", "ColorSequence", "Random", "DateTime", "Font"];

    private static bool IsBoolean(Expr expr) => expr switch
    {
        BoolExpr or UnaryExpr { Op: UnaryOp.Not } or BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge } => true,
        BinaryExpr { Op: BinaryOp.And or BinaryOp.Or } e => IsBoolean(e.Left) && IsBoolean(e.Right),
        ParenExpr e => IsBoolean(e.Inner),
        _ => false,
    };

    private static bool HasCall(Expr expr) => !Emitter.IsQuiet(expr);
    private static bool HasIndex(Expr expr) => SyntaxTraversal.Descendants(expr, false).Any(n => n is IndexExpr);

    private static Expr Rewrite(Expr expr)
    {
        switch (expr)
        {
            case IndexExpr e: e.Target = Rewrite(e.Target); e.Key = Rewrite(e.Key); return e;
            case CallExpr e:
                e.Function = Rewrite(e.Function); List(e.Arguments);
                if (e.Function is IndexExpr { Key: StringExpr key } index && e.Arguments.Count > 0 && index.Target is NameExpr or StringExpr && e.Arguments[0] is NameExpr or StringExpr
                    && Same(((IndexExpr)e.Function).Target, e.Arguments[0]) && Printer.IsIdentifier(((StringExpr)((IndexExpr)e.Function).Key).Value))
                {
                    _changed = true;
                    return new MethodCallExpr(((IndexExpr)e.Function).Target, ((StringExpr)((IndexExpr)e.Function).Key).Value.ToLatin1(), e.Arguments.Skip(1).ToList());
                }
                return e;
            case MethodCallExpr e: e.Target = Rewrite(e.Target); List(e.Arguments); return e;
            case ParenExpr e:
                e.Inner = Rewrite(e.Inner);
                return e.Inner is VarargExpr or CallExpr or MethodCallExpr ? e : e.Inner;
            case BinaryExpr e:
                e.Left = Rewrite(e.Left); e.Right = Rewrite(e.Right);
                // The interpreter spells "if c" as "if c ~= false".
                if (e.Op is BinaryOp.Ne or BinaryOp.Eq && e.Right is BoolExpr literal && IsBoolean(e.Left)) return literal.Value == (e.Op == BinaryOp.Eq) ? e.Left : Negate(e.Left);
                // a and (b and c) means the same as a and b and c.
                if (e.Op is BinaryOp.And or BinaryOp.Or && e.Right is BinaryExpr inner && inner.Op == e.Op) return Rewrite(new BinaryExpr(e.Op, new BinaryExpr(e.Op, e.Left, inner.Left), inner.Right));
                return e;
            case UnaryExpr e:
                e.Operand = Rewrite(e.Operand);
                if (e.Op == UnaryOp.Not && e.Operand is BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Ne }) return Negate(e.Operand);
                if (e is { Op: UnaryOp.Not, Operand: UnaryExpr { Op: UnaryOp.Not, Operand: var inner2 } } && IsBoolean(inner2)) return inner2;
                return e;
            case IfExpr e:
                for (var i = 0; i < e.Clauses.Count; i++) e.Clauses[i] = (Rewrite(e.Clauses[i].Condition), Rewrite(e.Clauses[i].Value));
                e.Else = Rewrite(e.Else);
                return e;
            case TableExpr e: foreach (var f in e.Fields) { if (f.Key is not null) f.Key = Rewrite(f.Key); f.Value = Rewrite(f.Value); } return e;
            case InterpolatedStringExpr e: List(e.Parts); return e;
            case FunctionExpr e: Function(e.Body); return e;
            default: return expr;
        }
    }
    private static void List(List<Expr> list) { for (var i = 0; i < list.Count; i++) list[i] = Rewrite(list[i]); }

    // ---- statements -----------------------------------------------------------------------------------------------

    private static void Function(FunctionBody body)
    {
        Statements(body.Body, null);
        while (body.Body.Statements.LastOrDefault() is ReturnStmt { Values.Count: 0 }) body.Body.Statements.RemoveAt(body.Body.Statements.Count - 1);
    }

    private static void Statements(LuaBlock block, LuaBlock? loop)
    {
        var list = block.Statements;
        foreach (var statement in list)
            switch (statement)
            {
                case AssignStmt s: List(s.Targets); List(s.Values); break;
                case CallStmt s: s.Call = Rewrite(s.Call); break;
                case ReturnStmt s: List(s.Values); break;
                case WhileStmt s: s.Condition = Rewrite(s.Condition); Statements(s.Body, s.Body); break;
                case RepeatStmt s: Statements(s.Body, s.Body); s.Condition = Rewrite(s.Condition); break;
                case NumericForStmt s: s.Start = Rewrite(s.Start); s.Limit = Rewrite(s.Limit); if (s.Step is not null) s.Step = Rewrite(s.Step); Statements(s.Body, s.Body); break;
                case GenericForStmt s: List(s.Values); Statements(s.Body, s.Body); break;
                case DoStmt s: Statements(s.Body, loop); break;
                case IfStmt s:
                    for (var i = 0; i < s.Clauses.Count; i++) { s.Clauses[i] = (Rewrite(s.Clauses[i].Condition), s.Clauses[i].Body); Statements(s.Clauses[i].Body, null); }
                    if (s.Else is not null) Statements(s.Else, null);
                    break;
            }
        if (loop == block && list.LastOrDefault() is ContinueStmt) { list.RemoveAt(list.Count - 1); _changed = true; }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is ReturnStmt or BreakStmt or ContinueStmt && i + 1 < list.Count) { list.RemoveRange(i + 1, list.Count - i - 1); _changed = true; }
            if (list[i] is IfStmt guard && FastPath(list, i, guard)) { _changed = true; i--; continue; }
            if (list[i] is IfStmt choice) { if (Branches(list, i, choice)) { _changed = true; i = Math.Max(-1, i - 2); continue; } }
            if (list[i] is WhileStmt { Condition: BoolExpr { Value: true } } forever && Loop(list, i, forever)) { _changed = true; continue; }
            if (list[i] is AssignStmt { Targets: [NameExpr { Symbol: { } symbol }], Values: [var value] } assign)
            {
                if (value is NameExpr { Symbol: { } self } && self == symbol) { list.RemoveAt(i--); _changed = true; continue; }
                if (value is TableExpr table && i + 1 < list.Count && Constructor(list, i, symbol, table)) { _changed = true; i--; continue; }
                if (symbol.Keep && _counts[symbol] is { Reads: 0 } && !HasCall(value) && !HasIndex(value) && value is not NilExpr) { list.RemoveAt(i--); _changed = true; continue; }
                if (IsTemporary(symbol))
                {
                    var c = _counts[symbol];
                    if (c.Reads == 0 && !HasCall(value) && !HasIndex(value)) { list.RemoveAt(i--); _changed = true; continue; }
                    if (c.Reads == 0 && value is CallExpr or MethodCallExpr) { list[i] = new CallStmt(value); _changed = true; continue; }
                    if (c is { Reads: 1, Writes: 1 } && i + 1 < list.Count && Inline(list[i + 1], symbol, value)) { list.RemoveAt(i--); c.Reads = c.Writes = 0; _changed = true; i = Math.Max(-1, i - 1); continue; }
                    if (Logical(list, i, symbol, assign)) { _changed = true; i--; continue; }
                }
            }
        }
    }

    /// <summary>
    /// The obfuscator puts a closed form in front of simple loops: <c>if n == n and n >= 1 and n &lt;= K then shortcut else loop end</c>
    /// with <c>n = tonumber(x)</c>. The loop is the original code and handles every input, so it is what remains.
    /// </summary>
    private static bool FastPath(List<Stmt> list, int i, IfStmt guard)
    {
        if (guard.Clauses is not [var (condition, shortcut)] || i == 0) return false;
        var tests = new List<Expr>();
        void Split(Expr e) { if (e is BinaryExpr { Op: BinaryOp.And } b) { Split(b.Left); Split(b.Right); } else tests.Add(e); }
        Split(condition);
        if (tests.OfType<BinaryExpr>().FirstOrDefault(t => t.Op == BinaryOp.Eq && t.Left is NameExpr { Symbol: { } x } && t.Right is NameExpr { Symbol: { } y } && x == y)?.Left is not NameExpr { Symbol: { } number }) return false;
        if (!tests.All(t => t is BinaryExpr { Left: NameExpr { Symbol: { } s } } && s == number) || !tests.Any(t => t is BinaryExpr { Op: BinaryOp.Le or BinaryOp.Lt, Right: NumberExpr })) return false;
        if (list[i - 1] is not AssignStmt { Targets: [NameExpr { Symbol: { } defined }], Values: [CallExpr { Function: NameExpr { Symbol: null, Name: "tonumber" } }] } || defined != number) return false;
        if (guard.Else is { } general) { list.RemoveAt(i); list.InsertRange(i, general.Statements); }
        else if (Leaves(shortcut)) list.RemoveAt(i);
        else return false;
        if (!list.Skip(i).Any(s => Emitter.Mentions(s, number))) list.RemoveAt(i - 1);
        return true;
    }

    private static bool Branches(List<Stmt> list, int i, IfStmt choice)
    {
        if (choice.Else is { Statements.Count: 0 }) { choice.Else = null; return true; }
        if (choice.Clauses.Count > 1 && choice.Else is { Statements: [IfStmt more] }) { list[i] = new IfStmt([.. choice.Clauses, .. more.Clauses], more.Else); return true; }
        if (choice.Clauses is not [var (condition, body)]) return false;
        if (body.Statements.Count == 0)
        {
            if (choice.Else is null) return false;
            list[i] = new IfStmt([(Negate(condition), choice.Else)], null);
            return true;
        }
        // if a then if b then X end end  ->  if a and b then X end
        if (choice.Else is null && body.Statements is [IfStmt { Else: null, Clauses: [var (inner, innerBody)] }])
        { list[i] = new IfStmt([(new BinaryExpr(BinaryOp.And, condition, inner), innerBody)], null); return true; }
        // else if  ->  elseif
        if (choice.Else is { Statements: [IfStmt nested] })
        {
            choice.Clauses.AddRange(nested.Clauses);
            list[i] = new IfStmt(choice.Clauses, nested.Else);
            return true;
        }
        // Both arms set the same variable: it is a conditional value.
        if (choice.Clauses.Count == 1 && choice.Else is { Statements: [AssignStmt { Targets: [NameExpr { Symbol: { } a }], Values: [var x] }] } && body.Statements is [AssignStmt { Targets: [NameExpr { Symbol: { } b }], Values: [var y] }] && a == b && (!a.Keep || Same(condition, x) || Same(condition, y)))
        {
            var target = new NameExpr("", a);
            Expr merged = Same(condition, y) && IsPure(y) ? new BinaryExpr(BinaryOp.Or, y, x)
                : Same(condition, x) && IsPure(x) ? new BinaryExpr(BinaryOp.And, x, y)
                : condition is UnaryExpr { Op: UnaryOp.Not } not && Same(not.Operand, y) && IsPure(y) ? new BinaryExpr(BinaryOp.And, y, x)
                : new IfExpr([(condition, y)], x);
            list[i] = new AssignStmt([target], [merged]);
            return true;
        }
        // An arm that always leaves needs no else.
        if (choice.Else is { } other && Leaves(body))
        { list.InsertRange(i + 1, other.Statements); choice.Else = null; return true; }
        if (choice.Else is { } tail && Leaves(tail) && !Leaves(body))
        { list[i] = new IfStmt([(Negate(condition), tail)], null); list.InsertRange(i + 1, body.Statements); return true; }
        return false;
    }

    private static bool Leaves(LuaBlock block) => block.Statements.LastOrDefault() switch
    {
        ReturnStmt or BreakStmt or ContinueStmt => true,
        IfStmt { Else: { } other } s => Leaves(other) && s.Clauses.All(c => Leaves(c.Body)),
        _ => false,
    };

    /// <summary><c>x = a; if x then x = b end</c> is <c>x = a and b</c>.</summary>
    private static bool Logical(List<Stmt> list, int i, Symbol symbol, AssignStmt first)
    {
        if (i + 1 >= list.Count || list[i + 1] is not IfStmt { Else: null, Clauses: [var (condition, body)] }) return false;
        if (body.Statements is not [AssignStmt { Targets: [NameExpr { Symbol: { } target }], Values: [var second] }] || target != symbol || Emitter.Mentions(second, symbol)) return false;
        BinaryOp op;
        if (condition is NameExpr { Symbol: { } s } && s == symbol) op = BinaryOp.And;
        else if (condition is UnaryExpr { Op: UnaryOp.Not, Operand: NameExpr { Symbol: { } n } } && n == symbol) op = BinaryOp.Or;
        else return false;
        first.Values[0] = new BinaryExpr(op, first.Values[0], second);
        list.RemoveAt(i + 1);
        return true;
    }

    /// <summary>Moves field assignments that directly follow a constructor into it.</summary>
    private static bool Constructor(List<Stmt> list, int i, Symbol symbol, TableExpr table)
    {
        var next = list[i + 1];
        if (next is CallStmt { Call: CallExpr { Function: NameExpr { Name: "$setlist" }, Arguments: [NameExpr { Symbol: { } owner }, NumberExpr from, var tail] } } && owner == symbol)
        {
            if (table.Fields.Any(f => f.Kind != TableFieldKind.Positional) || from.Value != table.Fields.Count + 1) return false;
            table.Fields.Add(new(TableFieldKind.Positional, null, tail));
            list.RemoveAt(i + 1);
            return true;
        }
        if (next is not AssignStmt { Targets: [IndexExpr { Target: NameExpr { Symbol: { } target }, Key: var key }], Values: [var value] } || target != symbol) return false;
        if (Emitter.Mentions(value, symbol) || Emitter.Mentions(key, symbol)) return false;
        if (table.Fields.LastOrDefault() is { Kind: TableFieldKind.Positional, Value: CallExpr or MethodCallExpr or VarargExpr }) return false;
        var positional = table.Fields.Count(f => f.Kind == TableFieldKind.Positional);
        if (key is NumberExpr number && number.Value == positional + 1) table.Fields.Add(new(TableFieldKind.Positional, null, value is CallExpr or MethodCallExpr or VarargExpr ? new ParenExpr(value) : value));
        else
        {
            if (table.Fields.Any(f => f.Key is not null && Same(f.Key, key)) || key is NumberExpr or NilExpr && value is NilExpr) return false;
            table.Fields.Add(key is StringExpr text && Printer.IsIdentifier(text.Value) ? new(TableFieldKind.Named, key, value) : new(TableFieldKind.Keyed, key, value));
        }
        list.RemoveAt(i + 1);
        return true;
    }

    private static bool Loop(List<Stmt> list, int i, WhileStmt forever)
    {
        var body = forever.Body.Statements;
        if (body.FirstOrDefault() is IfStmt { Else: null, Clauses: [(var exit, { Statements: [BreakStmt] })] })
        {
            body.RemoveAt(0);
            list[i] = new WhileStmt(Negate(exit), forever.Body);
            return true;
        }
        if (body.LastOrDefault() is IfStmt { Else: null, Clauses: [(var done, { Statements: [BreakStmt] })] } && !Continues(forever.Body))
        {
            body.RemoveAt(body.Count - 1);
            list[i] = new RepeatStmt(forever.Body, done);
            return true;
        }
        // The body runs once: the loop was only a join point.
        if (Leaves(forever.Body) && !Continues(forever.Body) && body[^1] is BreakStmt && Breaks(forever.Body) == 1)
        {
            body.RemoveAt(body.Count - 1);
            list.RemoveAt(i); list.InsertRange(i, body);
            return true;
        }
        return false;
    }

    private static int Breaks(LuaBlock block) => block.Statements.Sum(s => s switch { BreakStmt => 1, IfStmt f => f.Clauses.Sum(c => Breaks(c.Body)) + (f.Else is null ? 0 : Breaks(f.Else)), DoStmt d => Breaks(d.Body), _ => 0 });
    private static bool Continues(LuaBlock block) => block.Statements.Any(s => s switch { ContinueStmt => true, IfStmt f => f.Clauses.Any(c => Continues(c.Body)) || f.Else is not null && Continues(f.Else), DoStmt d => Continues(d.Body), _ => false });

    // ---- inlining -------------------------------------------------------------------------------------------------

    /// <summary>Puts <paramref name="value"/> at the only use of <paramref name="symbol"/> when nothing it could affect is evaluated first.</summary>
    private static bool Inline(Stmt statement, Symbol symbol, Expr value)
    {
        if (value is FunctionExpr && statement is not (AssignStmt or ReturnStmt)) return false;
        var call = HasCall(value);
        var reads = call || HasIndex(value) && !IsPure(value);
        var single = value is CallExpr or MethodCallExpr or VarargExpr;
        var blocked = false; var done = false;

        void Slot(Func<Expr> get, Action<Expr> set, bool conditional, bool open)
        {
            if (done || blocked) return;
            var expr = get();
            if (expr is NameExpr { Symbol: { } s } && s == symbol)
            {
                if (conditional && reads) { blocked = true; return; }
                set(single && open ? new ParenExpr(value) : value);
                done = true;
                return;
            }
            switch (expr)
            {
                case FunctionExpr: if (Emitter.Mentions(expr, symbol)) blocked = true; return;
                case IndexExpr e: Slot(() => e.Target, v => e.Target = v, conditional, false); Slot(() => e.Key, v => e.Key = v, conditional, false); if (!done && call && !IsPure(e)) blocked = true; return;
                case CallExpr e: Slot(() => e.Function, v => e.Function = v, conditional, false); Args(e.Arguments, conditional); if (!done && reads) blocked = true; return;
                case MethodCallExpr e: Slot(() => e.Target, v => e.Target = v, conditional, false); Args(e.Arguments, conditional); if (!done && reads) blocked = true; return;
                case ParenExpr e: Slot(() => e.Inner, v => e.Inner = v, conditional, false); return;
                case UnaryExpr e: Slot(() => e.Operand, v => e.Operand = v, conditional, false); return;
                case BinaryExpr e: Slot(() => e.Left, v => e.Left = v, conditional, false); Slot(() => e.Right, v => e.Right = v, conditional || e.Op is BinaryOp.And or BinaryOp.Or, false); return;
                case IfExpr e:
                    for (var i = 0; i < e.Clauses.Count; i++)
                    {
                        var at = i;
                        Slot(() => e.Clauses[at].Condition, v => e.Clauses[at] = (v, e.Clauses[at].Value), conditional || at > 0, false);
                        Slot(() => e.Clauses[at].Value, v => e.Clauses[at] = (e.Clauses[at].Condition, v), true, false);
                    }
                    Slot(() => e.Else, v => e.Else = v, true, false);
                    return;
                case TableExpr e:
                    for (var i = 0; i < e.Fields.Count; i++) { var f = e.Fields[i]; if (f.Key is not null) Slot(() => f.Key!, v => f.Key = v, conditional, false); Slot(() => f.Value, v => f.Value = v, conditional, f.Kind == TableFieldKind.Positional && i == e.Fields.Count - 1); }
                    return;
                case InterpolatedStringExpr e: Args(e.Parts, conditional); return;
            }
        }
        void Args(List<Expr> list, bool conditional) { for (var i = 0; i < list.Count; i++) { var at = i; Slot(() => list[at], v => list[at] = v, conditional, at == list.Count - 1); } }

        switch (statement)
        {
            case AssignStmt s:
                foreach (var target in s.Targets) if (target is IndexExpr index) { Slot(() => index.Target, v => index.Target = v, false, false); Slot(() => index.Key, v => index.Key = v, false, false); }
                for (var i = 0; i < s.Values.Count; i++) { var at = i; Slot(() => s.Values[at], v => s.Values[at] = v, false, at == s.Values.Count - 1 && s.Targets.Count > s.Values.Count); }
                break;
            case CallStmt s: { Expr call2 = s.Call; Slot(() => call2, v => call2 = v, false, false); break; }
            case ReturnStmt s: Args(s.Values, false); break;
            case IfStmt s: Slot(() => s.Clauses[0].Condition, v => s.Clauses[0] = (v, s.Clauses[0].Body), false, false); break;
            case NumericForStmt s: Slot(() => s.Start, v => s.Start = v, false, false); Slot(() => s.Limit, v => s.Limit = v, false, false); if (s.Step is not null) Slot(() => s.Step, v => s.Step = v, false, false); break;
            case GenericForStmt s: Args(s.Values, false); break;
        }
        return done;
    }
}
