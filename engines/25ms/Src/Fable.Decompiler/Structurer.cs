using Fable.Luau;
using Fable.Luau.Syntax;


using LuaBlock = Fable.Luau.Syntax.Block;

namespace Fable.Decompiler;

/// <summary>Region structuring: natural loops and immediate postdominators, with short tails repeated where paths share them.</summary>
internal sealed partial class Emitter
{
    private const int MaxStatements = 400_000;

    private sealed record LoopScope(Block Header, Block? Exit, HashSet<Block> Nodes);

    private readonly Dictionary<Block, HashSet<Block>> _loops = [];
    private Dictionary<Block, int> _order = [];
    private int _emitted;

    /// <summary>Two tests in a row that share a way out are one compound condition.</summary>
    private void MergeConditions()
    {
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var first in _ssa.Blocks)
            {
                if (first.Exit != ExitKind.Branch || first.Numeric is not null || first.Iterator is not null || first.Then == first.Else) continue;
                foreach (var onTrue in new[] { true, false })
                {
                    var second = onTrue ? first.Then! : first.Else!; var shared = onTrue ? first.Else! : first.Then!;
                    if (second == first || second.Exit != ExitKind.Branch || second.Numeric is not null || second.Iterator is not null || second.Preds.Count != 1 || second.Phis.Count != 0 || _bodies[second].Statements.Count != 0) continue;
                    if (second.Then != shared && second.Else != shared || second.Then == second.Else || shared.Phis.Count != 0) continue;
                    var a = _bodies[first].Condition!; var b = _bodies[second].Condition!;
                    var next = second.Then == shared ? second.Else! : second.Then!;
                    // first ? second : shared     ->  a and b    (second leaves to shared when false)
                    // first ? shared : second     ->  a or b     (second leaves to shared when true)
                    if (onTrue) { if (second.Then == shared) b = Tidy.Negate(b); a = new BinaryExpr(BinaryOp.And, a, b); first.Then = next; }
                    else { if (second.Else == shared) b = Tidy.Negate(b); a = new BinaryExpr(BinaryOp.Or, a, b); first.Else = next; }
                    _bodies[first] = (_bodies[first].Statements, a);
                    shared.Preds.Remove(second); next.Preds.Remove(second); next.Preds.Add(first);
                    foreach (var phi in next.Phis) for (var i = 0; i < phi.Inputs.Count; i++) if (phi.Inputs[i].From == second) phi.Inputs[i] = (first, phi.Inputs[i].Value);
                    _ssa.Blocks.Remove(second);
                    changed = true;
                    break;
                }
                if (changed) break;
            }
        }
    }

    private void Structure(LuaBlock output)
    {
        MergeConditions();
        _order = _ssa.Blocks.Select((b, i) => (b, i)).ToDictionary(p => p.b, p => p.i);
        var dominators = Ssa.Dominators(_ssa.Entry, _ssa.Blocks, _order);
        bool Dominates(Block a, Block b) { for (Block? at = b; at is not null; at = dominators.GetValueOrDefault(at)) if (at == a) return true; return false; }
        foreach (var block in _ssa.Blocks)
            foreach (var header in block.Successors.Where(s => _order[s] <= _order[block]))
            {
                if (!Dominates(header, block)) throw new AnalysisException("DECOMPILE_IRREDUCIBLE", "The recovered control flow has a loop with two entries.");
                if (!_loops.TryGetValue(header, out var nodes)) _loops[header] = nodes = [header];
                var work = new Stack<Block>([block]);
                while (work.TryPop(out var node)) if (nodes.Add(node)) foreach (var pred in node.Preds) work.Push(pred);
            }
        Emit(_ssa.Entry, null, null, output, _ssa.Blocks.ToHashSet());
    }

    /// <summary>Successors inside a region: inner loops collapse to one node, leaving edges disappear.</summary>
    private IEnumerable<Block> Next(Block block, HashSet<Block> region, Block? header)
    {
        IEnumerable<Block> successors = block != header && _loops.TryGetValue(block, out var inner) && inner.Count < region.Count
            ? inner.SelectMany(n => n.Successors).Where(n => !inner.Contains(n)).Distinct() : block.Successors;
        return successors.Where(n => n != header && region.Contains(n));
    }

    private readonly Dictionary<HashSet<Block>, Dictionary<Block, Block?>> _joins = new(ReferenceEqualityComparer.Instance);

    /// <summary>Immediate postdominators within a region.</summary>
    private Dictionary<Block, Block?> Joins(HashSet<Block> region, Block? header)
    {
        if (_joins.TryGetValue(region, out var known)) return known;
        var order = region.OrderByDescending(b => _order[b]).ToArray();
        var depth = new Dictionary<Block, int>();
        var join = new Dictionary<Block, Block?>();
        Block? Meet(Block? a, Block? b)
        {
            while (a != b)
            {
                if (a is null || b is null) return null;
                if (depth[a] > depth[b]) a = join[a]; else if (depth[b] > depth[a]) b = join[b]; else { a = join[a]; b = join[b]; }
            }
            return a;
        }
        foreach (var block in order)
        {
            var live = Next(block, region, header).Where(join.ContainsKey).Where(s => !Dies(s)).ToArray();
            Block? result = null;
            var first = true;
            foreach (var next in live) { result = first ? next : Meet(result, next); first = false; }
            join[block] = result;
            depth[block] = result is null ? 0 : depth[result] + 1;
        }
        return _joins[region] = join;
    }

    /// <summary>Straight-line exits do not take part in deciding where branches meet again.</summary>
    private static bool Dies(Block block) => block.Exit is ExitKind.Return or ExitKind.Throw or ExitKind.Trap && block.Preds.Count == 1;

    private void Emit(Block? block, Block? follow, LoopScope? loop, LuaBlock output, HashSet<Block> region)
    {
        var entering = loop?.Header;
        var first = true;
        while (block is not null && block != follow)
        {
            if (!(first && block == entering && output.Statements.Count == 0 && loop!.Header == block && region == loop.Nodes))
            {
                if (loop is not null && block == loop.Header) { output.Statements.Add(new ContinueStmt()); return; }
            }
            if (loop is not null && block == loop.Exit) { output.Statements.Add(new BreakStmt()); return; }
            if (++_emitted > MaxStatements) throw new AnalysisException("DECOMPILE_SIZE", "Structuring repeated too much code.");

            if (_loops.TryGetValue(block, out var nodes) && !(loop?.Header == block))
            {
                if (block.Numeric is { } numeric)
                {
                    var (start, limit, step) = _bounds[block] is [var x, var y, var z] ? (Clone(x), Clone(y), Clone(z)) : throw new InvalidOperationException();
                    var steps = new LuaBlock();
                    if (numeric.Body != block) Emit(numeric.Body, block, new(block, numeric.Exit, nodes), steps, nodes);
                    output.Statements.Add(new NumericForStmt(SymbolOf(numeric.Variable), start, limit, step is NumberExpr { Value: 1 } ? null : step, steps));
                    block = numeric.Exit; first = false;
                    continue;
                }
                if (block.Iterator is { } iterator)
                {
                    var steps = new LuaBlock();
                    if (iterator.Body != block) Emit(iterator.Body, block, new(block, iterator.Exit, nodes), steps, nodes);
                    output.Statements.Add(new GenericForStmt(iterator.Variables.Select(SymbolOf).ToList(), _bounds[block].Select(Clone).ToList(), steps));
                    block = iterator.Exit; first = false;
                    continue;
                }
                var exit = LoopExit(block, nodes, region, loop?.Header);
                var body = new LuaBlock();
                Emit(block, null, new(block, exit, nodes), body, nodes);
                output.Statements.Add(new WhileStmt(new BoolExpr(true), body));
                block = exit; first = false;
                continue;
            }

            first = false;
            var (statements, condition) = _bodies[block];
            output.Statements.AddRange(statements.Select(Copy));
            if (block.Exit != ExitKind.Branch) { block = block.Then; if (block is null) return; continue; }

            var join = Joins(region, loop?.Header).GetValueOrDefault(block);
            LuaBlock then = new(), other = new();
            // Leaving the region from inside a branch is expressed by the loop scope, or by repeating the shared tail.
            Emit(block.Then, join, loop, then, region);
            Emit(block.Else, join, loop, other, region);
            var test = Clone(condition!);
            if (then.Statements.Count == 0 && other.Statements.Count == 0) { if (!IsQuiet(test)) output.Statements.Add(new AssignStmt([Name(NewSymbol("_"))], [test])); }
            else if (then.Statements.Count == 0) output.Statements.Add(new IfStmt([(Tidy.Negate(test), other)], null));
            else output.Statements.Add(new IfStmt([(test, then)], other.Statements.Count == 0 ? null : other));
            block = join;
            if (block is null) return;
        }
    }

    private Block? LoopExit(Block header, HashSet<Block> nodes, HashSet<Block> region, Block? outer)
    {
        var exits = nodes.SelectMany(n => n.Successors).Where(n => !nodes.Contains(n)).Distinct().ToArray();
        if (exits.Length <= 1) return exits.FirstOrDefault();
        var inside = exits.Where(e => region.Contains(e) && e != outer).ToArray();
        if (inside.Length == 0) return null;
        // The place every way out finally reaches; failing that, the way out most code follows.
        var joins = Joins(region, outer);
        foreach (var candidate in inside.OrderBy(e => _order[e]))
            if (inside.All(e => Dies(e) || Reaches(e, candidate))) return candidate;
        return inside.OrderByDescending(e => e.Preds.Count(nodes.Contains)).ThenByDescending(e => _order[e]).First();
        bool Reaches(Block from, Block to) { for (Block? at = from; at is not null; at = joins.GetValueOrDefault(at)) if (at == to) return true; return false; }
    }

    internal static bool IsQuiet(Expr expr) => !SyntaxTraversal.Descendants(expr, false).Any(n => n is CallExpr or MethodCallExpr);

    // A block reached twice is written twice, so its syntax must not be shared.
    private readonly HashSet<Node> _used = new(ReferenceEqualityComparer.Instance);
    private Stmt Copy(Stmt statement) => _used.Add(statement) ? statement : Cloner.Clone(statement);
    private Expr Clone(Expr expr) => _used.Add(expr) ? expr : Cloner.Clone(expr);
}

public static class Cloner
{
    private static int _copies;
    public static LuaBlock Clone(LuaBlock block) { var copy = new LuaBlock(); copy.Statements.AddRange(block.Statements.Select(Clone)); return copy; }

    public static FunctionBody Clone(FunctionBody body)
    {
        var copy = new FunctionBody { IsVararg = body.IsVararg, IsMethod = body.IsMethod, Name = body.Name, Body = Clone(body.Body) };
        // The copy owns its own variables.
        var fresh = new Dictionary<Symbol, Symbol>();
        Symbol Map(Symbol symbol) => symbol.Owner != body ? symbol : fresh.TryGetValue(symbol, out var own) ? own : fresh[symbol] = new Symbol(symbol.Name, Interlocked.Decrement(ref _copies)) { Owner = copy, Keep = symbol.Keep };
        copy.Parameters.AddRange(body.Parameters.Select(Map));
        foreach (var node in SyntaxTraversal.Descendants(copy.Body))
            switch (node)
            {
                case NameExpr { Symbol: { } symbol } name: name.Symbol = Map(symbol); break;
                case LocalStmt local: for (var i = 0; i < local.Names.Count; i++) local.Names[i] = Map(local.Names[i]); break;
                case LocalFunctionStmt local: local.Name = Map(local.Name); break;
                case NumericForStmt loop: loop.Variable = Map(loop.Variable); break;
                case GenericForStmt loop: for (var i = 0; i < loop.Variables.Count; i++) loop.Variables[i] = Map(loop.Variables[i]); break;
            }
        return copy;
    }

    public static Stmt Clone(Stmt statement) => statement switch
    {
        LocalStmt s => new LocalStmt([.. s.Names], s.Values.Select(Clone).ToList(), s.IsConst),
        AssignStmt s => new AssignStmt(s.Targets.Select(Clone).ToList(), s.Values.Select(Clone).ToList()),
        CompoundAssignStmt s => new CompoundAssignStmt(s.Op, Clone(s.Target), Clone(s.Value)),
        CallStmt s => new CallStmt(Clone(s.Call)),
        DoStmt s => new DoStmt(Clone(s.Body)),
        WhileStmt s => new WhileStmt(Clone(s.Condition), Clone(s.Body)),
        RepeatStmt s => new RepeatStmt(Clone(s.Body), Clone(s.Condition)),
        IfStmt s => new IfStmt(s.Clauses.Select(c => (Clone(c.Condition), Clone(c.Body))).ToList(), s.Else is null ? null : Clone(s.Else)),
        NumericForStmt s => new NumericForStmt(s.Variable, Clone(s.Start), Clone(s.Limit), s.Step is null ? null : Clone(s.Step), Clone(s.Body)),
        GenericForStmt s => new GenericForStmt([.. s.Variables], s.Values.Select(Clone).ToList(), Clone(s.Body)),
        ReturnStmt s => new ReturnStmt(s.Values.Select(Clone).ToList()),
        BreakStmt => new BreakStmt(), ContinueStmt => new ContinueStmt(),
        LocalFunctionStmt s => new LocalFunctionStmt(s.Name, Clone(s.Body)),
        TypeStmt s => s,
        FunctionStmt s => new FunctionStmt(Clone(s.Target), Clone(s.Body)),
        _ => throw new InvalidOperationException(statement.GetType().Name),
    };

    public static Expr Clone(Expr expr) => expr switch
    {
        NameExpr e => new NameExpr(e.Name, e.Symbol),
        IndexExpr e => new IndexExpr(Clone(e.Target), Clone(e.Key)),
        CallExpr e => new CallExpr(Clone(e.Function), e.Arguments.Select(Clone).ToList()),
        MethodCallExpr e => new MethodCallExpr(Clone(e.Target), e.Method, e.Arguments.Select(Clone).ToList()),
        ParenExpr e => new ParenExpr(Clone(e.Inner)),
        BinaryExpr e => new BinaryExpr(e.Op, Clone(e.Left), Clone(e.Right)),
        UnaryExpr e => new UnaryExpr(e.Op, Clone(e.Operand)),
        IfExpr e => new IfExpr(e.Clauses.Select(c => (Clone(c.Condition), Clone(c.Value))).ToList(), Clone(e.Else)),
        TableExpr e => new TableExpr(e.Fields.Select(f => new TableField(f.Kind, f.Key is null ? null : Clone(f.Key), Clone(f.Value))).ToList()),
        FunctionExpr e => new FunctionExpr(Clone(e.Body)),
        CastExpr e => new ParenExpr(Clone(e.Inner)),
        InterpolatedStringExpr e => new InterpolatedStringExpr([.. e.Segments], e.Parts.Select(Clone).ToList()),
        _ => expr,
    };
}

/// <summary>Replaces expressions anywhere in a function.</summary>
internal static class Rebinder
{
    public static void Run(FunctionBody function, Func<Expr, Expr?> map)
    {
        Expr E(Expr e) { if (map(e) is { } other) return other; Visit(e); return e; }
        void List(List<Expr> list) { for (var i = 0; i < list.Count; i++) list[i] = E(list[i]); }
        void Visit(Node node)
        {
            switch (node)
            {
                case FunctionBody n: Visit(n.Body); break;
                case LuaBlock n: foreach (var s in n.Statements) Visit(s); break;
                case LocalStmt n: List(n.Values); break;
                case AssignStmt n: List(n.Targets); List(n.Values); break;
                case CompoundAssignStmt n: n.Target = E(n.Target); n.Value = E(n.Value); break;
                case CallStmt n: n.Call = E(n.Call); break;
                case DoStmt n: Visit(n.Body); break;
                case WhileStmt n: n.Condition = E(n.Condition); Visit(n.Body); break;
                case RepeatStmt n: Visit(n.Body); n.Condition = E(n.Condition); break;
                case IfStmt n: for (var i = 0; i < n.Clauses.Count; i++) { n.Clauses[i] = (E(n.Clauses[i].Condition), n.Clauses[i].Body); Visit(n.Clauses[i].Body); } if (n.Else is not null) Visit(n.Else); break;
                case NumericForStmt n: n.Start = E(n.Start); n.Limit = E(n.Limit); if (n.Step is not null) n.Step = E(n.Step); Visit(n.Body); break;
                case GenericForStmt n: List(n.Values); Visit(n.Body); break;
                case FunctionStmt n: n.Target = E(n.Target); Visit(n.Body); break;
                case LocalFunctionStmt n: Visit(n.Body); break;
                case ReturnStmt n: List(n.Values); break;
                case IndexExpr n: n.Target = E(n.Target); n.Key = E(n.Key); break;
                case CallExpr n: n.Function = E(n.Function); List(n.Arguments); break;
                case MethodCallExpr n: n.Target = E(n.Target); List(n.Arguments); break;
                case ParenExpr n: n.Inner = E(n.Inner); break;
                case CastExpr n: n.Inner = E(n.Inner); break;
                case BinaryExpr n: n.Left = E(n.Left); n.Right = E(n.Right); break;
                case UnaryExpr n: n.Operand = E(n.Operand); break;
                case IfExpr n: for (var i = 0; i < n.Clauses.Count; i++) n.Clauses[i] = (E(n.Clauses[i].Condition), E(n.Clauses[i].Value)); n.Else = E(n.Else); break;
                case InterpolatedStringExpr n: List(n.Parts); break;
                case FunctionExpr n: Visit(n.Body); break;
                case TableExpr n: foreach (var f in n.Fields) { if (f.Key is not null) f.Key = E(f.Key); f.Value = E(f.Value); } break;
            }
        }
        Visit(function);
    }

    /// <summary>The variables a node declares.</summary>
    public static IEnumerable<Symbol> Bound(Node node) => node switch
    {
        FunctionBody f => f.Parameters, NumericForStmt f => [f.Variable], GenericForStmt f => f.Variables, LocalStmt l => l.Names, LocalFunctionStmt l => [l.Name], _ => [],
    };
}
