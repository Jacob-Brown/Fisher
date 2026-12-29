using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;

using LuaBlock = Fable.Luau.Syntax.Block;

namespace Fable.Decompiler;

/// <summary>Names shared by the whole script.</summary>
internal sealed class Script
{
    private int _symbols;
    /// <summary>How often each captured variable is assigned after its creation, over every function.</summary>
    public Dictionary<string, int> CellStores { get; } = [];
    public HashSet<string> AssignedGlobals { get; } = [];
    public List<string> Problems { get; } = [];
    public Symbol NewSymbol(string name = "v") => new(name, ++_symbols);
}

/// <summary>Turns one lifted function into a syntax tree.</summary>
internal sealed partial class Emitter
{
    private enum Order { Pure, Read, Effect }

    private sealed record Pending(Val Value, Expr Expr, Order Order, HashSet<Symbol> Reads, int At);

    private readonly Script _script;
    private readonly GuestFunction _function;
    private readonly Ssa _ssa;
    private readonly Webs _webs;
    private readonly Dictionary<Val, Symbol> _symbols = [];
    private readonly Dictionary<string, Symbol> _cells = [];
    private readonly Dictionary<int, Expr> _upvalues = [];
    private readonly Dictionary<int, string> _upvalueCells = [];
    private readonly HashSet<Val> _named = [];
    private readonly Dictionary<Val, SortedSet<int>> _elements = [];
    private readonly HashSet<Val> _opened = [];
    private readonly Dictionary<Block, (List<Stmt> Statements, Expr? Condition)> _bodies = [];
    public FunctionBody Body { get; } = new();

    public Emitter(Script script, GuestFunction function, Emitter? parent)
    {
        _script = script; _function = function;
        _ssa = new Ssa(function);
        if (parent is not null)
            for (var i = 0; i < function.Captures.Count; i++)
            {
                var capture = function.Captures[i];
                if (capture.Cell is { } passed && passed.StartsWith("up.", StringComparison.Ordinal) && parent._upvalues.TryGetValue(int.Parse(passed[3..].TrimEnd('^')), out var outer) && outer is not NameExpr { Symbol: not null })
                { _upvalues[i + 1] = outer; continue; }
                if (capture.Cell is { } cell && !parent._ssa.Promoted.Contains(cell)) { _upvalues[i + 1] = new NameExpr("", parent.Cell(cell)); _upvalueCells[i + 1] = parent.Global(cell); }
            }
        PrepareTuples();
        var pinned = _ssa.Blocks.SelectMany(b => b.Instrs).SelectMany(i => i.Captures).ToHashSet();
        _webs = new Webs(_ssa.Blocks, pinned);
        foreach (var value in pinned) if (!value.IsConst) _named.Add(value);
        Body.IsVararg = function.IsVararg;
        for (var i = 1; i <= function.Parameters; i++) Body.Parameters.Add(NewSymbol("a" + i));
    }

    /// <summary>A cell's identity across functions: the function owning it plus its slot.</summary>
    private string Global(string cell) => cell.StartsWith("up.", StringComparison.Ordinal) ? _upvalueCells.GetValueOrDefault(int.Parse(cell[3..].TrimEnd('^')), _function.Name + cell) : _function.Name + "/" + cell;

    private Symbol Cell(string cell)
    {
        if (cell.StartsWith("up.", StringComparison.Ordinal) && _upvalues.TryGetValue(int.Parse(cell[3..].TrimEnd('^')), out var outer) && outer is NameExpr { Symbol: { } symbol }) return symbol;
        if (!_cells.TryGetValue(cell, out var own)) _cells[cell] = own = NewSymbol(keep: true);
        return own;
    }

    public static FunctionBody Emit(Script script, GuestFunction function, Emitter? parent = null)
    {
        var emitter = new Emitter(script, function, parent);
        emitter.CountStores();
        emitter.Run();
        return emitter.Body;
    }

    private void CountStores()
    {
        foreach (var instr in _ssa.Blocks.SelectMany(b => b.Instrs))
        {
            if (instr.Kind == OpKind.Store && !instr.Args[0].IsConst || instr.Kind == OpKind.Store && !instr.Args[0].Const.IsNil) { var name = Global(instr.Name); _script.CellStores[name] = _script.CellStores.GetValueOrDefault(name) + 1; }
            if (instr.Kind == OpKind.SetGlobal) _script.AssignedGlobals.Add(instr.Name);
        }
        // Stores made by nested functions count before the code that reads the cell is ordered.
        void Nested(GuestFunction function, Dictionary<int, string> cells)
        {
            void Visit(Segment segment, GuestFunction f)
            {
                foreach (var op in segment.Ops)
                {
                    if (op.Kind == OpKind.SetGlobal) _script.AssignedGlobals.Add(op.Name);
                    if (op.Kind == OpKind.Store && op.Name.StartsWith("up.", StringComparison.Ordinal) && op.Name.EndsWith('^') && cells.TryGetValue(int.Parse(op.Name[3..^1]), out var cell)) _script.CellStores[cell] = _script.CellStores.GetValueOrDefault(cell) + 1;
                }
                if (segment.End is Branch branch) { Visit(branch.Then, f); Visit(branch.Else, f); }
            }
            if (function.Source is not null)
            {
                foreach (var (index, cell) in cells) if (function.SourceWrites(index)) _script.CellStores[cell] = _script.CellStores.GetValueOrDefault(cell) + 1;
                return;
            }
            Visit(function.Entry, function);
            foreach (var node in function.Nodes) Visit(node.Body, function);
            foreach (var child in function.Children)
            {
                var map = new Dictionary<int, string>();
                for (var i = 0; i < child.Captures.Count; i++)
                    if (child.Captures[i].Cell is { } cell)
                    {
                        if (cell.StartsWith("up.", StringComparison.Ordinal)) { if (cells.TryGetValue(int.Parse(cell[3..].TrimEnd('^')), out var outer)) map[i + 1] = outer; }
                        else if (function == _function) map[i + 1] = Global(cell);
                    }
                Nested(child, map);
            }
        }
        if (_function.Parent is null) Nested(_function, []);
        else foreach (var child in _function.Children)
        {
            var map = new Dictionary<int, string>();
            for (var i = 0; i < child.Captures.Count; i++) if (child.Captures[i].Cell is { } cell && !cell.StartsWith("up.", StringComparison.Ordinal)) map[i + 1] = Global(cell);
            Nested(child, map);
        }
    }

    private void Run()
    {
        foreach (var block in _ssa.Blocks)
            foreach (var operand in block.Instrs.SelectMany(i => i.Operands).Concat(block.Values).Concat(block.LoopBounds).Concat(block.Successors.SelectMany(s => s.Phis).SelectMany(p => p.Inputs).Where(i => i.From == block).Select(i => i.Value)))
            {
                var value = operand.Kind == ValKind.Spread ? operand.Base! : operand;
                if (value.Kind == ValKind.Op && value.Home != block) _crossing.Add(value);
            }
        foreach (var block in _ssa.Blocks) _bodies[block] = Fold(block);
        Structure(Body.Body);
    }

    // ---- tuples ---------------------------------------------------------------------------------------------------

    /// <summary>Finds which results of each call are used on their own and which calls are forwarded whole.</summary>
    private void PrepareTuples()
    {
        foreach (var block in _ssa.Blocks)
        {
            var first = new Dictionary<(Val, int), Val>();
            foreach (var instr in block.Instrs)
                if (instr.Kind == OpKind.Element)
                {
                    var tuple = instr.Args[0].Base!;
                    if (tuple.Kind != ValKind.Op) continue;
                    if (!_elements.TryGetValue(tuple, out var used)) _elements[tuple] = used = [];
                    used.Add(instr.Skip);
                }
            foreach (var value in block.Instrs.Where(i => i.Kind != OpKind.Element).SelectMany(i => i.Operands).Concat(block.Values).Concat(block.LoopBounds).Concat(block.Phis.SelectMany(p => p.Inputs.Select(i => i.Value))))
                if (value.Kind == ValKind.Spread) _opened.Add(value.Base!);
        }
    }

    // ---- values ---------------------------------------------------------------------------------------------------

    private Symbol NewSymbol(string name = "v", bool keep = false) { var symbol = _script.NewSymbol(name); symbol.Owner = Body; symbol.Keep = keep; return symbol; }

    private Symbol SymbolOf(Val value)
    {
        if (value.Kind == ValKind.Param) return Parameter(value.Index);
        var web = _webs.Find(value);
        if (_symbols.TryGetValue(web, out var symbol)) return symbol;
        var parameter = _webs.Members(web).FirstOrDefault(v => v.Kind == ValKind.Param);
        return _symbols[web] = parameter is not null ? Parameter(parameter.Index) : NewSymbol(keep: _webs.Members(web).Any(v => v.IsVariable));
    }

    private Symbol Parameter(int index)
    {
        while (Body.Parameters.Count < index) Body.Parameters.Add(NewSymbol("a" + (Body.Parameters.Count + 1)));
        return Body.Parameters[index - 1];
    }

    /// <summary>A value lives in a variable when it is shared, crosses blocks, or merges with other values.</summary>
    private bool IsNamed(Val value) =>
        value.Kind is ValKind.Phi or ValKind.Param || _named.Contains(value) || _webs.Members(value).Count > 1
        || value.Kind == ValKind.Op && (value.IsVariable || value.Uses > 1 && !IsFree(value) || _crossing.Contains(value));
    private readonly HashSet<Val> _crossing = [];
    private readonly Dictionary<Block, Expr[]> _bounds = [];

    /// <summary>Library names can be repeated freely.</summary>
    private bool IsFree(Val value) => value.Instr is { Kind: OpKind.Global } g && !_script.AssignedGlobals.Contains(g.Name);

    internal static Expr Literal(LuaValue value) => value.Kind switch
    {
        ValueKind.Nil => new NilExpr(),
        ValueKind.Boolean => new BoolExpr(value.AsBool),
        ValueKind.Number when double.IsNaN(value.Number) => new ParenExpr(new BinaryExpr(BinaryOp.Div, new NumberExpr(0), new NumberExpr(0))),
        ValueKind.Number when double.IsInfinity(value.Number) => value.Number > 0 ? new IndexExpr(new NameExpr("math", null), Text("huge")) : new UnaryExpr(UnaryOp.Neg, new IndexExpr(new NameExpr("math", null), Text("huge"))),
        ValueKind.Number when value.Number < 0 || value.Number == 0 && double.IsNegative(value.Number) => new UnaryExpr(UnaryOp.Neg, new NumberExpr(-value.Number)),
        ValueKind.Number => new NumberExpr(value.Number),
        ValueKind.String => new StringExpr(value.AsString),
        _ => throw new AnalysisException("DECOMPILE_CONSTANT", $"A {value.TypeName} cannot be written as a constant."),
    };
    internal static StringExpr Text(string text) => new(LuaString.FromLatin1(text));

    // ---- folding a block ------------------------------------------------------------------------------------------

    private (List<Stmt>, Expr?) Fold(Block block)
    {
        var statements = new List<Stmt>();
        var pending = new List<Pending>();
        var position = 0;


        static bool Conflicts(Order a, Order b) => a == Order.Effect && b != Order.Pure || b == Order.Effect && a != Order.Pure;

        void Flush(int count)
        {
            foreach (var entry in pending.Take(count).ToArray()) Assign(entry);
            pending.RemoveRange(0, count);
        }
        void Assign(Pending entry)
        {
            _named.Add(entry.Value);
            // A call whose results are passed on together is kept as a list of them.
            var expr = _opened.Contains(entry.Value) && entry.Expr is CallExpr ? new CallExpr(new IndexExpr(new NameExpr("table", null), Text("pack")), [entry.Expr]) : entry.Expr;
            statements.Add(new AssignStmt([Name(SymbolOf(entry.Value))], [expr]));
        }
        // Everything that must happen before a statement of this order, or before `written` changes, becomes a variable now.
        void Before(Order order, Symbol? written = null)
        {
            var last = pending.FindLastIndex(p => Conflicts(p.Order, order) || written is not null && p.Reads.Contains(written));
            if (last >= 0) Flush(last + 1);
        }

        (Expr[] Exprs, Order Order, HashSet<Symbol> Reads) Take(IReadOnlyList<Val> values, Order consumer)
        {
            while (true)
            {
                var used = new List<int>();
                var ok = true;
                foreach (var value in values)
                {
                    var key = value.Kind == ValKind.Spread ? value.Base! : value;
                    var index = pending.FindIndex(p => p.Value == key);
                    if (index < 0) continue;
                    if (used.Contains(index)) { ok = false; break; }
                    if (used.Any(u => u > index && Conflicts(pending[u].Order, pending[index].Order))) ok = false;
                    used.Add(index);
                }
                if (ok)
                    foreach (var index in used)
                        for (var later = index + 1; later < pending.Count; later++)
                            if (!used.Contains(later) && Conflicts(pending[later].Order, pending[index].Order)) ok = false;
                if (!ok) { Flush(used.Max() + 1); continue; }
                var reads = new HashSet<Symbol>();
                var order = consumer;
                foreach (var index in used) { reads.UnionWith(pending[index].Reads); if (pending[index].Order > order) order = pending[index].Order; }
                var taken = used.Select(u => pending[u]).ToArray();
                var exprs = values.Select(v => Convert(v, taken, reads)).ToArray();
                foreach (var entry in taken) pending.Remove(entry);
                return (exprs, order, reads);
            }
        }

        Expr Convert(Val value, Pending[] taken, HashSet<Symbol> reads)
        {
            if (value.Kind == ValKind.Spread)
            {
                if (value.Base!.Kind == ValKind.Varargs) return value.Index == 0 ? new VarargExpr() : new CallExpr(new NameExpr("select", null), [new NumberExpr(value.Index + 1), new VarargExpr()]);
                if (taken.FirstOrDefault(p => p.Value == value.Base) is { } tuple) return value.Index == 0 ? tuple.Expr : new CallExpr(new NameExpr("select", null), [new NumberExpr(value.Index + 1), tuple.Expr]);
                var packed = Name(SymbolOf(value.Base)); reads.Add(packed.Symbol!);
                return new CallExpr(new IndexExpr(new NameExpr("table", null), Text("unpack")), [packed, new NumberExpr(value.Index + 1), new IndexExpr(packed, Text("n"))]);
            }
            if (value.IsConst) return Literal(value.Const);
            if (value.Kind == ValKind.Upvalue) return _upvalues.TryGetValue(value.Index, out var up) ? Cloner.Clone(up) : new NilExpr();
            if (value.Kind == ValKind.Varargs) return new ParenExpr(new VarargExpr());
            if (taken.FirstOrDefault(p => p.Value == value) is { } entry) return entry.Expr;
            if (value.Kind == ValKind.Op && IsFree(value)) return new NameExpr(value.Instr!.Name, null);
            var symbol = SymbolOf(value); reads.Add(symbol);
            return Name(symbol);
        }

        void Define(Val result, Expr expr, Order order, HashSet<Symbol> reads)
        {
            if (result.Uses == 0 && order != Order.Effect && expr is not IndexExpr) return;
            if (result.Uses == 0 && expr is CallExpr) { Before(order); statements.Add(new CallStmt(expr)); return; }
            if (IsNamed(result) || result.Uses == 0)
            {
                var symbol = SymbolOf(result);
                Before(order, symbol);
                statements.Add(new AssignStmt([Name(symbol)], [expr]));
                return;
            }
            pending.Add(new(result, expr, order, reads, position++));
        }

        foreach (var instr in block.Instrs)
        {
            switch (instr.Kind)
            {
                case OpKind.Global:
                    if (IsFree(instr.Result!)) break;
                    Define(instr.Result!, new NameExpr(instr.Name, null), Order.Read, []);
                    break;
                case OpKind.Native: Define(instr.Result!, new NameExpr(instr.Name.Split('@')[0], null), Order.Pure, []); if (instr.Name != "_G") _script.Problems.Add("interpreter value " + instr.Name); break;
                case OpKind.Index: { var (e, o, r) = Take(instr.Args, Order.Read); Define(instr.Result!, new IndexExpr(e[0], e[1]), o, r); break; }
                case OpKind.Binary: { var (e, o, r) = Take(instr.Args, Order.Pure); Define(instr.Result!, new BinaryExpr(instr.Binary, e[0], e[1]), o, r); break; }
                case OpKind.Unary: { var (e, o, r) = Take(instr.Args, Order.Pure); Define(instr.Result!, new UnaryExpr(instr.Unary, e[0]), o, r); break; }
                case OpKind.Load when instr.Name.StartsWith("up.", StringComparison.Ordinal) && _upvalues.TryGetValue(int.Parse(instr.Name[3..].TrimEnd('^')), out var constant) && constant is not NameExpr { Symbol: not null }:
                    Define(instr.Result!, Cloner.Clone(constant), Order.Pure, []);
                    break;
                case OpKind.Load:
                {
                    var symbol = Cell(instr.Name);
                    var order = _script.CellStores.GetValueOrDefault(Global(instr.Name)) <= 1 ? Order.Pure : Order.Read;
                    Define(instr.Result!, Name(symbol), order, [symbol]);
                    break;
                }
                case OpKind.Table:
                {
                    var (e, o, r) = Take(instr.Keys.Zip(instr.Args).SelectMany(p => p.First.IsConst && p.First.Const.IsNil ? new[] { p.Second } : [p.First, p.Second]).ToArray(), Order.Pure);
                    var fields = new List<TableField>(); var at = 0;
                    foreach (var key in instr.Keys)
                        fields.Add(key.IsConst && key.Const.IsNil ? new(TableFieldKind.Positional, null, e[at++])
                            : key.IsConst && key.Const.IsString && Printer.IsIdentifier(key.Const.AsString) ? new(TableFieldKind.Named, e[at++], e[at++]) : new(TableFieldKind.Keyed, e[at++], e[at++]));
                    Define(instr.Result!, new TableExpr(fields), o, r);
                    break;
                }
                case OpKind.Closure:
                {
                    var (e, o, r) = Take(instr.Captures, Order.Pure);
                    // A merged value keeps changing with its variable; the closure needs this iteration's copy.
                    for (var i = 0; i < e.Length; i++)
                        if (instr.Captures[i] is { Kind: ValKind.Phi, IsLoopVariable: false } phi && e[i] is NameExpr && _ssa.Repeats(phi.Home!))
                        {
                            var copy = NewSymbol(keep: true);
                            statements.Add(new AssignStmt([Name(copy)], [e[i]])); e[i] = Name(copy); r.Add(copy);
                        }
                    if (instr.Function!.Source is { } source)
                    {
                        Define(instr.Result!, new FunctionExpr(Embed(instr.Function, source, e)), o, r);
                        break;
                    }
                    var emitter = new Emitter(_script, instr.Function!, this);
                    var at = 0;
                    for (var i = 0; i < instr.Function!.Captures.Count; i++) if (instr.Function.Captures[i].Cell is not { } cell || _ssa.Promoted.Contains(cell)) emitter._upvalues[i + 1] = e[at++];
                    emitter.Run();
                    Define(instr.Result!, new FunctionExpr(emitter.Body), o, r);
                    break;
                }
                case OpKind.NewCell: Cell(instr.Name); break;
                case OpKind.Store:
                {
                    var symbol = Cell(instr.Name);
                    // Variables start out nil; only a later reset is part of the program.
                    if (block == _ssa.Entry && instr.Args[0].IsConst && instr.Args[0].Const.IsNil && block.Instrs.TakeWhile(i => i != instr).All(i => i.Kind is OpKind.NewCell or OpKind.Store or OpKind.Element)) break;
                    var (e, o, _) = Take(instr.Args, Order.Pure);
                    Before(o == Order.Pure ? Order.Pure : o, symbol);
                    if (_script.CellStores.GetValueOrDefault(Global(instr.Name)) > 1) Before(Order.Effect, symbol);
                    statements.Add(new AssignStmt([Name(symbol)], [e[0]]));
                    break;
                }
                case OpKind.SetGlobal: { var (e, _, _) = Take(instr.Args, Order.Effect); Before(Order.Effect); statements.Add(new AssignStmt([new NameExpr(instr.Name, null)], [e[0]])); break; }
                case OpKind.SetIndex:
                {
                    var (e, _, _) = Take(instr.Args, Order.Effect);
                    Before(Order.Effect);
                    if (instr.Args[2].Kind == ValKind.Spread) statements.Add(new CallStmt(new CallExpr(new NameExpr("$setlist", null), [e[0], e[1], e[2]])));
                    else statements.Add(new AssignStmt([new IndexExpr(e[0], e[1])], [e[2]]));
                    break;
                }
                case OpKind.Element:
                {
                    var tuple = instr.Args[0].Base!;
                    var skip = instr.Skip + instr.Args[0].Index;
                    if (tuple.Kind == ValKind.Varargs)
                        Define(instr.Result!, new ParenExpr(skip == 0 ? new VarargExpr() : new CallExpr(new NameExpr("select", null), [new NumberExpr(skip + 1), new VarargExpr()])), Order.Pure, []);
                    else if (_opened.Contains(tuple) && _named.Contains(tuple))
                    {
                        var symbol = SymbolOf(tuple);
                        Define(instr.Result!, new IndexExpr(Name(symbol), new NumberExpr(skip + 1)), Order.Pure, [symbol]);
                    }
                    else if (pending.FindIndex(p => p.Value == tuple) is >= 0 and var index)
                    {
                        // Single result: the call itself stands for its first value.
                        var call = pending[index];
                        if (index == pending.Count - 1) { pending.RemoveAt(index); Define(instr.Result!, call.Expr, call.Order, call.Reads); }
                        else { _named.Add(instr.Result!); Flush(index); pending.RemoveAt(0); statements.Add(new AssignStmt([Name(SymbolOf(instr.Result!))], [call.Expr])); }
                    }
                    break;
                }
                case OpKind.Call:
                {
                    var (e, _, r) = Take(instr.Args, Order.Effect);
                    var call = new CallExpr(e[0], e.Skip(1).ToList());
                    var result = instr.Result!;
                    var used = _elements.GetValueOrDefault(result);
                    var opened = _opened.Contains(result);
                    if (!opened && used is null) { Before(Order.Effect); statements.Add(new CallStmt(call)); }
                    else if (!opened && used!.Count == 1 && used.Min == 0) { pending.Add(new(result, call, Order.Effect, r, position++)); }
                    else if (opened && used is null && result.Uses == 1 && SpreadUseIsLocal(result)) pending.Add(new(result, call, Order.Effect, r, position++));
                    else if (opened)
                    {
                        _named.Add(result); Before(Order.Effect);
                        statements.Add(new AssignStmt([Name(SymbolOf(result))], [new CallExpr(new IndexExpr(new NameExpr("table", null), Text("pack")), [call])]));
                    }
                    else
                    {
                        Before(Order.Effect);
                        var targets = new List<Expr>();
                        for (var i = 0; i <= used!.Max; i++)
                        {
                            var element = block.Instrs.FirstOrDefault(x => x.Kind == OpKind.Element && x.Args[0].Base == result && x.Skip == i)?.Result;
                            if (element is not null) { _named.Add(element); targets.Add(Name(SymbolOf(element))); } else targets.Add(Name(NewSymbol("_")));
                        }
                        statements.Add(new AssignStmt(targets, [call]));
                    }
                    break;
                }
            }
        }

        bool SpreadUseIsLocal(Val tuple) => block.Instrs.Any(i => i.Operands.Any(o => o.Kind == ValKind.Spread && o.Base == tuple)) || block.Values.Concat(block.LoopBounds).Any(o => o.Kind == ValKind.Spread && o.Base == tuple);

        // Values flowing into the next block's merged variables, then the exit itself.
        Expr? condition = null;
        switch (block.Exit)
        {
            case ExitKind.Jump:
            {
                var target = block.Then!;
                var copies = target.Phis.Where(p => !p.IsLoopVariable).Select(p => (Phi: p, Value: p.Inputs.First(i => i.From == block).Value)).Where(c => c.Value.IsConst || SymbolIfNamed(c.Value) != SymbolOf(c.Phi)).ToArray();
                // A merged variable that stands for all results of a call holds them packed.
                Expr Merged(Val phi, Val value, Expr e) => !phi.Inputs.Any(i => i.Value.Kind == ValKind.Spread) ? e
                    : value is { Kind: ValKind.Spread, Index: 0 } && e is CallExpr { Function: IndexExpr { Target: NameExpr { Symbol: null, Name: "table" } }, Arguments: [NameExpr { Symbol: not null } list, ..] } ? list
                    : new CallExpr(new IndexExpr(new NameExpr("table", null), Text("pack")), [e]);
                if (block.LoopBounds.Length > 0)
                {
                    // Bounds are evaluated once, right before the loop.
                    var all = block.LoopBounds.Concat(copies.Select(c => c.Value)).ToArray();
                    var (bounds, _, _) = Take(all, Order.Pure);
                    Flush(pending.Count);
                    var count = block.LoopBounds.Length;
                    for (var i = 0; i < copies.Length; i++) statements.Add(new AssignStmt([Name(SymbolOf(copies[i].Phi))], [Merged(copies[i].Phi, copies[i].Value, bounds[count + i])]));
                    _bounds[target] = bounds[..count];
                    break;
                }
                if (copies.Length == 0) { Flush(pending.Count); break; }
                var (e, order, _) = Take(copies.Select(c => c.Value).ToArray(), Order.Pure);
                Flush(pending.Count);
                _ = order;
                for (var i = 0; i < e.Length; i++) e[i] = Merged(copies[i].Phi, copies[i].Value, e[i]);
                var names = copies.Select(c => SymbolOf(c.Phi)).ToArray();
                // Copies are simultaneous; only overlapping ones need a parallel assignment.
                var overlap = false;
                for (var i = 0; i < e.Length; i++)
                    for (var j = i + 1; j < e.Length; j++) overlap |= Mentions(e[j], names[i]);
                if (overlap) statements.Add(new AssignStmt(names.Select(n => (Expr)Name(n)).ToList(), e.ToList()));
                else for (var i = 0; i < e.Length; i++) statements.Add(new AssignStmt([Name(names[i])], [e[i]]));
                break;
            }
            case ExitKind.Branch when block.Numeric is not null || block.Iterator is not null: Flush(pending.Count); break;
            case ExitKind.Branch: { var (e, _, _) = Take(block.Values, Order.Pure); Flush(pending.Count); condition = e[0]; break; }
            case ExitKind.Return: { var (e, _, _) = Take(block.Values, Order.Pure); Flush(pending.Count); statements.Add(new ReturnStmt(e.ToList())); break; }
            case ExitKind.Throw: { var (e, _, _) = Take(block.Values, Order.Pure); Flush(pending.Count); statements.Add(new CallStmt(new CallExpr(new NameExpr("error", null), [e[0], new NumberExpr(0)]))); break; }
            case ExitKind.Trap: Flush(pending.Count); break;
        }
        return (statements, condition);
    }

    /// <summary>Source kept as source: a copy with its captured variables bound to ours.</summary>
    private FunctionBody Embed(GuestFunction function, FunctionBody source, Expr[] values)
    {
        var copy = Cloner.Clone(source);
        var list = copy.Parameters[0];
        var bound = new Dictionary<int, (Expr Value, bool IsCell)>(); var at = 0;
        for (var i = 0; i < function.Captures.Count; i++)
            bound[i + 1] = function.Captures[i].Cell is { } cell ? (_ssa.Promoted.Contains(cell) ? values[at++] : Outer(cell), true) : (values[at++], false);
        Expr Outer(string cell) => cell.StartsWith("up.", StringComparison.Ordinal) && _upvalues.TryGetValue(int.Parse(cell[3..].TrimEnd('^')), out var up) ? up : Name(Cell(cell));
        Expr? Bind(Expr e) => e switch
        {
            IndexExpr { Target: IndexExpr { Target: NameExpr { Symbol: { } s }, Key: NumberExpr k }, Key: NumberExpr { Value: 1 } } when s == list && bound.TryGetValue((int)k.Value, out var b) && b.IsCell => Cloner.Clone(b.Value),
            IndexExpr { Target: NameExpr { Symbol: { } s }, Key: NumberExpr k } when s == list && bound.TryGetValue((int)k.Value, out var b) && !b.IsCell => Cloner.Clone(b.Value),
            _ => null,
        };
        Rebinder.Run(copy, Bind);
        copy.Parameters.RemoveAt(0);
        // "function(...) return (function(a, b) body end)(...) end" is just the inner function.
        if (copy.Parameters.Count == 0 && copy.Body.Statements is [ReturnStmt { Values: [CallExpr { Arguments: [VarargExpr] } call] }] && Inner(call.Function) is { } inner) copy = inner;
        foreach (var name in SyntaxTraversal.Descendants(copy).OfType<NameExpr>()) if (name.Symbol == list) { _script.Problems.Add("a captured variable of an unvirtualized function"); break; }
        foreach (var symbol in SyntaxTraversal.Descendants(copy).SelectMany(Rebinder.Bound)) symbol.Keep = true;
        return copy;
        static FunctionBody? Inner(Expr e) => e switch { ParenExpr p => Inner(p.Inner), FunctionExpr f => f.Body, _ => null };
    }

    private Symbol? SymbolIfNamed(Val value) => value.Kind is ValKind.Param or ValKind.Phi || _webs.Members(value).Count > 1 ? SymbolOf(value) : null;
    private static NameExpr Name(Symbol symbol) => new("", symbol);
    internal static bool Mentions(Node node, Symbol symbol) => SyntaxTraversal.Descendants(node).Any(n => n is NameExpr e && e.Symbol == symbol);
}
