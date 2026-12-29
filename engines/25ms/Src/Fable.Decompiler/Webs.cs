namespace Fable.Decompiler;

/// <summary>Groups phi-connected values into source variables wherever their lifetimes allow one variable to hold them all.</summary>
internal sealed class Webs
{
    private readonly List<Block> _blocks;
    private readonly Dictionary<Val, Val> _parent = [];
    private readonly Dictionary<Val, List<Val>> _members = [];
    private readonly Dictionary<Val, List<(Block Block, int At)>> _uses = [];
    private readonly Dictionary<Val, int> _definedAt = [];

    public Webs(List<Block> blocks, IEnumerable<Val> pinned)
    {
        _blocks = blocks;
        var fixedValues = pinned.ToHashSet();
        void Use(Val value, Block block, int at)
        {
            if (value.Kind == ValKind.Spread) value = value.Base!;
            if (!_uses.TryGetValue(value, out var list)) _uses[value] = list = [];
            list.Add((block, at));
        }
        foreach (var block in blocks)
        {
            for (var i = 0; i < block.Instrs.Count; i++)
            {
                foreach (var operand in block.Instrs[i].Operands) Use(operand, block, i);
                if (block.Instrs[i].Result is { } result) _definedAt[result] = i;
            }
            foreach (var value in block.Values) Use(value, block, int.MaxValue);
            foreach (var value in block.LoopBounds) Use(value, block, int.MaxValue);
            foreach (var next in block.Successors)
                foreach (var phi in next.Phis)
                    foreach (var (from, value) in phi.Inputs) if (from == block) Use(value, block, int.MaxValue);
        }
        foreach (var block in blocks)
            foreach (var phi in block.Phis)
                foreach (var (_, input) in phi.Inputs)
                    if (input.Kind is ValKind.Op or ValKind.Phi or ValKind.Param && !fixedValues.Contains(input) && !fixedValues.Contains(phi) && !phi.IsLoopVariable && !input.IsLoopVariable && !IsTuple(input) && Find(phi) != Find(input)) TryUnion(phi, input);
    }

    private static bool IsTuple(Val value) => value.Instr?.Kind == OpKind.Call;

    public Val Find(Val value)
    {
        while (_parent.TryGetValue(value, out var up)) value = up;
        return value;
    }

    public IReadOnlyList<Val> Members(Val value) => _members.TryGetValue(Find(value), out var list) ? list : [value];

    private void TryUnion(Val a, Val b)
    {
        var x = Find(a); var y = Find(b);
        var union = new List<Val>(Members(x)); union.AddRange(Members(y));
        if (union.Count(v => v.Kind == ValKind.Param) > 1 || !Compatible(union)) return;
        _parent[y] = x;
        _members.Remove(y);
        _members[x] = union;
    }

    /// <summary>True when, at every use of a member, that member is the last one written.</summary>
    private bool Compatible(List<Val> members)
    {
        var set = members.ToHashSet();
        var phiAt = new Dictionary<Block, Val>();
        var defs = new Dictionary<Block, List<(int At, Val Value)>>();
        foreach (var value in members)
        {
            if (value.Kind == ValKind.Phi) { if (!phiAt.TryAdd(value.Home!, value)) return false; }
            else if (value.Kind == ValKind.Op)
            {
                if (!defs.TryGetValue(value.Home!, out var list)) defs[value.Home!] = list = [];
                list.Add((_definedAt[value], value));
            }
        }
        foreach (var list in defs.Values) list.Sort((p, q) => p.At.CompareTo(q.At));
        var entry = new Dictionary<Block, Val?>();
        var known = new HashSet<Block>();
        var param = members.FirstOrDefault(v => v.Kind == ValKind.Param);
        Val? AtEntry(Block block) => phiAt.TryGetValue(block, out var phi) ? phi : entry.GetValueOrDefault(block);
        Val? AtExit(Block block) => defs.TryGetValue(block, out var list) ? list[^1].Value : AtEntry(block);
        var work = new Queue<Block>(_blocks.Take(1));
        if (_blocks.Count > 0) { entry[_blocks[0]] = param; known.Add(_blocks[0]); }
        while (work.TryDequeue(out var block))
        {
            var current = AtExit(block);
            foreach (var next in block.Successors)
            {
                if (known.Add(next)) { entry[next] = current; work.Enqueue(next); }
                else if (entry[next] is { } old && old != current) { entry[next] = null; work.Enqueue(next); }
            }
        }
        foreach (var value in members)
        {
            if (!_uses.TryGetValue(value, out var uses)) continue;
            foreach (var (block, at) in uses)
            {
                if (!known.Contains(block)) continue;
                var current = AtEntry(block);
                if (defs.TryGetValue(block, out var list)) foreach (var def in list) if (def.At < at) current = def.Value;
                if (current != value) return false;
            }
        }
        return true;
    }
}
