using Fable.Luau;
using Fable.Luau.Runtime;

namespace Fable.Decompiler;

/// <summary>Finds which definition of one variable reaches a point, adding merges where paths disagree.</summary>
internal sealed class Reaching(Dictionary<Block, Val> atEnd, Block entry, Func<Block, Val?> atEntry, bool isVariable)
{
    private readonly Dictionary<Block, Val> _entry = [];

    public Val AtEnd(Block block) => atEnd.TryGetValue(block, out var value) ? value.Resolve() : AtEntry(block);

    public Val AtEntry(Block block)
    {
        if (atEntry(block) is { } known) return known.Resolve();
        if (_entry.TryGetValue(block, out var value)) return value.Resolve();
        if (block == entry || block.Preds.Count == 0) return _entry[block] = Val.Of(LuaValue.Nil);
        if (block.Preds.Count == 1)
        {
            // A chain of single predecessors cannot loop back without passing a merge.
            return _entry[block] = AtEnd(block.Preds[0]);
        }
        var phi = new Val(ValKind.Phi) { Home = block, IsVariable = isVariable };
        _entry[block] = phi;
        foreach (var pred in block.Preds.ToArray()) phi.Inputs.Add((pred, AtEnd(pred)));
        block.Phis.Add(phi);
        return phi;
    }
}

internal sealed partial class Ssa
{
    private static Val Swap(Val operand, Func<Val, Val?> map)
    {
        operand = operand.Resolve();
        if (operand.Kind != ValKind.Spread) return map(operand) ?? operand;
        return map(operand.Base!.Resolve()) is { } other ? other.Kind == ValKind.Spread ? new Val(ValKind.Spread) { Base = other.Base, Index = other.Index + operand.Index } : new Val(ValKind.Spread) { Base = other, Index = operand.Index } : operand;
    }

    // ---- scratch tables -------------------------------------------------------------------------------------------

    /// <summary>
    /// Replaces tables that never leave the function and are only accessed with constant keys by plain values, one per key.
    /// </summary>
    private bool ForwardTables()
    {
        var tables = Blocks.SelectMany(b => b.Instrs).Where(i => i.Kind == OpKind.Table).ToArray();
        if (tables.Length == 0) return false;
        var users = tables.ToDictionary(t => t.Result!, _ => new List<Instr?>());
        void Use(Val value, Instr? instr) { value = value.Resolve(); if (value.Kind == ValKind.Spread) value = value.Base!.Resolve(); if (users.TryGetValue(value, out var list)) list.Add(instr); }
        foreach (var block in Blocks)
        {
            foreach (var instr in block.Instrs)
            {
                var slot = 0;
                foreach (var operand in instr.Operands) Use(operand, slot++ == 0 && instr.Kind is OpKind.Index or OpKind.SetIndex ? instr : null);
            }
            foreach (var value in block.Values) Use(value, null);
            foreach (var phi in block.Phis) foreach (var (_, value) in phi.Inputs) Use(value, null);
        }
        var changed = false;
        foreach (var table in tables)
        {
            var list = users[table.Result!];
            if (!list.Any(i => i?.Kind == OpKind.Index) || list.Any(i => i is null || i.Args[1].Resolve() is not { IsConst: true, Const.IsNil: false } || i.Kind == OpKind.SetIndex && i.Args[2].Resolve().Kind == ValKind.Spread)) continue;
            // The program's own tables stay: a scratch table holds one slot.
            var keys = list.Select(i => i!.Args[1].Resolve().Const).Distinct().ToArray();
            if (keys.Length != 1 || table.Args.Length > 1) continue;
            var initial = Val.Of(LuaValue.Nil);
            if (table.Args.Length == 1)
            {
                var key = table.Keys[0].Resolve();
                if (!key.IsConst || table.Args[0].Resolve().Kind == ValKind.Spread || !(key.Const.IsNil ? 1 : key.Const).Equals(keys[0])) continue;
                initial = table.Args[0].Resolve();
            }
            if (list.Any(i => i!.Kind == OpKind.SetIndex && i.Args[2].Resolve() == table.Result)) continue;
            var touching = list.Select(i => i!).ToHashSet();
            var ends = new Dictionary<Block, Val>();
            foreach (var block in touching.Select(i => i.Block).Append(table.Block).Distinct())
                foreach (var instr in block.Instrs) if (instr == table) ends[block] = initial; else if (touching.Contains(instr) && instr.Kind == OpKind.SetIndex) ends[block] = instr.Args[2].Resolve();
            var reaching = new Reaching(ends, Entry, _ => null, false);
            foreach (var block in touching.Select(i => i.Block).Distinct().ToArray())
            {
                Val? now = null;
                foreach (var instr in block.Instrs.ToArray())
                {
                    if (instr == table) now = initial;
                    if (!touching.Contains(instr)) continue;
                    if (instr.Kind == OpKind.SetIndex) now = instr.Args[2].Resolve();
                    else instr.Result!.Replacement = (now ??= reaching.AtEntry(block)).Resolve();
                    block.Instrs.Remove(instr);
                }
            }
            table.Block.Instrs.Remove(table);
            changed = true;
        }
        return changed;
    }

    // ---- jumps ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A block that only tests a merged value is skipped by every path on which the value's truth is already known. This turns the
    /// interpreter's "keep or drop" short-circuit code back into plain branches. A variable of the program stays: <c>local x = a and b</c>
    /// followed by a test of x is what was written.
    /// </summary>
    private bool ThreadJumps()
    {
        Dictionary<Block, Block?>? idom = null;
        foreach (var join in Blocks)
        {
            if (join.Exit != ExitKind.Branch || join.Instrs.Count != 0 || join.Values.Length == 0 || join.Values[0].Resolve() is not { Kind: ValKind.Phi, IsVariable: false } phi || phi.Home != join) continue;
            foreach (var pred in join.Preds.ToArray())
            {
                if (pred.Exit != ExitKind.Jump) continue;
                var value = phi.Inputs.First(i => i.From == pred).Value.Resolve();
                if ((Truth(value) ?? KnownFrom(pred, value)) is not { } truth) continue;
                var target = truth ? join.Then! : join.Else!;
                if (target == join || target.Preds.Contains(pred)) continue;
                // Skipping a loop header would give the loop a second entrance.
                idom ??= Dominance().Idom;
                if (join.Preds.Any(p => Dominates(idom, join, p))) continue;

                var carried = join.Phis.ToDictionary(p => p, p => p.Inputs.First(i => i.From == pred).Value.Resolve());
                foreach (var next in target.Phis) next.Inputs.Add((pred, next.Inputs.First(i => i.From == join).Value.Resolve() is var input && carried.TryGetValue(input, out var own) ? own : input));
                pred.Then = target; target.Preds.Add(pred); join.Preds.Remove(pred);
                foreach (var p in join.Phis) p.Inputs.RemoveAll(i => i.From == pred);

                // Values merged in the skipped block now reach later code along two ways.
                foreach (var (merged, incoming) in carried)
                {
                    var reaching = new Reaching(new() { [pred] = incoming, [join] = merged }, Entry, b => b == join ? merged : null, merged.IsVariable);
                    foreach (var block in Blocks.ToArray())
                    {
                        if (block == join) continue;
                        Val? here = null;
                        Val? Map(Val v) => v == merged ? here ??= reaching.AtEntry(block) : null;
                        foreach (var instr in block.Instrs)
                        {
                            for (var i = 0; i < instr.Args.Length; i++) instr.Args[i] = Swap(instr.Args[i], Map);
                            for (var i = 0; i < instr.Keys.Length; i++) instr.Keys[i] = Swap(instr.Keys[i], Map);
                            for (var i = 0; i < instr.Captures.Length; i++) instr.Captures[i] = Swap(instr.Captures[i], Map);
                        }
                        for (var i = 0; i < block.Values.Length; i++) block.Values[i] = Swap(block.Values[i], Map);
                        foreach (var p in block.Phis.ToArray())
                            for (var i = 0; i < p.Inputs.Count; i++)
                                if (p.Inputs[i].Value.Resolve() == merged && p.Inputs[i].From != join) p.Inputs[i] = (p.Inputs[i].From, reaching.AtEnd(p.Inputs[i].From));
                    }
                }
                return true;
            }
        }
        return false;
    }
}
