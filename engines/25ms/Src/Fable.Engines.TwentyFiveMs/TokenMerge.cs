using System.Collections.Immutable;
using Fable.Decompiler;
using Fable.Luau.Runtime;

namespace Fable.Engines.TwentyFiveMs;

/// <summary>
/// Recognises steps that differ only in unlock results nobody reads any more. Without this, code after n hidden comparisons would
/// be decoded 2^n times.
/// </summary>
internal sealed class TokenMerge
{
    private sealed class Entry(GuestNode node, string step, ImmutableSortedDictionary<string, int> tokens)
    {
        public readonly GuestNode Node = node; public readonly string Step = step; public readonly ImmutableSortedDictionary<string, int> Tokens = tokens;
        public bool Explored, Trapped; public Entry? Alias;
        public HashSet<string> Reads = [], Writes = [], Live = [];
        public Entry[] Next = [];
    }

    private const int MaxTrapped = 4;

    private readonly Dictionary<GuestNode, Entry> _entries = [];
    private readonly Dictionary<string, List<Entry>> _bySteps = [];

    /// <summary>Registers a node; false when it should wait because the same step was already seen with other tokens.</summary>
    public bool Add(GuestNode node, string step, ImmutableSortedDictionary<string, int> tokens)
    {
        var entry = _entries[node] = new(node, step, tokens);
        if (!_bySteps.TryGetValue(step, out var same)) _bySteps[step] = same = [];
        same.Add(entry);
        return same.Count == 1;
    }

    public void Explored(GuestNode node, HashSet<string> tokenReads, HashSet<string> tokenWrites)
    {
        var entry = _entries[node];
        entry.Explored = true;
        entry.Reads.UnionWith(tokenReads); entry.Writes.UnionWith(tokenWrites);
        var next = new List<Entry>();
        void Read(LuaValue value) { if (value.IsSymbolic) switch (value.AsSymbol) { case XLoc loc: entry.Reads.Add(loc.Name); break; case XSpread { Source: XLoc inner }: entry.Reads.Add(inner.Name); break; } }
        void Visit(Segment segment)
        {
            foreach (var op in segment.Ops)
            {
                foreach (var value in op.Args) Read(value);
                foreach (var value in op.Keys) Read(value);
                if (op.Kind == OpKind.Store) entry.Writes.Add(op.Name);
            }
            switch (segment.End)
            {
                case Goto go: next.Add(_entries[go.Target]); break;
                case Trap: entry.Trapped = true; break;
                case Return ret: foreach (var value in ret.Values) Read(value); break;
                case Throw error: Read(error.Value); break;
                case Branch branch: Read(LuaValue.FromSymbol(branch.Condition.AsSymbol)); Visit(branch.Then); Visit(branch.Else); break;
            }
        }
        Visit(node.Body);
        entry.Next = next.ToArray();
    }

    /// <summary>Decides every waiting node: merged with an equivalent one, or returned to be decoded after all.</summary>
    public List<GuestNode> Settle()
    {
        while (true)
        {
            Liveness();
            var changed = false;
            foreach (var entry in _entries.Values)
            {
                if (entry.Explored || entry.Alias is { } alias && Agree(entry, alias)) continue;
                entry.Alias = _bySteps[entry.Step].FirstOrDefault(other => other.Explored && Agree(entry, other));
                // A step may have trapped just because the unlock result it needs was missing; it does not say which one that is.
                if (entry.Alias is { Trapped: true } && _bySteps[entry.Step].Where(e => e.Explored).ToArray() is { Length: < MaxTrapped } tried && tried.All(e => e.Trapped)) entry.Alias = null;
                changed = true;
                if (entry.Alias is null) return [entry.Node];
            }
            if (!changed) return [];
        }
    }

    private static bool Agree(Entry a, Entry b) => b.Live.All(place => a.Tokens.TryGetValue(place, out var x) == b.Tokens.TryGetValue(place, out var y) && x == y);

    private void Liveness()
    {
        foreach (var entry in _entries.Values) entry.Live = entry.Trapped ? [.. _bySteps[entry.Step].SelectMany(e => e.Reads)] : [.. entry.Reads];
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var entry in _entries.Values.Reverse())
            {
                if (!entry.Explored) { if (entry.Alias is { } alias) entry.Live = alias.Live; else if (_bySteps[entry.Step].FirstOrDefault(e => e.Explored) is { } twin) entry.Live = twin.Live; continue; }
                foreach (var next in entry.Next)
                    foreach (var place in next.Live) if (!entry.Writes.Contains(place) && entry.Live.Add(place)) { changed = true; break; }
            }
        }
    }

    public void Rewrite(GuestFunction function)
    {
        GuestNode Final(GuestNode node) { var entry = _entries[node]; while (entry.Alias is { } next && !entry.Explored) entry = next; return entry.Node; }
        void Visit(Segment segment)
        {
            if (segment.End is Goto go) segment.End = new Goto(Final(go.Target));
            else if (segment.End is Branch branch) { Visit(branch.Then); Visit(branch.Else); }
        }
        function.Nodes.RemoveAll(n => !_entries[n].Explored);
        Visit(function.Entry);
        foreach (var node in function.Nodes) Visit(node.Body);
    }
}
