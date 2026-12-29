using Fable.Luau;
using Fable.Luau.Runtime;

namespace Fable.Decompiler;

/// <summary>Puts moved blocks back: a function created only to be called on the spot becomes part of its parent.</summary>
internal sealed partial class Ssa
{
    /// <summary>For each inlined call, what every way out of the moved block returned.</summary>
    private readonly Dictionary<Val, Dictionary<Block, Val[]>> _returned = [];

    private bool InlineMovedBlocks()
    {
        foreach (var block in Blocks)
            foreach (var call in block.Instrs)
            {
                if (call.Kind != OpKind.Call || call.Args[0].Resolve() is not { Kind: ValKind.Op, Instr: { Kind: OpKind.Closure, Function: { IsMovedBlock: true } child } closure } created) continue;
                if (Blocks.Sum(b => b.Instrs.Sum(i => i.Operands.Count(o => o.Resolve() == created)) + b.Values.Count(v => v.Resolve() == created)) != 1) { child.IsMovedBlock = false; continue; }
                if (child.IsVararg && call.Args.Length > 1 && !(call.Args.Length == 2 && call.Args[1].Resolve() is { Kind: ValKind.Spread, Index: 0 } rest && rest.Base!.Resolve().Kind == ValKind.Varargs && child.Parameters == 0)) { child.IsMovedBlock = false; continue; }
                Inline(block, call, closure, child);
                return true;
            }
        return false;
    }

    private void Inline(Block block, Instr call, Instr closure, GuestFunction child)
    {
        // The block's variables join ours under names of their own.
        string Rename(string cell) => cell.StartsWith("up.", StringComparison.Ordinal)
            ? child.Captures[int.Parse(cell[3..].TrimEnd('^')) - 1].Cell is { } outer ? outer : cell : child.Name + "/" + cell;
        foreach (var inner in child.Children)
            inner.Captures = inner.Captures.Select(c => c.Cell is { } cell ? c with { Cell = Rename(cell) } : c).ToList();
        _function.Children.Remove(child); _function.Children.AddRange(child.Children);

        var body = new Ssa(child, raw: true);
        var captured = new Dictionary<int, Val>(); var at = 0;
        for (var i = 0; i < child.Captures.Count; i++) if (child.Captures[i].Cell is not { } cell || Promoted.Contains(cell)) captured[i + 1] = closure.Captures[at++];
        foreach (var (index, value) in body._upvalues) value.Replacement = captured.TryGetValue(index, out var outside) ? outside.Resolve() : Val.Of(LuaValue.Nil);
        foreach (var (index, value) in body._params) value.Replacement = index < call.Args.Length ? call.Args[index].Resolve() : Val.Of(LuaValue.Nil);
        body._varargs.Replacement = _varargs;
        foreach (var name in body.Promoted) Promoted.Add(child.Name + "/" + name);
        foreach (var inside in body.Blocks)
        {
            inside.Id = _ids++;
            foreach (var instr in inside.Instrs.ToArray())
            {
                if (instr.Kind is not (OpKind.Load or OpKind.Store or OpKind.NewCell)) continue;
                var place = instr.Name;
                instr.Name = Rename(place);
                // A captured value that needed no cell is read directly.
                if (instr.Kind == OpKind.Load && place.StartsWith("up.", StringComparison.Ordinal) && captured.TryGetValue(int.Parse(place[3..].TrimEnd('^')), out var direct)) { instr.Result!.Replacement = direct.Resolve(); inside.Instrs.Remove(instr); }
            }
        }

        var after = new Block(_ids++) { Exit = block.Exit, Values = block.Values, Then = block.Then, Else = block.Else };
        var position = block.Instrs.IndexOf(call);
        after.Instrs.AddRange(block.Instrs.Skip(position + 1));
        block.Instrs.RemoveRange(position, block.Instrs.Count - position);
        block.Instrs.Remove(closure);
        foreach (var instr in after.Instrs) { instr.Block = after; if (instr.Result is not null) instr.Result.Home = after; }
        foreach (var next in after.Successors)
        {
            for (var i = 0; i < next.Preds.Count; i++) if (next.Preds[i] == block) next.Preds[i] = after;
            foreach (var phi in next.Phis) for (var i = 0; i < phi.Inputs.Count; i++) if (phi.Inputs[i].From == block) phi.Inputs[i] = (after, phi.Inputs[i].Value);
        }
        block.Exit = ExitKind.Jump; block.Values = []; block.Then = body.Entry; block.Else = null;
        body.Entry.Preds.Add(block);

        var ways = new Dictionary<Block, Val[]>();
        foreach (var inside in body.Blocks)
        {
            Blocks.Add(inside);
            if (inside.Exit != ExitKind.Return) continue;
            ways[inside] = inside.Values.Select(v => v.Resolve()).ToArray();
            inside.Exit = ExitKind.Jump; inside.Values = []; inside.Then = after;
            after.Preds.Add(inside);
        }
        Blocks.Add(after);

        // Single results become ordinary merged values.
        var result = call.Result!;
        _returned[result] = ways;
        var merged = new Dictionary<int, Val>();
        foreach (var instr in Blocks.SelectMany(b => b.Instrs).Where(i => i.Kind == OpKind.Element && i.Args[0].Resolve() is { Kind: ValKind.Spread } s && s.Base!.Resolve() == result).ToArray())
        {
            var index = instr.Skip + instr.Args[0].Resolve().Index;
            if (!merged.TryGetValue(index, out var phi))
            {
                merged[index] = phi = new Val(ValKind.Phi) { Home = after, Location = $"{child.Name}/result{index}" };
                foreach (var (way, values) in ways) phi.Inputs.Add((way, Pick(way, values, index)));
                after.Phis.Add(phi);
            }
            instr.Result!.Replacement = phi;
            instr.Block.Instrs.Remove(instr);
        }
    }

    private static Val Pick(Block way, Val[] values, int index)
    {
        if (values.Length > 0 && index >= values.Length - 1 && values[^1] is { Kind: ValKind.Spread } open)
        {
            var element = new Instr(OpKind.Element, [new Val(ValKind.Spread) { Base = open.Base }]) { Skip = open.Index + index - values.Length + 1, Block = way };
            element.Result = new Val(ValKind.Op) { Instr = element, Home = way };
            way.Instrs.Add(element);
            return element.Result;
        }
        return index < values.Length ? values[index] : Val.Of(LuaValue.Nil);
    }

    /// <summary><c>return rest-of-results</c> after an inlined call returns what that way out produced.</summary>
    private bool ForwardReturns()
    {
        if (_returned.Count == 0) return false;
        foreach (var exit in Blocks)
        {
            if (exit.Exit != ExitKind.Return || exit.Values.LastOrDefault()?.Resolve() is not { Kind: ValKind.Spread } open || !_returned.TryGetValue(open.Base!.Resolve(), out var ways)) continue;
            if (exit.Instrs.Count != 0 || exit.Phis.Count != 0) continue;
            foreach (var pred in exit.Preds.ToArray())
            {
                if (pred.Exit != ExitKind.Jump || !ways.TryGetValue(pred, out var values)) continue;
                pred.Exit = ExitKind.Return; pred.Then = null;
                var tail = open.Index < values.Length ? values.Skip(open.Index) : values.Length > 0 && values[^1] is { Kind: ValKind.Spread } more ? [new Val(ValKind.Spread) { Base = more.Base, Index = more.Index + open.Index - values.Length + 1 }] : [];
                pred.Values = [.. exit.Values.SkipLast(1), .. tail];
                exit.Preds.Remove(pred);
                return true;
            }
        }
        // One way out: its values are known everywhere.
        foreach (var (call, ways) in _returned)
        {
            if (ways.Count != 1) continue;
            var values = ways.Values.First();
            Val[] Expand(Val[] list) => list.LastOrDefault()?.Resolve() is { Kind: ValKind.Spread } open && open.Base!.Resolve() == call
                ? [.. list.SkipLast(1), .. open.Index < values.Length ? values.Skip(open.Index) : []] : list;
            foreach (var block in Blocks)
            {
                if (Expand(block.Values) is var expanded && expanded != block.Values) { block.Values = expanded; return true; }
                foreach (var instr in block.Instrs) if (instr.Kind == OpKind.Call && Expand(instr.Args) is var args && args != instr.Args) { instr.Args = args; return true; }
            }
        }
        return false;
    }
}
