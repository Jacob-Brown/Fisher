using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;

namespace Fable.Decompiler;

/// <summary>Control-flow and memory simplifications over SSA.</summary>
internal sealed partial class Ssa
{
    // ---- dominance ------------------------------------------------------------------------------------------------

    public static Dictionary<Block, Block?> Dominators(Block entry, List<Block> order, Dictionary<Block, int> index)
    {
        var idom = new Dictionary<Block, Block?> { [entry] = null };
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var block in order)
            {
                if (block == entry) continue;
                Block? best = null;
                foreach (var pred in block.Preds)
                {
                    if (!idom.ContainsKey(pred)) continue;
                    if (best is null) { best = pred; continue; }
                    Block? a = pred, b = best;
                    while (a != b) { while (index[a!] > index[b!]) a = idom[a!]; while (index[b!] > index[a!]) b = idom[b!]; }
                    best = a;
                }
                if (best is not null && (!idom.TryGetValue(block, out var old) || old != best)) { idom[block] = best; changed = true; }
            }
        }
        return idom;
    }

    private (Dictionary<Block, Block?> Idom, Dictionary<Block, int> Index) Dominance()
    {
        Reorder();
        var index = Blocks.Select((b, i) => (b, i)).ToDictionary(p => p.b, p => p.i);
        return (Dominators(Entry, Blocks, index), index);
    }

    private static bool Dominates(Dictionary<Block, Block?> idom, Block a, Block b) { for (Block? at = b; at is not null; at = idom.GetValueOrDefault(at)) if (at == a) return true; return false; }

    /// <summary>Whether a block can run more than once in one call.</summary>
    public bool Repeats(Block block)
    {
        var seen = new HashSet<Block>(); var work = new Stack<Block>(block.Successors);
        while (work.TryPop(out var next)) { if (next == block) return true; if (seen.Add(next)) foreach (var after in next.Successors) work.Push(after); }
        return false;
    }

    // ---- jumps ----------------------------------------------------------------------------------------------------

    /// <summary>The truth of a value on a path, from the branch that leads there.</summary>
    private static bool? KnownFrom(Block block, Val value)
    {
        for (var at = block; at.Preds.Count == 1; at = at.Preds[0])
        {
            var pred = at.Preds[0];
            if (pred.Exit == ExitKind.Branch && pred.Then != pred.Else && pred.Values[0].Resolve() == value) return pred.Then == at;
            if (pred == block) return null;
        }
        return null;
    }

    /// <summary>A test whose answer an earlier test on the only path here already gave.</summary>
    private bool FoldKnownBranches()
    {
        var changed = false;
        foreach (var block in Blocks)
        {
            if (block.Exit != ExitKind.Branch || block.Values.Length == 0 || KnownFrom(block, block.Values[0].Resolve()) is not { } truth) continue;
            block.Exit = ExitKind.Jump; if (!truth) block.Then = block.Else; block.Else = null; block.Values = [];
            changed = true;
        }
        return changed;
    }

    /// <summary>Removes blocks that do nothing but jump, where no merge depends on them.</summary>
    private bool SkipEmpty()
    {
        var changed = false;
        foreach (var block in Blocks.ToArray())
        {
            if (block == Entry || block.Exit != ExitKind.Jump || block.Instrs.Count != 0 || block.Phis.Count != 0 || block.Then is not { } target || target == block || target.Phis.Count != 0) continue;
            foreach (var pred in block.Preds.ToArray())
            {
                if (pred.Exit == ExitKind.Branch && (pred.Then == target || pred.Else == target)) continue;
                if (pred.Then == block) pred.Then = target;
                if (pred.Else == block) pred.Else = target;
                block.Preds.Remove(pred); target.Preds.Add(pred);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Drops computations nobody reads so they do not hide the shape of the control flow.</summary>
    private bool RemoveDead()
    {
        var used = new HashSet<Val>();
        void Use(Val value) { value = value.Resolve(); used.Add(value.Kind == ValKind.Spread ? value.Base!.Resolve() : value); }
        foreach (var block in Blocks)
        {
            foreach (var instr in block.Instrs) foreach (var value in instr.Operands) Use(value);
            foreach (var value in block.Values) Use(value);
            foreach (var phi in block.Phis) foreach (var (_, value) in phi.Inputs) if (value.Resolve() != phi) Use(value);
        }
        var changed = false;
        foreach (var block in Blocks)
        {
            changed |= block.Instrs.RemoveAll(i => !i.HasEffect && i.Kind != OpKind.Index && i.Result is { } r && !used.Contains(r)) > 0;
            changed |= block.Phis.RemoveAll(p => !used.Contains(p)) > 0;
        }
        return changed;
    }

    // ---- numeric loops --------------------------------------------------------------------------------------------

    private static Val Strip(Val value)
    {
        value = value.Resolve();
        return value is { Kind: ValKind.Op, Instr: { Kind: OpKind.Binary, Binary: BinaryOp.Add } add } && add.Args[1].Resolve() is { IsConst: true, Const: { IsNumber: true, Number: 0 } } ? Strip(add.Args[0]) : value;
    }

    /// <summary>The interpreter coerces loop bounds with <c>x + 0</c> on every step; on numbers that is the identity.</summary>
    private bool DropCoercions()
    {
        // Greatest fixpoint: assume arithmetic yields numbers until an operand says otherwise.
        var other = new HashSet<Val>();
        bool Numeric(Val value) { value = value.Resolve(); return value.IsConst ? value.Const.IsNumber : value.Kind is ValKind.Op or ValKind.Phi && !other.Contains(value); }
        for (var again = true; again;)
        {
            again = false;
            foreach (var block in Blocks)
            {
                foreach (var phi in block.Phis) if (!other.Contains(phi) && !phi.Inputs.All(i => i.Value.Resolve() == phi || Numeric(i.Value))) { other.Add(phi); again = true; }
                foreach (var instr in block.Instrs)
                    if (instr.Result is { } result && !other.Contains(result))
                    {
                        var number = instr.Kind == OpKind.Unary && instr.Unary == UnaryOp.Len || instr.Kind == OpKind.Unary && instr.Unary == UnaryOp.Neg && Numeric(instr.Args[0])
                            || instr.Kind == OpKind.Binary && instr.Binary is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Mod or BinaryOp.Pow or BinaryOp.FloorDiv && instr.Args.All(Numeric);
                        if (!number) { other.Add(result); again = true; }
                    }
            }
        }
        var changed = false;
        foreach (var block in Blocks)
        {
            foreach (var instr in block.Instrs)
                if (instr.Result is { Replacement: null } result && instr is { Kind: OpKind.Binary, Binary: BinaryOp.Add } && instr.Args[1].Resolve() is { IsConst: true, Const: { IsNumber: true, Number: 0 } } && Numeric(instr.Args[0]))
                { result.Replacement = instr.Args[0].Resolve(); changed = true; }
            // A bound that is only ever coerced again keeps the value it started with.
            foreach (var phi in block.Phis.ToArray())
            {
                var starts = phi.Inputs.Select(i => Strip(i.Value)).Where(v => v != phi).Distinct().ToArray();
                if (phi.Inputs.Count > 1 && starts.Length == 1 && phi.Inputs.Any(i => i.Value.Resolve() != phi && Strip(i.Value) == phi)) { phi.Replacement = phi.Inputs.First(i => Strip(i.Value) != phi).Value.Resolve(); block.Phis.Remove(phi); changed = true; }
            }
        }
        return changed;
    }

    private void NumericLoops()
    {
        var (idom, index) = Dominance();
        foreach (var header in Blocks.ToArray())
        {
            var latches = header.Preds.Where(p => index[p] >= index[header] && Dominates(idom, header, p)).ToArray();
            var outside = header.Preds.Except(latches).ToArray();
            if (latches.Length != 1 || outside.Length != 1 || outside[0].Exit != ExitKind.Jump) continue;
            var nodes = new HashSet<Block> { header }; var work = new Stack<Block>([latches[0]]);
            while (work.TryPop(out var node)) if (nodes.Add(node)) foreach (var pred in node.Preds) work.Push(pred);
            foreach (var variable in header.Phis.ToArray()) if (Match(header, outside[0], latches[0], nodes, variable)) break;
        }
    }

    /// <summary>
    /// <c>for k, v in f, s, c</c>: the header calls the iterator with the state and the control variable, leaves when the first result
    /// is nil, and feeds that result back as the next control value.
    /// </summary>
    private void IteratorLoops()
    {
        var (idom, index) = Dominance();
        foreach (var header in Blocks.ToArray())
        {
            var latches = header.Preds.Where(p => index[p] >= index[header] && Dominates(idom, header, p)).ToArray();
            var outside = header.Preds.Except(latches).ToArray();
            if (latches.Length == 0 || outside.Length != 1 || outside[0].Exit != ExitKind.Jump || header.Exit != ExitKind.Branch || header.Numeric is not null) continue;
            var call = header.Instrs.FirstOrDefault(i => i.Kind == OpKind.Call);
            if (call is null || call.Args.Length != 3 || header.Instrs.TakeWhile(i => i != call).Any(i => i.Kind != OpKind.Global)) continue;
            var elements = header.Instrs.Where(i => i.Kind == OpKind.Element && i.Args[0].Resolve().Base?.Resolve() == call.Result).ToArray();
            var control = elements.FirstOrDefault(e => e.Skip == 0)?.Result;
            if (control is null || call.Args[2].Resolve() is not { Kind: ValKind.Phi } phi || phi.Home != header) continue;
            if (!latches.All(l => phi.Inputs.First(i => i.From == l).Value.Resolve() == control)) continue;
            if (header.Values[0].Resolve() is not { Instr: { Kind: OpKind.Binary, Binary: BinaryOp.Eq or BinaryOp.Ne } test } || test.Block != header || test.Args[0].Resolve() != control || test.Args[1].Resolve() is not { IsConst: true, Const.IsNil: true }) continue;
            if (header.Instrs.Any(i => i != call && i != test && i.Kind != OpKind.Global && !elements.Contains(i))) continue;
            // Every other use of the control value would see it change in the middle of an iteration.
            if (Blocks.SelectMany(b => b.Instrs).Any(i => i != call && i.Operands.Any(o => o.Resolve() == phi)) || Blocks.Any(b => b.Values.Any(v => v.Resolve() == phi)) || Blocks.SelectMany(b => b.Phis).Any(p => p != phi && p.Inputs.Any(i => i.Value.Resolve() == phi))) continue;
            var nodes = new HashSet<Block> { header }; var work = new Stack<Block>(latches);
            while (work.TryPop(out var node)) if (nodes.Add(node)) foreach (var pred in node.Preds) work.Push(pred);
            Val function = call.Args[0].Resolve(), state = call.Args[1].Resolve(), start = phi.Inputs.First(i => i.From == outside[0]).Value.Resolve();
            if (state.Home is { } home && nodes.Contains(home) || function.Kind != ValKind.Op && function.Home is { } other && nodes.Contains(other)) continue;
            var (body, exit) = test.Binary == BinaryOp.Eq ? (header.Else!, header.Then!) : (header.Then!, header.Else!);
            if (!nodes.Contains(body) || nodes.Contains(exit)) continue;

            var before = outside[0];
            before.LoopBounds = Source(function, state, start) is { } source ? [source] : function.Instr?.Block == header ? [Hoist(function, before), state, start] : [function, state, start];
            var variables = new List<Val>();
            for (var i = 0; i <= elements.Max(e => e.Skip); i++)
            {
                var variable = new Val(ValKind.Phi) { Home = header, IsLoopVariable = true };
                foreach (var element in elements.Where(e => e.Skip == i)) element.Result!.Replacement = variable;
                variables.Add(variable); header.Phis.Add(variable);
            }
            header.Phis.Remove(phi); header.Instrs.Clear(); header.Values = []; header.Then = body; header.Else = exit;
            header.Iterator = new(variables.ToArray(), body, exit);
            Normalize(); Reorder();
            (idom, index) = Dominance();
        }
    }

    private static Val Hoist(Val global, Block before)
    {
        var copy = new Instr(OpKind.Global, []) { Name = global.Instr!.Name, Block = before };
        copy.Result = new Val(ValKind.Op) { Instr = copy, Home = before };
        before.Instrs.Add(copy);
        return copy.Result;
    }

    /// <summary>The single call, such as <c>pairs(t)</c>, whose three results drive the loop.</summary>
    private Val? Source(Val function, Val state, Val start)
    {
        static (Val Call, int Index)? From(Val v) => v.Instr is { Kind: OpKind.Element } e && e.Args[0].Resolve() is { Kind: ValKind.Spread, Index: 0 } s && s.Base!.Resolve() is { Kind: ValKind.Op } call ? (call, e.Skip) : null;
        if (From(state) is not (var origin, 1) || !(From(start) is (var again, 2) && again == origin)) return null;
        // The interpreter calls next itself when pairs handed it out.
        if (!(From(function) is (var third, 0) && third == origin) && function.Instr is not { Kind: OpKind.Global, Name: "next" }) return null;
        foreach (var block in Blocks) block.Instrs.RemoveAll(i => i.Kind == OpKind.Element && From(i.Result!) is (var c, _) && c == origin);
        return new Val(ValKind.Spread) { Base = origin };
    }

    private bool Match(Block header, Block before, Block latch, HashSet<Block> nodes, Val variable)
    {
        var next = variable.Inputs.First(i => i.From == latch).Value.Resolve();
        if (next is not { Kind: ValKind.Op, Instr: { Kind: OpKind.Binary, Binary: BinaryOp.Add } increment } || Strip(increment.Args[0]) != variable) return false;
        var step = Strip(increment.Args[1]);
        bool Invariant(Val v) => v.Kind != ValKind.Op && v.Kind != ValKind.Phi || !nodes.Contains(v.Home!);
        if (!Invariant(step)) return false;

        // One comparison "variable <= limit" (or ">=" for a negative step) choosing between the body and the exit.
        (Val Limit, Block Body, Block Exit)? Test(Block at, bool down)
        {
            if (at.Exit != ExitKind.Branch || at.Values[0].Resolve() is not { Kind: ValKind.Op, Instr: { Kind: OpKind.Binary } compare } || compare.Block != at) return null;
            if (at.Instrs.Any(i => i != compare && !(i.Result is { } r && Strip(r) != r))) return null;
            Val a = Strip(compare.Args[0]), b = Strip(compare.Args[1]);
            var op = compare.Binary;
            if (b == variable) { (a, b) = (b, a); op = op switch { BinaryOp.Le => BinaryOp.Ge, BinaryOp.Ge => BinaryOp.Le, BinaryOp.Lt => BinaryOp.Gt, BinaryOp.Gt => BinaryOp.Lt, _ => op }; }
            if (a != variable || !Invariant(b)) return null;
            var (inside, leaves) = op == (down ? BinaryOp.Ge : BinaryOp.Le) ? (at.Then!, at.Else!) : op == (down ? BinaryOp.Lt : BinaryOp.Gt) ? (at.Else!, at.Then!) : (null!, null!);
            return inside is null || !nodes.Contains(inside) || nodes.Contains(leaves) ? null : (b, inside, leaves);
        }
        static Block Through(Block block) { while (block.Exit == ExitKind.Jump && block.Instrs.Count == 0 && block.Phis.Count == 0 && block.Preds.Count == 1 && block.Then!.Phis.Count == 0) block = block.Then!; return block; }

        Val limit; Block body, exit; Block[] tests = [header];
        if (step.IsConst)
        {
            if (!step.Const.IsNumber || step.Const.Number == 0 || Test(header, step.Const.Number < 0) is not { } found) return false;
            (limit, body, exit) = found;
        }
        else
        {
            // The sign of the step is tested first, then the matching comparison.
            if (header.Exit != ExitKind.Branch || header.Values[0].Resolve() is not { Instr: { Kind: OpKind.Binary, Binary: BinaryOp.Ge } sign } || Strip(sign.Args[0]) != step || sign.Args[1].Resolve() is not { IsConst: true, Const: { IsNumber: true, Number: 0 } }) return false;
            if (header.Instrs.Any(i => i != sign && !(i.Result is { } r && Strip(r) != r))) return false;
            if (Test(header.Then!, false) is not { } up || Test(header.Else!, true) is not { } down || up.Limit != down.Limit || Through(up.Body) != Through(down.Body) || Through(up.Exit) != Through(down.Exit)) return false;
            tests = [header, header.Then!, header.Else!];
            (limit, body, exit) = (up.Limit, Through(up.Body), Through(up.Exit));
            if (body.Phis.Count > 0 || exit.Phis.Count > 0) return false;
        }

        // The increment and the bound checks become the loop statement itself. A leftover use of a coerced bound means they were not.
        var gone = tests.SelectMany(t => t.Instrs).Append(increment).ToHashSet();
        foreach (var block in Blocks)
        {
            foreach (var instr in block.Instrs) if (!gone.Contains(instr)) foreach (var operand in instr.Operands) if (operand.Resolve() is { Kind: ValKind.Op } v && gone.Contains(v.Instr!) && Strip(v) != variable) return false;
            if (!tests.Contains(block)) foreach (var value in block.Values) if (value.Resolve() is { Kind: ValKind.Op } v && gone.Contains(v.Instr!) && Strip(v) != variable) return false;
            foreach (var phi in block.Phis) foreach (var (_, value) in phi.Inputs) if (phi != variable && value.Resolve() is { Kind: ValKind.Op } v && gone.Contains(v.Instr!) && Strip(v) != variable) return false;
        }
        foreach (var instr in gone) if (instr.Result is { } r && Strip(r) == variable && r != next) r.Replacement = variable;
        before.LoopBounds = [variable.Inputs.First(i => i.From == before).Value.Resolve(), limit, step];
        foreach (var instr in gone) instr.Block.Instrs.Remove(instr);
        variable.Inputs.Clear(); variable.IsLoopVariable = true;
        header.Exit = ExitKind.Branch; header.Values = []; header.Then = body; header.Else = exit;
        foreach (var test in tests.Skip(1)) { Blocks.Remove(test); foreach (var after in test.Successors) after.Preds.Remove(test); }
        if (tests.Length > 1) { body.Preds.Add(header); exit.Preds.Add(header); }
        header.Numeric = new(variable, body, exit);
        Normalize(); Reachable(); Reorder();
        return true;
    }
}
