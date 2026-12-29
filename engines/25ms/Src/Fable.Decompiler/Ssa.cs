using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;


namespace Fable.Decompiler;

internal enum ValKind { Const, Op, Phi, Param, Varargs, Upvalue, Spread }

/// <summary>An SSA value of one guest function.</summary>
internal sealed class Val(ValKind kind)
{
    private static int _ids;
    public int Id { get; } = Interlocked.Increment(ref _ids);
    public ValKind Kind { get; } = kind;
    public LuaValue Const;
    public Instr? Instr;
    /// <summary>Parameter or upvalue number, or the offset of a spread.</summary>
    public int Index;
    /// <summary>The tuple a spread opens.</summary>
    public Val? Base;
    public Block? Home;
    public string Location = "";
    public List<(Block From, Val Value)> Inputs = [];
    public Val? Replacement;
    /// <summary>Stored in a variable of the original program.</summary>
    public bool IsVariable;
    /// <summary>The control variable of a recovered numeric loop; it has no definition of its own.</summary>
    public bool IsLoopVariable;
    public int Uses;

    public Val Resolve()
    {
        var at = this;
        while (at.Replacement is { } next) at = next;
        if (Replacement is not null) Replacement = at;
        return at;
    }

    public bool IsConst => Kind == ValKind.Const;
    public static Val Of(LuaValue value) => new(ValKind.Const) { Const = value };
}

internal sealed class Instr(OpKind kind, Val[] args)
{
    public OpKind Kind { get; set; } = kind;
    public Val[] Args = args;
    public Val[] Keys = [];
    public BinaryOp Binary;
    public UnaryOp Unary;
    public string Name = "";
    public int Skip;
    public GuestFunction? Function;
    public Val[] Captures = [];
    public Val? Result;
    public Block Block = null!;
    public bool Live;

    public bool HasEffect => Kind is OpKind.SetGlobal or OpKind.SetIndex or OpKind.Call or OpKind.Store or OpKind.NewCell;
    public IEnumerable<Val> Operands => Args.Concat(Keys).Concat(Captures);
}

internal enum ExitKind { Jump, Branch, Return, Throw, Trap }

internal sealed class Block(int id)
{
    public int Id { get; set; } = id;
    public List<Instr> Instrs = [];
    public List<Val> Phis = [];
    public ExitKind Exit;
    /// <summary>Start, limit and step of the numeric loop this block enters.</summary>
    public Val[] LoopBounds = [];
    public NumericLoop? Numeric;
    public IteratorLoop? Iterator;
    public Val[] Values = [];
    public Block? Then, Else;
    public List<Block> Preds = [];
    internal Dictionary<string, Val> Out = [];
    internal Dictionary<string, Val>? In;
    internal GuestNode? Node;
    public IEnumerable<Block> Successors => Exit switch { ExitKind.Jump => [Then!], ExitKind.Branch => [Then!, Else!], _ => [] };
    public override string ToString() => $"B{Id}";
}

/// <summary>A counted loop: <c>for v = start, limit, step</c> with its test in the header and its increment removed from the latch.</summary>
internal sealed record NumericLoop(Val Variable, Block Body, Block Exit);

/// <summary><c>for variables in iterator do</c>.</summary>
internal sealed record IteratorLoop(Val[] Variables, Block Body, Block Exit);

/// <summary>Builds pruned SSA from lifted VM steps: interpreter storage disappears and only data flow remains.</summary>
internal sealed partial class Ssa
{
    public Block Entry { get; }
    public List<Block> Blocks { get; private set; } = [];
    private readonly Dictionary<GuestNode, Block> _nodes = [];
    private readonly Dictionary<int, Val> _params = [], _upvalues = [];
    private readonly Val _varargs = new(ValKind.Varargs);
    private int _ids;
    /// <summary>Captured variables that never change while a closure can see them; closures get their value.</summary>
    public HashSet<string> Promoted { get; }
    private readonly GuestFunction _function;

    /// <param name="raw">Stop before simplifying, for a block that is about to be spliced into its parent.</param>
    public Ssa(GuestFunction function, bool raw = false)
    {
        _function = function;
        Promoted = PromotableCells(function);
        foreach (var node in function.Nodes) { var block = NewBlock(); block.In = []; block.Node = node; _nodes[node] = block; }
        Entry = NewBlock(); Entry.In = [];
        Build(Entry, Entry, function.Entry, []);
        foreach (var node in function.Nodes) Build(_nodes[node], _nodes[node], node.Body, []);
        foreach (var block in Blocks) foreach (var next in block.Successors) next.Preds.Add(block);
        ConnectPhis();
        Reachable();
        if (raw) return;
        do { CollapsePhis(); Normalize(); RemoveDead(); } while (InlineMovedBlocks());
        Simplify();
    }

    private static HashSet<string> PromotableCells(GuestFunction function)
    {
        var cells = new HashSet<string>(); var blocked = new HashSet<string>();
        void Scan(Segment segment)
        {
            foreach (var op in segment.Ops)
            {
                if (op.Kind == OpKind.NewCell) cells.Add(op.Name);
                if (op.Function is { } child)
                    for (var i = 0; i < child.Captures.Count; i++)
                        if (child.Captures[i].Cell is { } cell && Writes(child, "up." + (i + 1) + "^")) blocked.Add(cell);
            }
            if (segment.End is Branch branch) { Scan(branch.Then); Scan(branch.Else); }
        }
        static bool Writes(GuestFunction child, string name)
        {
            bool Visit(Segment segment) => segment.Ops.Any(op => op.Kind == OpKind.Store && op.Name == name || op.Function is { } inner && inner.Captures.Select((c, i) => (c, i)).Any(p => p.c.Cell == name && Writes(inner, "up." + (p.i + 1) + "^")))
                || segment.End is Branch branch && (Visit(branch.Then) || Visit(branch.Else));
            if (child.Source is not null) return child.SourceWrites(int.Parse(name[3..^1]));
            return Visit(child.Entry) || child.Nodes.Any(n => Visit(n.Body));
        }
        Scan(function.Entry); foreach (var node in function.Nodes) Scan(node.Body);

        // Which cells a closure may already hold, along every path.
        var held = new Dictionary<GuestNode, HashSet<string>>(); var work = new Queue<GuestNode>();
        void Flow(Segment segment, HashSet<string> seen)
        {
            foreach (var op in segment.Ops)
            {
                if (op.Kind == OpKind.NewCell) seen.Remove(op.Name);
                else if (op.Kind == OpKind.Store && seen.Contains(op.Name)) blocked.Add(op.Name);
                else if (op.Function is { } child) foreach (var capture in child.Captures) if (capture.Cell is { } cell) seen.Add(cell);
            }
            if (segment.End is Goto go)
            {
                if (!held.TryGetValue(go.Target, out var known)) { held[go.Target] = [.. seen]; work.Enqueue(go.Target); }
                else { var before = known.Count; known.UnionWith(seen); if (known.Count > before) work.Enqueue(go.Target); }
            }
            else if (segment.End is Branch branch) { Flow(branch.Then, [.. seen]); Flow(branch.Else, [.. seen]); }
        }
        Flow(function.Entry, []);
        while (work.TryDequeue(out var node)) Flow(node.Body, [.. held[node]]);
        cells.ExceptWith(blocked);
        return cells;
    }

    private Block NewBlock() { var block = new Block(_ids++); Blocks.Add(block); return block; }

    private void Build(Block block, Block root, Segment segment, Dictionary<int, Val> temps, Dictionary<string, Val>? inherited = null)
    {
        var cells = inherited is null ? [] : new Dictionary<string, Val>(inherited);
        Val Cell(string name)
        {
            if (cells.TryGetValue(name, out var now)) return now;
            if (!root.In!.TryGetValue(name, out var input)) root.In[name] = input = new Val(ValKind.Phi) { Home = root, Location = name, IsVariable = true };
            return input;
        }
        Val Read(LuaValue value)
        {
            if (!value.IsSymbolic) return Val.Of(value);
            switch (value.AsSymbol)
            {
                case XTemp t: return temps.TryGetValue(t.Id, out var temp) ? temp : throw new AnalysisException("DECOMPILE_VALUE", $"{_function.Name} step {root.Node?.Key}: t{t.Id} is not defined on this path.");
                case XParam p: return Get(_params, p.Index, ValKind.Param);
                case XVarargs: return _varargs;
                case XLoc { Name: var name } when name.StartsWith("up.", StringComparison.Ordinal): return Get(_upvalues, int.Parse(name[3..].TrimEnd('^')), ValKind.Upvalue);
                case XLoc loc:
                    if (!root.In!.TryGetValue(loc.Name, out var input)) root.In[loc.Name] = input = new Val(ValKind.Phi) { Home = root, Location = loc.Name, IsVariable = _function.IsVariable(loc.Name) };
                    return input;
                case XSpread spread: return new Val(ValKind.Spread) { Base = Read(LuaValue.FromSymbol(spread.Source)), Index = spread.Skip };
                default: return Val.Of(LuaValue.Nil);
            }
        }

        foreach (var op in segment.Ops)
        {
            if (Promoted.Contains(op.Name))
            {
                // An ordinary variable after all: its cell is never written once a closure can see it.
                if (op.Kind == OpKind.NewCell) cells[op.Name] = block.Out[op.Name] = Val.Of(LuaValue.Nil);
                else if (op.Kind == OpKind.Store) { cells[op.Name] = block.Out[op.Name] = Read(op.Args[0]); block.Out[op.Name].IsVariable = true; }
                else temps[op.Id] = Cell(op.Name);
                continue;
            }
            if (op.Kind == OpKind.Store && !op.Name.EndsWith('^'))
            {
                var stored = block.Out[op.Name] = Read(op.Args[0]);
                if (_function.IsVariable(op.Name)) stored.IsVariable = true;
                continue;
            }
            var instr = new Instr(op.Kind, op.Args.Select(Read).ToArray())
            {
                Keys = op.Keys.Select(Read).ToArray(), Binary = op.Binary, Unary = op.Unary, Name = op.Name, Skip = op.Skip, Function = op.Function, Block = block,
                Captures = op.Function is null ? [] : op.Function.Captures.Where(c => c.Cell is null || Promoted.Contains(c.Cell)).Select(c => c.Cell is null ? Read(c.Value) : Cell(c.Cell)).ToArray(),
            };
            block.Instrs.Add(instr);
            if (op.Id >= 0) temps[op.Id] = instr.Result = new Val(ValKind.Op) { Instr = instr, Home = block };
        }

        switch (segment.End)
        {
            case Goto go: block.Exit = ExitKind.Jump; block.Then = _nodes[go.Target]; break;
            case Return ret: block.Exit = ExitKind.Return; block.Values = ret.Values.Select(Read).ToArray(); break;
            case Throw error: block.Exit = ExitKind.Throw; block.Values = [Read(error.Value)]; break;
            case Trap: block.Exit = ExitKind.Trap; break;
            case Branch branch:
                block.Exit = ExitKind.Branch;
                block.Values = [Read(branch.Condition)];
                Block Arm(Segment arm) { var next = NewBlock(); Build(next, root, arm, new(temps), cells); return next; }
                block.Then = Arm(branch.Then); block.Else = Arm(branch.Else);
                break;
        }
    }

    private static Val Get(Dictionary<int, Val> values, int index, ValKind kind)
    {
        if (!values.TryGetValue(index, out var value)) values[index] = value = new Val(kind) { Index = index };
        return value;
    }

    private void ConnectPhis()
    {
        var work = new Stack<(Block Root, string Name)>(Blocks.Where(b => b.In is not null).SelectMany(b => b.In!.Keys.Select(k => (b, k))));
        Val AtEnd(Block block, string name)
        {
            for (var at = block; ; at = at.Preds[0])
            {
                if (at.Out.TryGetValue(name, out var value)) return value;
                if (at.In is null) continue;
                if (at.In.TryGetValue(name, out var input)) return input;
                if (at == Entry) return Val.Of(LuaValue.Nil);
                at.In[name] = input = new Val(ValKind.Phi) { Home = at, Location = name, IsVariable = _function.IsVariable(name) || Promoted.Contains(name) };
                work.Push((at, name));
                return input;
            }
        }
        while (work.TryPop(out var item))
        {
            var phi = item.Root.In![item.Name];
            if (item.Root == Entry) { phi.Replacement = Val.Of(LuaValue.Nil); continue; }
            foreach (var pred in item.Root.Preds) phi.Inputs.Add((pred, AtEnd(pred, item.Name)));
            item.Root.Phis.Add(phi);
        }
    }

    /// <summary>Drops unreachable blocks and the edges leaving them.</summary>
    private void Reachable()
    {
        var seen = new HashSet<Block> { Entry };
        var stack = new Stack<Block>(seen);
        while (stack.TryPop(out var block)) foreach (var next in block.Successors) if (seen.Add(next)) stack.Push(next);
        Blocks = Blocks.Where(seen.Contains).ToList();
        foreach (var block in Blocks)
        {
            block.Preds.RemoveAll(p => !seen.Contains(p) || !p.Successors.Contains(block));
            foreach (var phi in block.Phis) phi.Inputs.RemoveAll(i => !block.Preds.Contains(i.From));
        }
    }

    // ---- simplification -------------------------------------------------------------------------------------------

    private void Simplify()
    {
        for (var changed = true; changed;)
        {
            changed = false;
            Normalize();
            foreach (var block in Blocks)
            {
                foreach (var phi in block.Phis.ToArray()) if (Collapse(phi)) { block.Phis.Remove(phi); changed = true; }
                foreach (var instr in block.Instrs) changed |= Fold(instr);
                if (block.Exit == ExitKind.Branch && Truth(block.Values[0].Resolve()) is { } truth)
                {
                    block.Exit = ExitKind.Jump;
                    if (!truth) block.Then = block.Else;
                    block.Else = null; block.Values = [];
                    changed = true;
                }
                else if (block.Exit == ExitKind.Branch && block.Values[0].Resolve() is { Kind: ValKind.Op, Instr: { Kind: OpKind.Unary, Unary: UnaryOp.Not } not })
                { (block.Then, block.Else) = (block.Else, block.Then); block.Values = [not.Args[0].Resolve()]; changed = true; }
            }
            changed |= ForwardTables();
            changed |= TrimTraps();
            changed |= ThreadJumps();
            changed |= FoldKnownBranches();
            changed |= ForwardReturns();
            changed |= SkipEmpty();
            if (changed) Reachable();
            changed |= MergeChains();
            if (!changed) changed = DropCoercions() | RemoveDead();
        }
        Normalize();
        Reorder();
        NumericLoops();
        IteratorLoops();
        MarkLive();
    }

    private void CollapsePhis()
    {
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var block in Blocks) foreach (var phi in block.Phis.ToArray()) if (Collapse(phi)) { block.Phis.Remove(phi); changed = true; }
        }
    }

    private static bool? Truth(Val value) => value.Kind switch
    {
        ValKind.Const => value.Const.IsTruthy,
        ValKind.Op when value.Instr!.Kind is OpKind.Table or OpKind.Closure => true,
        _ => null,
    };

    private static bool Collapse(Val phi)
    {
        Val? only = null;
        foreach (var (_, input) in phi.Inputs)
        {
            var value = input.Resolve();
            if (value == phi || value == only) continue;
            if (only is not null && !(only.IsConst && value.IsConst && Identical(only.Const, value.Const)) && !(SameSpread(only, value))) return false;
            only ??= value;
        }
        phi.Replacement = only ?? Val.Of(LuaValue.Nil);
        return true;
    }

    private static bool Identical(LuaValue a, LuaValue b) => a.Kind == b.Kind && a.Equals(b) && a.Number.Equals(b.Number);
    private static bool SameSpread(Val a, Val b) => a.Kind == ValKind.Spread && b.Kind == ValKind.Spread && a.Index == b.Index && a.Base!.Resolve() == b.Base!.Resolve();

    /// <summary>Folds operations on constants; the result is exact because it is computed with Luau's own arithmetic.</summary>
    private static bool Fold(Instr instr)
    {
        if (instr.Result is not { Replacement: null } result) return false;
        switch (instr.Kind)
        {
            case OpKind.Binary:
            {
                var a = instr.Args[0].Resolve(); var b = instr.Args[1].Resolve();
                if (!a.IsConst || !b.IsConst) return false;
                LuaValue value;
                if (instr.Binary is BinaryOp.Eq or BinaryOp.Ne) value = LuaValue.FromBool(a.Const.Equals(b.Const) == (instr.Binary == BinaryOp.Eq));
                else if (a.Const.IsNumber && b.Const.IsNumber)
                {
                    double x = a.Const.Number, y = b.Const.Number;
                    value = instr.Binary switch
                    {
                        BinaryOp.Lt => x < y, BinaryOp.Le => x <= y, BinaryOp.Gt => x > y, BinaryOp.Ge => x >= y,
                        BinaryOp.Concat => LuaValue.FromString(LuaNumber.ToLuauString(x) + LuaNumber.ToLuauString(y)),
                        _ => LuaMachine.Arith(instr.Binary, x, y),
                    };
                    if (value.IsNumber && !double.IsFinite(value.Number)) return false;
                }
                else if (instr.Binary == BinaryOp.Concat && a.Const.IsString && b.Const.IsString) value = LuaString.Concat(a.Const.AsString, b.Const.AsString);
                else return false;
                result.Replacement = Val.Of(value);
                return true;
            }
            case OpKind.Unary:
            {
                var a = instr.Args[0].Resolve();
                if (instr.Unary == UnaryOp.Not && Truth(a) is { } truth) { result.Replacement = Val.Of(LuaValue.FromBool(!truth)); return true; }
                if (!a.IsConst) return false;
                if (instr.Unary == UnaryOp.Neg && a.Const.IsNumber) { result.Replacement = Val.Of(-a.Const.Number); return true; }
                if (instr.Unary == UnaryOp.Len && a.Const.IsString) { result.Replacement = Val.Of(a.Const.AsString.Length); return true; }
                return false;
            }
            case OpKind.Element:
            {
                // A tuple element whose tuple turned out to start later.
                if (instr.Args[0].Resolve() is { Kind: ValKind.Spread, Index: > 0 } spread) { instr.Skip += spread.Index; instr.Args[0] = new Val(ValKind.Spread) { Base = spread.Base }; return true; }
                return false;
            }
        }
        return false;
    }

    /// <summary>A branch into a path the VM refuses is not part of the program.</summary>
    private bool TrimTraps()
    {
        var changed = false;
        foreach (var block in Blocks)
        {
            if (block.Exit != ExitKind.Branch) continue;
            bool then = block.Then!.Exit == ExitKind.Trap, other = block.Else!.Exit == ExitKind.Trap;
            if (!then && !other) continue;
            if (then && other) { block.Exit = ExitKind.Trap; block.Then = block.Else = null; }
            else { block.Exit = ExitKind.Jump; block.Then = then ? block.Else : block.Then; block.Else = null; }
            block.Values = []; changed = true;
        }
        return changed;
    }

    private bool MergeChains()
    {
        var changed = false;
        var absorbed = new HashSet<Block>();
        foreach (var block in Blocks.ToArray())
        {
            // An absorbed block still looks intact, but its instructions belong to another one now.
            if (absorbed.Contains(block)) continue;
            while (block.Exit == ExitKind.Jump && block.Then is { } next && next != block && next != Entry && next.Preds.Count == 1 && next.Phis.Count == 0)
            {
                foreach (var instr in next.Instrs) { instr.Block = block; if (instr.Result is not null) instr.Result.Home = block; }
                block.Instrs.AddRange(next.Instrs);
                block.Exit = next.Exit; block.Values = next.Values; block.Then = next.Then; block.Else = next.Else;
                foreach (var after in next.Successors)
                {
                    for (var i = 0; i < after.Preds.Count; i++) if (after.Preds[i] == next) after.Preds[i] = block;
                    foreach (var phi in after.Phis) for (var i = 0; i < phi.Inputs.Count; i++) if (phi.Inputs[i].From == next) phi.Inputs[i] = (block, phi.Inputs[i].Value);
                }
                Blocks.Remove(next); absorbed.Add(next);
                changed = true;
            }
        }
        return changed;
    }

    private void Normalize()
    {
        static Val Clean(Val value)
        {
            value = value.Resolve();
            if (value.Kind == ValKind.Spread)
            {
                var inner = value.Base!.Resolve();
                // A location that held a tuple resolves to the tuple itself.
                if (inner.Kind == ValKind.Spread) { value = new Val(ValKind.Spread) { Base = inner.Base!.Resolve(), Index = value.Index + inner.Index }; }
                else value.Base = inner;
            }
            return value;
        }
        foreach (var block in Blocks)
        {
            block.Instrs.RemoveAll(i => i.Result?.Replacement is not null);
            foreach (var instr in block.Instrs)
            {
                for (var i = 0; i < instr.Args.Length; i++) instr.Args[i] = Clean(instr.Args[i]);
                for (var i = 0; i < instr.Keys.Length; i++) instr.Keys[i] = Clean(instr.Keys[i]);
                for (var i = 0; i < instr.Captures.Length; i++) instr.Captures[i] = Clean(instr.Captures[i]);
            }
            for (var i = 0; i < block.Values.Length; i++) block.Values[i] = Clean(block.Values[i]);
            foreach (var phi in block.Phis) for (var i = 0; i < phi.Inputs.Count; i++) phi.Inputs[i] = (phi.Inputs[i].From, Clean(phi.Inputs[i].Value));
        }
    }

    private void MarkLive()
    {
        var work = new Stack<Val>();
        var seen = new HashSet<Val>();
        void Use(Val value)
        {
            value.Uses++;
            if (value.Kind == ValKind.Spread) { Use(value.Base!); return; }
            if (seen.Add(value)) work.Push(value);
        }
        foreach (var block in Blocks)
        {
            foreach (var instr in block.Instrs) if (instr.HasEffect || instr.Kind == OpKind.Index) { instr.Live = true; foreach (var value in instr.Operands) Use(value); }
            foreach (var value in block.Values) Use(value);
            foreach (var value in block.LoopBounds) Use(value);
        }
        while (work.TryPop(out var value))
        {
            if (value.Kind == ValKind.Phi) foreach (var (_, input) in value.Inputs) Use(input);
            if (value.Kind == ValKind.Op && !value.Instr!.Live) { value.Instr.Live = true; foreach (var operand in value.Instr.Operands) Use(operand); }
        }
        foreach (var block in Blocks) { block.Instrs.RemoveAll(i => !i.Live); block.Phis.RemoveAll(p => !seen.Contains(p)); }
    }

    /// <summary>Reverse postorder, so definitions come before uses outside loops.</summary>
    private void Reorder()
    {
        var order = new List<Block>(); var seen = new HashSet<Block>();
        var stack = new Stack<(Block Block, bool Done)>([(Entry, false)]);
        while (stack.TryPop(out var item))
        {
            if (item.Done) { order.Add(item.Block); continue; }
            if (!seen.Add(item.Block)) continue;
            stack.Push((item.Block, true));
            foreach (var next in item.Block.Successors) stack.Push((next, false));
        }
        order.Reverse();
        Blocks = order;
    }
}
