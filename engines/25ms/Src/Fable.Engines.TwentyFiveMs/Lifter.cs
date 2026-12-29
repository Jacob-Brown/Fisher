using System.Collections.Immutable;
using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;

using Fable.Decompiler;

namespace Fable.Engines.TwentyFiveMs;

/// <summary>The program derives the key of another program instead of being the user's script.</summary>
public sealed class BootstrapException : Exception;

/// <summary>
/// Partially evaluates the interpreter's dispatch loop: its own bookkeeping stays concrete, guest values stay symbolic, and
/// every operation on a guest value is recorded instead of performed. No guest call ever runs.
/// </summary>
public sealed partial class Lifter(LuaMachine machine, Dispatch dispatch) : IGuestHost
{
    private const int MaxPaths = 256;
    private const int MaxNodes = 200_000;
    private const int ProbeArguments = 60;

    /// <summary>Storage that ever holds a guest value: named interpreter variables, and tables known by the variable holding them.</summary>
    private readonly HashSet<string> _guestCells = [], _guestTables = [];
    private readonly HashSet<TableExpr> _notBoxes = [];
    private readonly HashSet<LuaTable> _syntheticBoxes = [];
    private bool _dirty;

    // One activation.
    private Journal _journal = null!;
    private Dictionary<Cell, string> _cells = [];
    private Dictionary<LuaTable, string> _tables = [];
    private ImmutableDictionary<LuaTable, string> _boxes = ImmutableDictionary<LuaTable, string>.Empty;
    /// <summary>Guest storage currently holding an interpreter object (or its absence) instead of a guest value.</summary>
    private ImmutableSortedDictionary<string, int> _tokens = NoTokens;
    private static readonly ImmutableSortedDictionary<string, int> NoTokens = ImmutableSortedDictionary.Create<string, int>(StringComparer.Ordinal);
    private readonly Dictionary<LuaTable, int> _tokenIds = [];
    private readonly List<LuaTable?> _tokenObjects = [null];
    private readonly HashSet<string> _tokenReads = [], _tokenWrites = [];
    private Cell _counter = null!;
    private Frame _frame = null!;
    private GuestFunction _function = null!;

    // One step.
    private List<Op> _ops = [];
    private List<(int At, X Condition, bool Taken)> _decisions = [];
    private bool[] _plan = [];
    private readonly Dictionary<X, bool> _known = [];
    private readonly List<GuestFunction> _created = [];
    /// <summary>This step looked inside an unlocked program; a function it creates is that program's body.</summary>
    private bool _unlockUsed;
    private int _temps, _firstFreshTable;
    private bool _bypassFactory;

    public List<string> Diagnostics { get; } = [];
    public int NodeCount { get; private set; }

    /// <summary>Lifts a program and every function it creates.</summary>
    public GuestFunction Lift(LuaValue closure)
    {
        var root = closure.Object as LuaClosure ?? throw new AnalysisException("LIFT_ROOT", "The VM root is not a function.");
        for (var round = 0; round < 12; round++)
        {
            _dirty = false; NodeCount = 0; Diagnostics.Clear();
            var journal = _journal = Journal.Current = new Journal();
            var start = journal.Snapshot();
            var stack = machine.Stack.ToArray();
            machine.Host = this;
            try
            {
                var main = new GuestFunction("main");
                Explore(main, args => machine.Call(LuaValue.FromFunction(root), args));
                var pending = new Queue<GuestFunction>(main.Children);
                while (!_dirty && pending.TryDequeue(out var next))
                {
                    if (next.Source is not null) continue;
                    ExploreChild(next);
                    foreach (var child in next.Children) pending.Enqueue(child);
                }
                if (!_dirty) { MarkVariables(main); return main; }
            }
            finally
            {
                machine.Host = null;
                journal.Restore(start);
                Journal.Current = null;
                machine.Stack.Clear(); machine.Stack.AddRange(stack);
            }
        }
        throw new AnalysisException("LIFT_STORAGE", "The interpreter's guest storage did not stabilise.");
    }

    private readonly HashSet<string> _variableTables = [];

    /// <summary>Variables live in the table that holds parameters and captured cells, or in registers loaded from it at entry.</summary>
    private void MarkVariables(GuestFunction main)
    {
        var registers = new HashSet<string>();
        foreach (var node in SyntaxTraversal.Descendants(dispatch.Activation.Body, false))
            if (node is AssignStmt { Targets: [NameExpr { Symbol: { } cell }], Values: [IndexExpr { Target: NameExpr { Symbol: { } table } }] } && _variableTables.Contains(table.ToString()) && _guestCells.Contains(cell.ToString())) registers.Add(cell.ToString());
        bool IsVariable(string place) => registers.Contains(place) || place.IndexOf('.') is > 0 and var dot && _variableTables.Contains(place[..dot]);
        void Mark(GuestFunction function) { function.IsVariable = IsVariable; foreach (var child in function.Children) Mark(child); }
        Mark(main);
    }

    private void ExploreChild(GuestFunction function)
    {
        var pending = (PendingFunction)function.Pending!;
        function.Pending = null;
        Restore(pending.Creation);
        Explore(function, args =>
        {
            var captures = new LuaTable();
            for (var i = 0; i < function.Captures.Count; i++)
            {
                if (function.Captures[i].Cell is null) { captures.Set(i + 1, LuaValue.FromSymbol(new XLoc("up." + (i + 1)))); continue; }
                var box = new LuaTable();
                box.Set(1, LuaValue.FromSymbol(new XLoc("up." + (i + 1) + "^")));
                _syntheticBoxes.Add(box);
                captures.Set(i + 1, box);
            }
            var arguments = (LuaValue[])pending.FactoryArguments.Clone();
            arguments[dispatch.CapturesArgument] = captures;
            _bypassFactory = true;
            var closure = machine.Call(LuaValue.FromFunction(_factory!), arguments)[0];
            _captures = captures;
            return machine.Call(closure, args);
        });
    }
    private LuaClosure? _factory;
    private LuaTable? _captures;

    // ---- activation -----------------------------------------------------------------------------------------------

    private void Explore(GuestFunction function, Func<LuaValue[], LuaValue[]> enter)
    {
        _function = function;
        var before = Capture(null);
        // First entry with recognisable arguments shows how many are parameters and whether the rest is kept.
        var probe = Enumerable.Range(1, ProbeArguments).Select(i => LuaValue.FromSymbol(new XParam(i))).ToArray();
        Enter(enter, probe);
        MeasureParameters(function);
        Restore(before);
        var arguments = probe.Take(function.Parameters).ToList();
        if (function.IsVararg) arguments.Add(LuaValue.FromSymbol(new XSpread(new XVarargs(), 0)));
        BeginStep([]);
        Enter(enter, arguments.ToArray(), keepStep: true);
        Name();
        // Unset guest variables are read as their location, never as a constant nil that a loop could later contradict.
        foreach (var (cell, name) in _cells)
            if (_guestCells.Contains(name) && cell.Value.IsNil) cell.Value = LuaValue.FromSymbol(new XLoc(name));
        foreach (var place in Reachable()) _journal.Touched.Add(place);
        Settle();
        function.Entry = new Segment();
        function.Entry.Ops.AddRange(_ops);
        FinishClosures();

        var shape = ShapeCells();
        var nodes = new Dictionary<string, GuestNode>();
        var work = new Stack<GuestNode>();
        var merge = new TokenMerge();
        _loops.Clear();
        GuestNode Target(double? loop)
        {
            var pc = _counter.Value;
            if (!pc.IsNumber) throw new AnalysisException("LIFT_COUNTER", "The program counter is not concrete.");
            var key = loop is { } id ? "for " + LuaNumber.ToLuauString(id) : LuaNumber.ToLuauString(pc.Number);
            foreach (var cell in shape) key += ":" + (cell.Value.IsNumber ? LuaNumber.ToLuauString(cell.Value.Number) : cell.Value.Kind.ToString());
            var step = key;
            foreach (var (place, token) in _tokens) key += $":{place}={token}";
            if (nodes.TryGetValue(key, out var known)) return known;
            if (nodes.Count >= MaxNodes) throw new AnalysisException("LIFT_SIZE", $"{function.Name} has more than {MaxNodes:N0} steps.");
            var node = new GuestNode(nodes.Count, key) { Pending = Capture(_frame), Loop = loop };
            nodes[key] = node; function.Nodes.Add(node); NodeCount++;
            if (merge.Add(node, step, _tokens)) work.Push(node);
            return node;
        }
        function.Entry.End = new Goto(Target(null));
        do
        {
            while (!_dirty && work.TryPop(out var node))
            {
                machine.Budget.Check();
                _tokenReads.Clear(); _tokenWrites.Clear();
                node.Body = Run(node, [], Target);
                node.Pending = null;
                merge.Explored(node, _tokenReads, _tokenWrites);
            }
            if (_dirty) return;
            foreach (var node in merge.Settle()) work.Push(node);
        } while (work.Count > 0);
        merge.Rewrite(function);
        void Collect(Segment segment)
        {
            if (segment.End is Trap) segment.Ops.Clear();
            function.Children.AddRange(segment.Ops.Where(o => o.Function is not null).Select(o => o.Function!));
            if (segment.End is Branch branch) { Collect(branch.Then); Collect(branch.Else); }
        }
        Collect(function.Entry);
        foreach (var node in function.Nodes) Collect(node.Body);
    }

    /// <summary>
    /// Bookkeeping that decides where guest values live (stack height, cached entries): variables that index guest storage or are
    /// handled together with it by a helper function. Other bookkeeping, such as path checksums, never changes the decoded program.
    /// </summary>
    private (int Cells, int Tables, HashSet<string> Names)? _shape;
    private Cell[] ShapeCells()
    {
        // The answer only changes when more variables turn out to hold guest values.
        if (_shape is { } last && last.Cells == _guestCells.Count && last.Tables == _guestTables.Count) return Select(last.Names);
        bool Guest(Symbol? symbol) => symbol is not null && (_guestCells.Contains(symbol.ToString()) || _guestTables.Contains(symbol.ToString()));
        var found = new HashSet<string>();
        foreach (var node in SyntaxTraversal.Descendants(dispatch.Activation))
        {
            if (node is IndexExpr { Target: NameExpr { Symbol: { } table } } index && Guest(table))
                foreach (var name in SyntaxTraversal.Descendants(index.Key, false).OfType<NameExpr>()) if (name.Symbol is not null) found.Add(name.Symbol.ToString());
            if (node is FunctionBody helper && helper != dispatch.Function && helper != dispatch.Activation)
            {
                var names = SyntaxTraversal.Descendants(helper.Body, false).OfType<NameExpr>().Where(n => n.Symbol is not null).Select(n => n.Symbol!).ToArray();
                if (names.Any(Guest)) foreach (var name in names) if (name.Owner != helper) found.Add(name.ToString());
            }
        }
        found.Remove(dispatch.ProgramCounter.ToString());
        _shape = (_guestCells.Count, _guestTables.Count, found);
        return Select(found);
        Cell[] Select(HashSet<string> found) => _cells.Where(p => found.Contains(p.Value) && !_guestCells.Contains(p.Value) && p.Key.Value.IsNumber).OrderBy(p => p.Value, StringComparer.Ordinal).Select(p => p.Key).ToArray();
    }

    private void Enter(Func<LuaValue[], LuaValue[]> enter, LuaValue[] arguments, bool keepStep = false)
    {
        if (!keepStep) BeginStep([]);
        var stack = machine.Stack.Count;
        try { enter(arguments); }
        catch (DispatchReached reached)
        {
            _frame = reached.Frame;
            machine.Stack.RemoveRange(stack, machine.Stack.Count - stack);
            return;
        }
        catch (LuaRuntimeException error) { throw new AnalysisException("LIFT_ENTRY", "The VM refused to start: " + error.Message, null, error); }
        throw new AnalysisException("LIFT_ENTRY", "The VM returned before reaching its dispatcher.");
    }

    /// <summary>Where the probe arguments were stored tells parameters from varargs.</summary>
    private void MeasureParameters(GuestFunction function)
    {
        Name();
        var last = LuaValue.FromSymbol(new XParam(ProbeArguments));
        LuaTable? rest = null;
        var highest = 0;
        var packs = new List<(LuaTable Table, string Name)>();
        void Visit(LuaTable table, string name)
        {
            if (table.Get(1).Equals(LuaValue.FromSymbol(new XParam(1))) && table.Get(ProbeArguments).Equals(last)) { packs.Add((table, name)); return; }
            foreach (var pair in table.Pairs())
                if (pair.Value.IsSymbolic && pair.Value.AsSymbol is XParam p)
                {
                    if (p.Index == ProbeArguments) rest = table; else if (!IsPack(table)) _variableTables.Add(name);
                }
        }
        foreach (var (table, name) in _tables.ToArray()) Visit(table, name);
        if (rest is not null)
        {
            var at = 0;
            foreach (var pair in rest.Pairs()) if (pair.Value.Equals(last)) at = (int)pair.Key.Number;
            function.Parameters = ProbeArguments - at;
            function.IsVararg = true;
            return;
        }
        foreach (var (table, _) in _tables)
        {
            if (IsPack(table) || packs.Any(p => p.Table == table)) continue;
            foreach (var pair in table.Pairs())
            {
                var value = pair.Value.IsTable && IsBox(pair.Value.AsTable) ? pair.Value.AsTable.Get(1) : pair.Value;
                if (value.IsSymbolic && value.AsSymbol is XParam p) highest = Math.Max(highest, p.Index);
            }
        }
        foreach (var cell in _cells.Keys)
            if (cell.Value.IsSymbolic && cell.Value.AsSymbol is XParam p) highest = Math.Max(highest, p.Index);
        function.Parameters = highest;
        // A function without parameters keeps its varargs in a table equal to the argument pack; a counted copy tells them apart.
        function.IsVararg = highest == 0 && packs.Count > 0;
    }

    /// <summary>Names every variable and table the dispatcher can reach, by the interpreter symbol that holds it.</summary>
    private void Name()
    {
        _cells = []; _tables = [];
        _boxes = ImmutableDictionary<LuaTable, string>.Empty;
        _tokens = NoTokens;
        _counter = null!;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<LuaClosure>();
        void AddCell(Symbol symbol, Cell cell)
        {
            if (!_cells.TryAdd(cell, symbol.ToString())) return;
            if (symbol == dispatch.ProgramCounter) _counter = cell;
            if (dispatch.PackKey is NameExpr { Symbol: { } count } && symbol == count) _packKey = cell.Value;
            if (symbol.Owner is null || !dispatch.Contains(symbol.Owner)) { if (!(cell.Value.IsTable && ReferenceEquals(cell.Value.AsTable, _captures))) { _cells.Remove(cell); return; } }
            if (cell.Value.IsTable) _tables.TryAdd(cell.Value.AsTable, ReferenceEquals(cell.Value.AsTable, _captures) ? "up" : symbol.ToString());
            else if (cell.Value.Object is LuaClosure inner && dispatch.Contains(inner.Proto.Body) && seen.Add(inner)) queue.Enqueue(inner);
        }
        queue.Enqueue(_frame.Closure);
        foreach (var (symbol, slot) in _frame.Closure.Proto.LocalSlots) if (slot < 0 && _frame.Cells[~slot] is { } own) AddCell(symbol, own);
        while (queue.TryDequeue(out var closure))
            for (var i = 0; i < closure.Upvalues.Length; i++) AddCell(closure.Proto.Body.Captures[i], closure.Upvalues[i]);
        if (_counter is null) throw new AnalysisException("LIFT_COUNTER", "The program counter is not reachable from the dispatcher.");
    }

    private IEnumerable<(object, LuaValue)> Reachable()
    {
        foreach (var cell in _cells.Keys) yield return (cell, LuaValue.Nil);
        foreach (var table in _tables.Keys)
            foreach (var pair in table.Pairs().ToArray()) yield return (table, pair.Key);
    }

    // ---- state ----------------------------------------------------------------------------------------------------

    private MachineState Capture(Frame? frame) =>
        new(_journal.Snapshot(), frame, frame is null ? [] : (LuaValue[])frame.Slots.Clone(), frame is null ? [] : (Cell[])frame.Cells.Clone(), _boxes, _tokens);

    private void Restore(MachineState state)
    {
        _journal.Restore(state.Heap);
        _boxes = state.Boxes;
        _tokens = state.Tokens;
        if (state.Frame is not { } frame) return;
        state.Slots.CopyTo(frame.Slots, 0);
        state.Cells.CopyTo(frame.Cells, 0);
        frame.Returned = null;
    }

    private void BeginStep(bool[] plan)
    {
        _journal.BeginStep();
        _ops = []; _decisions = []; _plan = plan; _known.Clear(); _created.Clear(); _temps = 0;
        _firstFreshTable = new LuaTable().Id; _unlockUsed = false;
    }

    // ---- one step -------------------------------------------------------------------------------------------------

    private Segment Run(GuestNode node, bool[] plan, Func<double?, GuestNode> target)
    {
        var paths = 0;
        Segment Path(bool[] prefix, int firstOp)
        {
            if (++paths > MaxPaths) throw new AnalysisException("LIFT_PATHS", $"One VM step at {node.Key} has more than {MaxPaths} paths.");
            Restore((MachineState)node.Pending!);
            BeginStep(prefix);
            End end;
            try { end = Step(node.Loop, target); }
            catch (LuaRuntimeException error)
            {
                Diagnostics.Add($"{_function.Name}@{node.Key}: this code could not be decoded and is missing from the output.");
                end = new Trap(error.Message);
            }
            catch (AnalysisException error) when (error.Code is "SYMBOLIC" or "ENV_DEPENDENCY" or "ENV_CAPABILITY" or "ENV_DEBUG_STACK")
            {
                Diagnostics.Add($"{_function.Name}@{node.Key}: {error.Message}");
                end = new Trap("unresolved: " + error.Message);
            }
            var ops = _ops; var decisions = _decisions;
            // Rebuild this path's chain; each open decision forks into a second run.
            Segment Chain(int index, int from)
            {
                var segment = new Segment();
                var until = index < decisions.Count ? decisions[index].At : ops.Count;
                segment.Ops.AddRange(ops.Skip(from).Take(until - from));
                if (index == decisions.Count) { segment.End = end; return segment; }
                var (_, condition, taken) = decisions[index];
                var then = Chain(index + 1, until);
                var other = Path([.. decisions.Take(index).Select(d => d.Taken), !taken], until);
                if (Same(then, other)) { segment.Ops.AddRange(then.Ops); segment.End = then.End; }
                else segment.End = new Branch(LuaValue.FromSymbol(condition), taken ? then : other, taken ? other : then);
                return segment;
            }
            return Chain(prefix.Length, firstOp);
        }
        try { return Path(plan, 0); }
        catch (AnalysisException error) when (error.Code == "LIFT_PATHS")
        {
            Diagnostics.Add($"{_function.Name}@{node.Key}: {error.Message}");
            _created.Clear();
            return new Segment { End = new Trap("unresolved: " + error.Message) };
        }
    }

    private static bool Same(Segment a, Segment b)
    {
        if (a.Ops.Count != b.Ops.Count) return false;
        for (var i = 0; i < a.Ops.Count; i++) if (a.Ops[i].Describe() != b.Ops[i].Describe()) return false;
        return (a.End, b.End) switch
        {
            (Goto x, Goto y) => x.Target == y.Target,
            (Return x, Return y) => x.Values.SequenceEqual(y.Values),
            (Throw x, Throw y) => x.Value.Equals(y.Value),
            (Trap, Trap) => true,
            (Branch x, Branch y) => x.Condition.Equals(y.Condition) && Same(x.Then, y.Then) && Same(x.Else, y.Else),
            _ => false,
        };
    }

    /// <summary>
    /// Some builds leave <c>for ... in</c> to Luau: the handler returns <c>{tag, {f, s, c}, loop, body, bind, leave, values, count}</c>
    /// and a runner around the dispatcher does the iterating, calling <c>bind</c> with each round's values and <c>leave</c> when there
    /// are no more. A round ends with <c>{tag, loop}</c>. Both are found by their form.
    /// </summary>
    private readonly Dictionary<double, (LuaValue Bind, LuaValue Leave)> _loops = [];

    private bool IsLoopStart(LuaValue[] values, out LuaTable request)
    {
        request = null!;
        if (values is not [{ IsTable: true } only] || only.AsTable is not { Symbol: null } t || !Fresh(t) || t.Length() != 8) return false;
        bool Helper(int i, out LuaClosure? closure) => (closure = t.Get(i).Object as LuaClosure) is not null && dispatch.Contains(closure.Proto.Body) && closure.Proto.Body != dispatch.Activation;
        request = t;
        return t.Get(1).IsTable && t.Get(2) is { IsTable: true } triple && triple.AsTable is { Symbol: null } && t.Get(3).IsNumber && t.Get(4).IsNumber
            && Helper(5, out var bind) && bind!.Proto.Body.Parameters.Count > 0 && Helper(6, out var leave) && leave!.Proto.Body.Parameters.Count == 0 && Helper(7, out _);
    }

    /// <summary>The end of a round is also written down in the interpreter's own table of running loops; a <c>break</c> is not.</summary>
    private bool IsLoopMarker(LuaValue[] values, out double loop, out bool again)
    {
        (loop, again) = (0, false);
        if (values is not [{ IsTable: true } only] || only.AsTable is not { Symbol: null } t || !Fresh(t) || t.Length() != 2 || t.Get(2) is not { IsNumber: true } id || !_loops.ContainsKey(id.Number)) return false;
        if (t.Get(1) is not { IsTable: true } tag || tag.AsTable is not { Symbol: null } marker || Fresh(marker) || marker.Pairs().Any()) return false;
        loop = id.Number;
        again = _journal.Touched.Any(p => p.Item1 is LuaTable running && !Fresh(running) && p.Item2.Equals(id) && running.Get(id).Equals(LuaValue.True));
        return true;
    }

    private static string LoopPlace(double loop, int i) => $"for{LuaNumber.ToLuauString(loop)}#{i}";

    /// <summary>One round of such a loop, written out as the call it stands for.</summary>
    private void Iterate(double loop)
    {
        var (bind, leave) = _loops[loop];
        LuaValue Held(int i) => LuaValue.FromSymbol(new XLoc(LoopPlace(loop, i)));
        var spread = new XSpread(Emit(OpKind.Call, [Held(1), Held(2), Held(3)]).AsSymbol, 0);
        var round = Enumerable.Range(0, ((LuaClosure)bind.Object!).Proto.Body.Parameters.Count).Select(i => Element(spread, i)).ToArray();
        if (Decide(Emit(OpKind.Binary, [round[0], LuaValue.Nil], binary: BinaryOp.Eq).AsSymbol)) { machine.Call(leave, []); return; }
        _ops.Add(new Op(-1, OpKind.Store, [round[0]]) { Name = LoopPlace(loop, 3) });
        machine.Call(bind, round);
    }

    /// <summary>The runner calls the dispatching function anew each time, which also loads the code page of the new position.</summary>
    private void Reenter()
    {
        try { machine.Call(LuaValue.FromFunction(_frame.Closure), []); }
        catch (DispatchReached reached) { _frame = reached.Frame; return; }
        throw new AnalysisException("LIFT_LOOP", "The interpreter did not resume after a loop.");
    }

    private End Step(double? loop, Func<double?, GuestNode> target)
    {
        var stack = machine.Stack.Count;
        machine.Stack.Add(_frame);
        try
        {
            var (condition, body) = dispatch.Loops[dispatch.Loop];
            Flow flow;
            if (loop is { } running) { Iterate(running); Reenter(); return Next(); }
            try
            {
                if (dispatch.Loop is WhileStmt && !machine.Truthy(condition(_frame))) flow = Continue(Flow.Normal);
                else
                {
                    flow = body(_frame);
                    if (flow == Flow.Break) flow = Continue(Flow.Normal);
                    else if (flow != Flow.Return)
                    {
                        if (dispatch.Loop is RepeatStmt && machine.Truthy(condition(_frame))) flow = Continue(Flow.Normal);
                        else return Next();
                    }
                }
            }
            catch (DispatchReached reached) when (reached.Frame == _frame)
            {
                return Next();
            }
            End Next(double? header = null)
            {
                Settle();
                var next = target(header);
                FinishClosures();
                return new Goto(next);
            }
            var values = flow == Flow.Return ? _frame.Returned ?? [] : [];
            if (values.Length > 0 && values[0].IsTable && values[0].AsTable is { Symbol: null } sentinel && sentinel.Id < _firstFreshTable)
                return values.Length > 1 && !(values[1].IsTable && values[1].AsTable == sentinel) ? new Throw(Escape(values[1])) : new Trap("integrity check");
            if (IsLoopStart(values, out var request))
            {
                var id = request.Get(3).Number;
                _loops[id] = (request.Get(5), request.Get(6));
                for (var i = 1; i <= 3; i++) _ops.Add(new Op(-1, OpKind.Store, [Escape(request.Get(2).AsTable.Get(i))]) { Name = LoopPlace(id, i) });
                return Next(id);
            }
            if (IsLoopMarker(values, out var ended, out var again)) { if (again) return Next(ended); Reenter(); return Next(); }
            var result = values.Select((v, i) => i == values.Length - 1 ? Escape(v, open: true) : Escape(v)).ToArray();
            FinishClosures();
            return new Return(result);
        }
        finally { machine.Stack.RemoveRange(stack, machine.Stack.Count - stack); }
    }

    /// <summary>Runs from the end of the dispatch loop through its enclosing statements until the loop starts again or the function ends.</summary>
    private Flow Continue(Flow flow)
    {
        foreach (var (block, child, owner) in dispatch.Levels)
        {
            if (flow == Flow.Normal)
            {
                var (statements, run) = dispatch.Blocks[block];
                flow = run(_frame, Array.IndexOf(statements, child) + 1);
            }
            if (flow == Flow.Return) return flow;
            if (owner is WhileStmt or RepeatStmt)
            {
                var (condition, body) = dispatch.Loops[owner];
                while (true)
                {
                    if (flow == Flow.Break) break;
                    if (owner is RepeatStmt ? machine.Truthy(condition(_frame)) : !machine.Truthy(condition(_frame))) break;
                    flow = body(_frame);
                    if (flow == Flow.Return) return flow;
                }
                flow = Flow.Normal;
            }
            else if (owner is not (null or IfStmt or DoStmt)) throw new AnalysisException("LIFT_LOOP", $"The dispatcher is nested in an unsupported {owner.GetType().Name}.");
        }
        return flow;
    }

    // ---- turning the machine state into guest storage -------------------------------------------------------------

    private bool IsBox(LuaTable table) => _syntheticBoxes.Contains(table) || table.Site is { } site && dispatch.BoxSites.Contains(site) && !_notBoxes.Contains(site);

    /// <summary>A value list the interpreter keeps with its length: <c>{[count] = select("#", ...), ...}</c> or a copy with the same count key.</summary>
    private bool IsPack(LuaTable table)
    {
        if (table.Site is { Fields: [.., { Kind: TableFieldKind.Positional, Value: VarargExpr }] })
            return true;
        return !_packKey.IsNil && table.Get(_packKey).IsNumber;
    }
    private LuaValue _packKey = dispatch.PackKey is StringExpr text ? text.Value : LuaValue.Nil;

    /// <summary>Replaces every guest value written this step by a reference to its location, recording the writes.</summary>
    private void Settle()
    {
        var stores = new List<Op>();
        LuaValue Place(string name, LuaValue value)
        {
            var here = LuaValue.FromSymbol(new XLoc(name));
            if (value.Equals(here)) return here;
            stores.Add(new Op(-1, OpKind.Store, [Escape(value)]) { Name = name });
            return here;
        }

        foreach (var (target, key) in _journal.Touched.ToArray())
        {
            if (target is Cell cell)
            {
                if (!_cells.TryGetValue(cell, out var name)) continue;
                var value = cell.Value;
                if (value.IsTable && value.AsTable is { Symbol: null } table && !_guestCells.Contains(name) && !IsPack(table) && !_tokenIds.ContainsKey(table)) { _tables.TryAdd(table, name); continue; }
                if (!_guestCells.Contains(name)) { if (value.IsSymbolic || value.IsTable && (value.AsTable.Symbol is not null || _tokenIds.ContainsKey(value.AsTable))) { _guestCells.Add(name); _dirty = true; } continue; }
                cell.Value = Hold(name, value, stores, Place);
            }
            else
            {
                var table = (LuaTable)target;
                if (!key.IsNumber) continue;
                var value = table.Get(key);
                if (_boxes.ContainsKey(table)) continue;
                // The caller's extra arguments never change, so they need no location; they stay an open tuple.
                if (value.IsSymbolic && value.AsSymbol is XSpread { Source: XVarargs }) continue;
                if (!_tables.TryGetValue(table, out var name)) continue;
                if (!_guestTables.Contains(name))
                {
                    if (value.IsSymbolic || value.IsTable && (value.AsTable.Symbol is not null || IsBox(value.AsTable) || _tokenIds.ContainsKey(value.AsTable))) { _guestTables.Add(name); _dirty = true; }
                    continue;
                }
                if (value.IsNil) continue;
                if (value.IsSymbolic && value.AsSymbol is XNil) value = LuaValue.Nil;
                var place = name + "." + LuaNumber.ToLuauString(key.Number);
                // A cell replaced by a new one-element table is a new cell: the variable is fresh in every loop iteration.
                if (value.IsTable && value.AsTable is { Symbol: null, Site: { Fields: [{ Kind: TableFieldKind.Positional }] } renewed } && !dispatch.BoxSites.Contains(renewed) && !_notBoxes.Contains(renewed) && _boxes.ContainsValue(place + "^"))
                {
                    dispatch.BoxSites.Add(renewed); _dirty = true;
                }
                if (value.IsTable && IsBox(value.AsTable))
                {
                    var inner = value.AsTable;
                    var label = place + "^";
                    if (_boxes.TryGetValue(inner, out var old)) { if (old == label) continue; _boxes = _boxes.SetItem(inner, label); continue; }
                    _variableTables.Add(name);
                    _boxes = _boxes.Add(inner, label);
                    var content = inner.Get(1);
                    if (!_syntheticBoxes.Contains(inner)) stores.Add(new Op(-1, OpKind.NewCell, []) { Name = label });
                    inner.Set(1, TokenOf(content) >= 0 ? Hold(label, content, stores, Place) : Place(label, content));
                    continue;
                }
                table.Set(key, Hold(place, value, stores, Place));
            }
        }
        _ops.AddRange(stores);
    }

    /// <summary>A pack keeps its concrete shape; only its elements become locations.</summary>
    /// <summary>The concrete interpreter object behind a token; other values are returned as they are.</summary>
    private LuaValue Resolve(in LuaValue value)
    {
        if (!value.IsSymbolic || value.AsSymbol is not XToken token) return value;
        if (token.Place.Length > 0) _tokenReads.Add(token.Place);
        if (_tokenObjects[token.Id] is not { } table) return LuaValue.Nil;
        _unlockUsed = true;
        return table;
    }

    private int TokenOf(in LuaValue value) => value.IsSymbolic && value.AsSymbol is XToken held ? held.Id : value.IsTable && _tokenIds.TryGetValue(value.AsTable, out var id) ? id : -1;

    private LuaValue Hold(string name, LuaValue value, List<Op> stores, Func<string, LuaValue, LuaValue> place)
    {
        var token = TokenOf(value);
        if (token >= 0)
        {
            if (value.IsSymbolic) Resolve(value); // copying counts as a read of where it came from
            _tokenWrites.Add(name);
            _tokens = _tokens.SetItem(name, token);
            return LuaValue.FromSymbol(new XToken(name, token));
        }
        _tokens = _tokens.Remove(name);
        if (!value.IsTable || value.AsTable is not { Symbol: null } pack || !IsPack(pack)) return place(name, value);
        foreach (var pair in pack.Pairs().ToArray())
        {
            if (!pair.Key.IsNumber) continue;
            var label = $"{name}#{LuaNumber.ToLuauString(pair.Key.Number)}";
            if (pair.Value.IsSymbolic && pair.Value.AsSymbol is XSpread spread)
            {
                if (spread.Source is XLoc loc && loc.Name == label) continue;
                stores.Add(new Op(-1, OpKind.Store, [pair.Value]) { Name = label });
                pack.Set(pair.Key, LuaValue.FromSymbol(new XSpread(new XLoc(label), 0)));
            }
            else pack.Set(pair.Key, place(label, pair.Value));
        }
        return value;
    }

    private void FinishClosures()
    {
        if (_created.Count == 0) return;
        var state = Capture(null);
        foreach (var function in _created)
        {
            var pending = (PendingFunction)function.Pending!;
            pending.Creation = state;
            var captures = pending.FactoryArguments[dispatch.CapturesArgument].AsTable;
            var count = captures.Length();
            for (var i = 1; i <= count; i++)
            {
                var value = captures.Get(i);
                if (value.IsTable && value.AsTable.Symbol is null)
                {
                    var box = value.AsTable;
                    if (_boxes.TryGetValue(box, out var cell)) { function.Captures.Add(new(cell, default)); continue; }
                    if (box.Site is { } site && !dispatch.BoxSites.Contains(site)) { dispatch.BoxSites.Add(site); _dirty = true; }
                    else throw new AnalysisException("LIFT_CAPTURE", "A captured variable has no known storage.");
                    function.Captures.Add(new("?", default));
                }
                else function.Captures.Add(new(null, Escape(value)));
            }
        }
        _created.Clear();
    }

    /// <summary>Gives a value a guest-level meaning: constants stay, interpreter objects become operations.</summary>
    private LuaValue Escape(LuaValue value, bool open = false)
    {
        switch (value.Kind)
        {
            case ValueKind.Symbolic when value.AsSymbol is XToken: { var real = Resolve(value); return real.IsNil ? real : Escape(real); }
            case ValueKind.Symbolic: return value.AsSymbol is XNil ? LuaValue.Nil : value.AsSymbol is XSpread spread && !open ? Element(spread, 0) : value;
            case ValueKind.Nil or ValueKind.Boolean or ValueKind.Number or ValueKind.String: Remember(value); return value;
            case ValueKind.Table:
            {
                var table = value.AsTable;
                if (table.Symbol is not null) return LuaValue.FromSymbol(table.Symbol);
                if (table.IsGlobalEnvironment) return Emit(OpKind.Native, [], "_G");
                if (table.LibraryName is { } library) return Emit(OpKind.Global, [], library);
                if (IsBox(table) && table.Site is { } site) { _notBoxes.Add(site); _dirty = true; }
                var id = new XTemp(_temps++);
                table.Symbol = id;
                var pairs = table.Pairs().ToArray();
                var positional = 0;
                while (positional < pairs.Length && pairs[positional].Key.IsNumber && pairs[positional].Key.Number == positional + 1) positional++;
                var keys = pairs.Select((p, i) => i < positional ? LuaValue.Nil : Escape(p.Key)).ToArray();
                var values = pairs.Select((p, i) => Escape(p.Value, open: i == positional - 1)).ToArray();
                _ops.Add(new Op(id.Id, OpKind.Table, values) { Keys = keys });
                return LuaValue.FromSymbol(id);
            }
            case ValueKind.Function when value.Object is LuaBuiltin builtin:
            {
                var path = (builtin.ProvenancePath ?? builtin.Name).Split('.');
                var at = Emit(OpKind.Global, [], path[0]);
                foreach (var part in path.Skip(1)) at = Emit(OpKind.Index, [at, LuaValue.FromString(part)]);
                return at;
            }
            case ValueKind.Function when value.Object is LuaClosure wrapper && Forwarded(wrapper) is { } inner: return Escape(inner);
            case ValueKind.Function when value.Object is LuaClosure native && TryNative(native, out var kept): return kept;
            default: return Emit(OpKind.Native, [], value.TypeName + (value.Object is LuaClosure c ? "@" + c.Proto.Line : ""));
        }
    }

    /// <summary>The guest function an interpreter wrapper passes all its arguments to, if it is only a call guard.</summary>
    private static LuaValue? Forwarded(LuaClosure wrapper)
    {
        var body = wrapper.Proto.Body;
        foreach (var call in SyntaxTraversal.Descendants(body.Body, false).OfType<CallExpr>())
            if (call is { Function: NameExpr { Symbol: { } symbol }, Arguments: [VarargExpr] } && body.Captures.IndexOf(symbol) is >= 0 and var index
                && wrapper.Upvalues[index].Value is var target && (target.IsSymbolic || target.Object is LuaClosure or LuaBuiltin)) return target;
        return null;
    }

    /// <summary><c>unpack(list, i, count)</c> with i past the known part of an open list still yields the rest of the tuple.</summary>
    private bool TryUnpackTail(LuaClosure helper, LuaValue[] args, out LuaValue[] result)
    {
        result = [];
        if (args is not [{ IsTable: true } list, { IsNumber: true } first, { IsNumber: true } last] || first.Number <= last.Number || last.Number < 1 || !IsPack(list.AsTable)) return false;
        if (list.AsTable.Get(last) is not { IsSymbolic: true } open || open.AsSymbol is not XSpread spread) return false;
        if (!_unpackers.TryGetValue(helper.Proto.Body, out var known))
        {
            var sample = new LuaTable(); for (var i = 1; i <= 3; i++) sample.Set(i, i * 11);
            _unpackers[helper.Proto.Body] = true; // answered below; also stops the probe from recursing
            known = machine.Call(LuaValue.FromFunction(helper), [sample, 2, 3]) is [{ IsNumber: true, Number: 22 }, { IsNumber: true, Number: 33 }];
            _unpackers[helper.Proto.Body] = known;
        }
        if (!known) return false;
        result = [LuaValue.FromSymbol(new XSpread(spread.Source, spread.Skip + (int)(first.Number - last.Number)))];
        return true;
    }
    private readonly Dictionary<FunctionBody, bool> _unpackers = [];

    // ---- guest operations -----------------------------------------------------------------------------------------

    private LuaValue Emit(OpKind kind, LuaValue[] args, string name = "", int skip = 0, BinaryOp binary = default, UnaryOp unary = default, GuestFunction? function = null)
    {
        var id = _temps++;
        _ops.Add(new Op(id, kind, args) { Name = name, Skip = skip, Binary = binary, Unary = unary, Function = function });
        return LuaValue.FromSymbol(new XTemp(id));
    }

    private bool Fresh(LuaTable table) => table.Id > _firstFreshTable;

    public bool IsGuestFrame(Frame frame) => dispatch.Contains(frame.Closure.Proto.Body);
    /// <summary>Lift the program that derives the key instead of reporting it.</summary>
    public bool InspectBootstrap { get; init; }
    public void EnterRootHandler() { if (!InspectBootstrap) throw new BootstrapException(); throw new LuaRuntimeException(LuaValue.FromString("starts the next program")); }
    public LuaValue Global(in LuaValue key) => key.IsString ? Emit(OpKind.Global, [], key.AsString.ToLatin1()) : Emit(OpKind.Index, [Emit(OpKind.Native, [], "_G"), Escape(key)]);

    public LuaValue Element(XSpread spread, int index)
    {
        if (spread.Source is XLoc or XTemp or XVarargs) return Emit(OpKind.Element, [LuaValue.FromSymbol(new XSpread(spread.Source, 0))], skip: spread.Skip + index);
        throw new AnalysisException("LIFT_TUPLE", "Unknown open tuple.");
    }

    public LuaValue Pick(LuaValue[] args, int index)
    {
        if (args.Length == 0) return LuaValue.Nil;
        if (index < args.Length) return args[index].IsSymbolic && args[index].AsSymbol is XSpread first ? Element(first, 0) : args[index];
        return args[^1].IsSymbolic && args[^1].AsSymbol is XSpread spread ? Element(spread, index - args.Length + 1) : LuaValue.Nil;
    }

    public LuaValue[] Rest(LuaValue[] args, int skip)
    {
        if (args.Length > skip) return args[skip..];
        return args.Length > 0 && args[^1].IsSymbolic && args[^1].AsSymbol is XSpread spread ? [LuaValue.FromSymbol(new XSpread(spread.Source, spread.Skip + skip - args.Length + 1))] : [];
    }

    public bool Decide(X condition)
    {
        if (condition is XToken) return !Resolve(LuaValue.FromSymbol(condition)).IsNil;
        if (condition is XSpread spread) condition = Element(spread, 0).AsSymbol;
        if (condition is XTemp temp && _ops.FindLast(o => o.Id == temp.Id && o.Kind != OpKind.Store) is { } op)
        {
            if (op.Kind == OpKind.Unary && op.Unary == UnaryOp.Not) return op.Args[0].IsSymbolic ? !Decide(op.Args[0].AsSymbol) : !machine.Truthy(op.Args[0]);
            if (op.Kind is OpKind.Table or OpKind.Closure) return true;
        }
        if (_known.TryGetValue(condition, out var known)) return known;
        var index = _decisions.Count;
        var taken = index < _plan.Length ? _plan[index] : true;
        _decisions.Add((_ops.Count, condition, taken));
        return _known[condition] = taken;
    }

    public LuaValue Unary(UnaryOp op, in LuaValue value) => value.IsSymbolic && value.AsSymbol is XToken && op == UnaryOp.Not ? LuaValue.FromBool(Resolve(value).IsNil) : Emit(OpKind.Unary, [Escape(value)], unary: op);

    public LuaValue Binary(BinaryOp op, in LuaValue left, in LuaValue right)
    {
        if (op is BinaryOp.Eq or BinaryOp.Ne && (left.IsSymbolic && left.AsSymbol is XToken || right.IsSymbolic && right.AsSymbol is XToken))
        {
            var (a, b) = (Resolve(left), Resolve(right));
            return a.IsSymbolic || b.IsSymbolic ? Binary(op, a, b) : LuaValue.FromBool(a.Equals(b) == (op == BinaryOp.Eq));
        }
        if (op is BinaryOp.Eq or BinaryOp.Ne)
        {
            // Interpreter-private objects never equal a guest value.
            var other = left.IsSymbolic ? right : left;
            if (other.Kind is ValueKind.Function or ValueKind.Buffer or ValueKind.Thread || other.IsTable && other.AsTable.Symbol is null && !Fresh(other.AsTable)) return LuaValue.FromBool(op == BinaryOp.Ne);
        }
        return Emit(OpKind.Binary, [Escape(left), Escape(right)], binary: op);
    }

    public bool TryIndex(in LuaValue target, in LuaValue key, out LuaValue result)
    {
        result = default;
        if (target.IsSymbolic && target.AsSymbol is XToken || key.IsSymbolic && key.AsSymbol is XToken) { result = machine.Index(Resolve(target), Resolve(key)); return true; }
        if (target.IsSymbolic) { result = Emit(OpKind.Index, [Escape(target), Escape(key)]); return true; }
        if (!target.IsTable) { if (!key.IsSymbolic) return false; result = Emit(OpKind.Index, [Escape(target), Escape(key)]); return true; }
        var table = target.AsTable;
        if (table.Symbol is not null) { result = Emit(OpKind.Index, [LuaValue.FromSymbol(table.Symbol), Escape(key)]); return true; }
        if (key.IsSymbolic) { result = table.Get(key); return true; }
        if (key.IsNumber && key.Number == 1 && _boxes.TryGetValue(table, out var box)) { result = _tokens.TryGetValue(box, out var token) ? LuaValue.FromSymbol(new XToken(box, token)) : Emit(OpKind.Load, [], box); return true; }
        // Reading past an open tuple held in a pack selects one of its values.
        var length = table.Length();
        // A list that is used again keeps old values past its count; they are not part of it.
        if (!_packKey.IsNil && table.Get(_packKey) is { IsNumber: true } counted && counted.Number < length) length = (int)counted.Number;
        while (length > 0 && table.Get(length) is { IsSymbolic: true } cleared && cleared.AsSymbol is XNil) length--;
        if (length > 0 && key.IsNumber && key.Number > length && table.Get(length) is { Kind: ValueKind.Symbolic } last && last.AsSymbol is XSpread spread)
        {
            result = Element(spread, (int)key.Number - length);
            return true;
        }
        if (key.IsNumber && _tables.TryGetValue(table, out var name) && _guestTables.Contains(name) && table.Get(key) is var held && (held.IsNil || held.IsSymbolic && held.AsSymbol is XNil))
        {
            if (!held.IsNil) { result = default; return true; }
            result = LuaValue.FromSymbol(new XLoc(name + "." + LuaNumber.ToLuauString(key.Number)));
            return true;
        }
        return false;
    }

    public bool TrySetIndex(in LuaValue target, in LuaValue key, in LuaValue value)
    {
        LuaValue symbol;
        if (target.IsSymbolic && target.AsSymbol is XToken || key.IsSymbolic && key.AsSymbol is XToken) { machine.SetIndex(Resolve(target), Resolve(key), value); return true; }
        if (target.IsSymbolic) symbol = Escape(target);
        else if (target.IsTable && target.AsTable.Symbol is { } known) symbol = LuaValue.FromSymbol(known);
        else if (key.IsSymbolic && target.IsTable && Fresh(target.AsTable)) symbol = Escape(target);
        else if (target.IsTable && target.AsTable.IsGlobalEnvironment && key.IsString) { _ops.Add(new Op(-1, OpKind.SetGlobal, [Escape(value)]) { Name = key.AsString.ToLatin1() }); return true; }
        else if (key.IsSymbolic && target.IsTable) return true; // interpreter registry keyed by a guest function: it only steers bookkeeping
        else
        {
            if (!target.IsTable || !key.IsNumber) return false;
            if (key.Number == 1 && _boxes.TryGetValue(target.AsTable, out var box))
            {
                if (TokenOf(value) >= 0) { Hold(box, value, _ops, (_, v) => v); return true; }
                _tokens = _tokens.Remove(box);
                _ops.Add(new Op(-1, OpKind.Store, [Escape(value)]) { Name = box });
                return true;
            }
            if (value.IsNil && _tables.TryGetValue(target.AsTable, out var name) && _guestTables.Contains(name)) { target.AsTable.Set(key, LuaValue.FromSymbol(new XNil())); return true; }
            return false;
        }
        _ops.Add(new Op(-1, OpKind.SetIndex, [symbol, Escape(key), Escape(value, open: true)]));
        return true;
    }

    /// <summary>Library functions the interpreter uses on its own structures; they move guest values without inspecting them.</summary>
    private static readonly HashSet<string> Transparent = ["select", "rawset", "rawget", "setmetatable", "unpack", "table.unpack", "table.pack", "table.create", "table.insert", "table.move", "table.clone", "next", "pcall", "xpcall", "error"];

    public bool TryCall(in LuaValue function, LuaValue[] args, out LuaValue[] result)
    {
        result = [];
        if (function.Object is LuaBuiltin && args.Any(a => a.IsSymbolic && a.AsSymbol is XToken)) { result = machine.Call(function, args.Select(a => Resolve(a)).ToArray()); return true; }
        if (function.IsSymbolic || function.IsTable && function.AsTable.Symbol is not null)
        {
            var values = new LuaValue[args.Length + 1];
            values[0] = Escape(function);
            for (var i = 0; i < args.Length; i++) values[i + 1] = Escape(args[i], open: i == args.Length - 1);
            var id = Emit(OpKind.Call, values).AsSymbol;
            result = [LuaValue.FromSymbol(new XSpread(id, 0))];
            return true;
        }
        if (function.Object is LuaClosure unpack && TryUnpackTail(unpack, args, out result)) return true;
        if (function.Object is LuaClosure helper && TryUnlock(helper, args, out result)) return true;
        if (function.Object is LuaClosure closure && closure.Proto.Body == dispatch.Factory)
        {
            _factory = closure;
            if (_bypassFactory) { _bypassFactory = false; return false; }
            var child = new GuestFunction($"{_function.Name}.{_counter.Value}.{_temps}") { Parent = _function, Pending = new PendingFunction(args), IsMovedBlock = _unlockUsed };
            _created.Add(child);
            result = [Emit(OpKind.Closure, [], function: child)];
            return true;
        }
        if (function.Object is LuaBuiltin builtin && args.Any(a => a.IsSymbolic) && (!Transparent.Contains(builtin.ProvenancePath ?? builtin.Name) || (args[0].IsSymbolic || args[0].IsTable && args[0].AsTable.Symbol is not null) && builtin.Name is not ("select" or "pcall" or "xpcall" or "error")))
        {
            var values = new LuaValue[args.Length + 1];
            values[0] = Escape(function);
            for (var i = 0; i < args.Length; i++) values[i + 1] = Escape(args[i], open: i == args.Length - 1);
            result = [LuaValue.FromSymbol(new XSpread(Emit(OpKind.Call, values).AsSymbol, 0))];
            return true;
        }
        return false;
    }
}
