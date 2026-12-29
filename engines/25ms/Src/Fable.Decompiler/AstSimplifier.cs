using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;
using LuaBlock = Fable.Luau.Syntax.Block;

namespace Fable.Decompiler;

/// <summary>
/// Cleans source that was obfuscated as text rather than compiled: opaque comparisons, split strings, computed constants and code
/// that can never run.
/// </summary>
public static class AstSimplifier
{
    /// <param name="fold">Optional extra folding, for helpers only the engine can evaluate.</param>
    public static void Run(FunctionBody function, Func<Expr, Expr?>? fold = null)
    {
        for (var round = 0; round < 50; round++)
        {
            var pass = new Pass(function, fold);
            pass.Function(function);
            if (!pass.Changed) return;
        }
    }

    private sealed class Pass
    {
        private readonly Func<Expr, Expr?>? _fold;
        private readonly Dictionary<Symbol, int> _writes = [], _reads = [];
        private readonly Dictionary<Symbol, Expr> _known = [];
        private readonly HashSet<Symbol> _objects = [];
        public bool Changed;

        public Pass(FunctionBody function, Func<Expr, Expr?>? fold)
        {
            _fold = fold;
            void Write(Expr target) { if (target is NameExpr { Symbol: { } s }) _writes[s] = _writes.GetValueOrDefault(s) + 1; }
            foreach (var node in SyntaxTraversal.Descendants(function))
                switch (node)
                {
                    case AssignStmt s: foreach (var target in s.Targets) Write(target); break;
                    case CompoundAssignStmt s: Write(s.Target); break;
                    case FunctionStmt s: Write(s.Target); break;
                    case NameExpr { Symbol: { } symbol }: _reads[symbol] = _reads.GetValueOrDefault(symbol) + 1; break;
                }
            // Names bound once to something whose identity or value is certain. Plain literals stay named: people write those.
            foreach (var local in SyntaxTraversal.Descendants(function).OfType<LocalStmt>())
                for (var i = 0; i < local.Names.Count && i < local.Values.Count; i++)
                {
                    var symbol = local.Names[i];
                    if (_writes.ContainsKey(symbol)) continue;
                    if (local.Values[i] is TableExpr { Fields.Count: 0 }) _objects.Add(symbol);
                    else if (Expr(local.Values[i]) is var value && value is BoolExpr or NumberExpr or StringExpr or NilExpr && local.Values[i] is not (NumberExpr or StringExpr or NilExpr)) _known[symbol] = value;
                }
            Changed = false;
        }

        public void Function(FunctionBody body) => Statements(body.Body);

        private void Statements(LuaBlock block)
        {
            var list = block.Statements;
            for (var i = 0; i < list.Count; i++)
                switch (list[i])
                {
                    case LocalStmt s:
                        Values(s.Values);
                        // A name nobody reads, whose value does nothing, only hides the rest.
                        if (s.Names.All(n => !_reads.ContainsKey(n)) && s.Values.All(Harmless)) { list.RemoveAt(i--); Changed = true; }
                        else if (s.Names.Count == s.Values.Count && s.Names.Count > 1)
                            for (var n = s.Names.Count - 1; n >= 0 && s.Names.Count > 1; n--)
                                if (!_reads.ContainsKey(s.Names[n]) && Harmless(s.Values[n])) { s.Names.RemoveAt(n); s.Values.RemoveAt(n); Changed = true; }
                        break;
                    case AssignStmt s: Values(s.Targets, target: true); Values(s.Values); break;
                    case CompoundAssignStmt s: s.Target = Target(s.Target); s.Value = Expr(s.Value); break;
                    case CallStmt s: s.Call = Expr(s.Call); break;
                    case ReturnStmt s: Values(s.Values); if (i + 1 < list.Count) { list.RemoveRange(i + 1, list.Count - i - 1); Changed = true; } break;
                    case DoStmt s:
                        Statements(s.Body);
                        if (!s.Body.Statements.Any(x => x is LocalStmt or LocalFunctionStmt) && !(s.Body.Statements.LastOrDefault() is ReturnStmt or BreakStmt or ContinueStmt && i + 1 < list.Count)) { list.RemoveAt(i); list.InsertRange(i--, s.Body.Statements); Changed = true; }
                        break;
                    case WhileStmt s:
                        s.Condition = Expr(s.Condition);
                        if (s.Condition is BoolExpr { Value: false } or NilExpr) { list.RemoveAt(i--); Changed = true; } else Statements(s.Body);
                        break;
                    case RepeatStmt s: Statements(s.Body); s.Condition = Expr(s.Condition); break;
                    case NumericForStmt s: s.Start = Expr(s.Start); s.Limit = Expr(s.Limit); if (s.Step is not null) s.Step = Expr(s.Step); Statements(s.Body); break;
                    case GenericForStmt s: Values(s.Values); Statements(s.Body); break;
                    case FunctionStmt s: Function(s.Body); break;
                    case LocalFunctionStmt s: if (!_reads.ContainsKey(s.Name)) { list.RemoveAt(i--); Changed = true; } else Function(s.Body); break;
                    case IfStmt s:
                    {
                        for (var c = 0; c < s.Clauses.Count; c++)
                        {
                            var (condition, body) = s.Clauses[c]; condition = Expr(condition); s.Clauses[c] = (condition, body);
                            if (Truth(condition) is not { } truth) { Statements(body); continue; }
                            Changed = true;
                            if (!truth) { s.Clauses.RemoveAt(c--); continue; }
                            s.Clauses.RemoveRange(c, s.Clauses.Count - c); s.Else = body; break;
                        }
                        if (s.Else is not null) Statements(s.Else);
                        if (s.Clauses.Count == 0) { list[i] = new DoStmt(s.Else ?? new LuaBlock()); i--; }
                        break;
                    }
                    case TypeStmt: list.RemoveAt(i--); break;
                }
        }

        private void Values(List<Expr> values, bool target = false) { for (var i = 0; i < values.Count; i++) values[i] = target ? Target(values[i]) : Expr(values[i]); }
        private Expr Target(Expr expr) { if (expr is IndexExpr e) { e.Target = Expr(e.Target); e.Key = Expr(e.Key); } return expr; }

        private static bool Harmless(Expr expr) => expr switch
        {
            NilExpr or BoolExpr or NumberExpr or StringExpr or NameExpr or FunctionExpr => true,
            TableExpr e => e.Fields.All(f => (f.Key is null || Harmless(f.Key)) && Harmless(f.Value)),
            ParenExpr e => Harmless(e.Inner),
            _ => false,
        };
        private static bool? Truth(Expr expr) => expr switch { NilExpr or BoolExpr { Value: false } => false, BoolExpr or NumberExpr or StringExpr or TableExpr or FunctionExpr => true, _ => null };
        private Expr Now(Expr expr) { Changed = true; return expr; }

        private Expr Expr(Expr expr)
        {
            switch (expr)
            {
                case NameExpr { Symbol: { } symbol } when _known.TryGetValue(symbol, out var value): return Now(Cloner.Clone(value));
                case ParenExpr e: e.Inner = Expr(e.Inner); return e.Inner is CallExpr or MethodCallExpr or VarargExpr ? e : Now(e.Inner);
                case CastExpr e: return Now(new ParenExpr(Expr(e.Inner)));
                case IndexExpr e: e.Target = Expr(e.Target); e.Key = Expr(e.Key); break;
                case CallExpr e: e.Function = Expr(e.Function); Values(e.Arguments); break;
                case MethodCallExpr e: e.Target = Expr(e.Target); Values(e.Arguments); break;
                case FunctionExpr e: Function(e.Body); break;
                case TableExpr e: foreach (var f in e.Fields) { if (f.Key is not null) f.Key = Expr(f.Key); f.Value = Expr(f.Value); } break;
                case InterpolatedStringExpr e:
                    Values(e.Parts);
                    if (e.Parts.All(p => p is StringExpr)) return Now(new StringExpr(e.Parts.Select((p, i) => LuaString.Concat(((StringExpr)p).Value, e.Segments[i + 1])).Aggregate(e.Segments[0], LuaString.Concat)));
                    break;
                case IfExpr e:
                    for (var i = 0; i < e.Clauses.Count; i++)
                    {
                        var condition = Expr(e.Clauses[i].Condition); e.Clauses[i] = (condition, Expr(e.Clauses[i].Value));
                        if (Truth(condition) is not { } truth) continue;
                        if (!truth) { e.Clauses.RemoveAt(i--); Changed = true; continue; }
                        e.Else = e.Clauses[i].Value; e.Clauses.RemoveRange(i, e.Clauses.Count - i); Changed = true;
                    }
                    e.Else = Expr(e.Else);
                    if (e.Clauses.Count == 0) return Now(e.Else);
                    break;
                case UnaryExpr e:
                    e.Operand = Expr(e.Operand);
                    if (e.Op == UnaryOp.Not && Truth(e.Operand) is { } known && Harmless(e.Operand)) return Now(new BoolExpr(!known));
                    if (e is { Op: UnaryOp.Neg, Operand: UnaryExpr { Op: UnaryOp.Neg, Operand: var twice } } && twice is NumberExpr) return Now(twice);
                    if (e is { Op: UnaryOp.Len, Operand: StringExpr text }) return Now(new NumberExpr(text.Value.Length));
                    break;
                case BinaryExpr e:
                    e.Left = Expr(e.Left); e.Right = Expr(e.Right);
                    if (Fold(e) is { } folded) return Now(folded);
                    break;
            }
            return _fold?.Invoke(expr) is { } extra ? Now(extra) : expr;
        }

        private static double? Number(Expr e) => e switch { NumberExpr n => n.Value, UnaryExpr { Op: UnaryOp.Neg, Operand: NumberExpr n } => -n.Value, _ => null };

        private Expr? Fold(BinaryExpr e)
        {
            // A table made on the spot equals itself and nothing else.
            if (e.Op is BinaryOp.Eq or BinaryOp.Ne && e.Left is NameExpr { Symbol: { } a } && e.Right is NameExpr { Symbol: { } b } && _objects.Contains(a) && _objects.Contains(b)) return new BoolExpr(a == b == (e.Op == BinaryOp.Eq));
            if (e.Op is BinaryOp.And or BinaryOp.Or && Truth(e.Left) is { } truth && Harmless(e.Left)) return truth == (e.Op == BinaryOp.And) ? e.Right : e.Left;
            if (e.Op == BinaryOp.Concat && e.Right is StringExpr tail)
            {
                if (e.Left is StringExpr head) return new StringExpr(LuaString.Concat(head.Value, tail.Value));
                if (e.Left is BinaryExpr { Op: BinaryOp.Concat, Right: StringExpr middle } inner) return new BinaryExpr(BinaryOp.Concat, inner.Left, new StringExpr(LuaString.Concat(middle.Value, tail.Value)));
            }
            if (e.Op == BinaryOp.Concat && e is { Left: StringExpr first, Right: BinaryExpr { Op: BinaryOp.Concat, Left: StringExpr second } rest }) return new BinaryExpr(BinaryOp.Concat, new StringExpr(LuaString.Concat(first.Value, second.Value)), rest.Right);
            if (e.Op is BinaryOp.Eq or BinaryOp.Ne && e.Left is StringExpr s && e.Right is StringExpr t) return new BoolExpr(s.Value.Equals(t.Value) == (e.Op == BinaryOp.Eq));
            if (Number(e.Left) is not { } x || Number(e.Right) is not { } y) return null;
            switch (e.Op)
            {
                case BinaryOp.Eq: return new BoolExpr(x == y); case BinaryOp.Ne: return new BoolExpr(x != y);
                case BinaryOp.Lt: return new BoolExpr(x < y); case BinaryOp.Le: return new BoolExpr(x <= y);
                case BinaryOp.Gt: return new BoolExpr(x > y); case BinaryOp.Ge: return new BoolExpr(x >= y);
                case BinaryOp.Concat or BinaryOp.And or BinaryOp.Or: return null;
            }
            var result = LuaMachine.Arith(e.Op, x, y);
            return double.IsFinite(result) ? Emitter.Literal(result) : null;
        }
    }
}
