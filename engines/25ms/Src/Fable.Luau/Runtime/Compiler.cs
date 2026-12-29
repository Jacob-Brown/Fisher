using Fable.Luau.Syntax;

namespace Fable.Luau.Runtime;

public delegate LuaValue Eval(Frame frame);
public delegate LuaValue[] EvalMany(Frame frame);
public delegate Flow Exec(Frame frame);
public delegate Flow BlockRunner(Frame frame, int first);
internal delegate bool Test(Frame frame);

public enum Flow : byte { Normal, Break, Continue, Return }

/// <summary>A compiled function prototype: slot layout and executable body.</summary>
public sealed class Proto
{
    internal Proto(FunctionBody body, SourceLayer layer)
    {
        Body = body;
        Layer = layer;
        Line = body.Id == 0 ? 0 : layer.Line(body.Span.Start);
    }

    public FunctionBody Body { get; }
    public SourceLayer Layer { get; }
    public int Line { get; }
    public int SlotCount { get; internal set; }
    public int CellCount { get; internal set; }
    /// <summary>Slot of each parameter; a negative value <c>~i</c> is cell <c>i</c> (captured parameter).</summary>
    public int[] ParameterSlots { get; internal set; } = [];
    public IReadOnlyDictionary<Symbol, int> LocalSlots { get; internal set; } = new Dictionary<Symbol, int>();
    internal Exec Run = _ => Flow.Normal;
    /// <summary>A faster equivalent of this function; it returns null for arguments it does not cover.</summary>
    public Func<LuaValue[], LuaValue[]?>? Native { get; set; }

    public void Execute(Frame frame) => Run(frame);
}

/// <summary>Compiles syntax trees into closures over <see cref="Frame"/>s. Captured locals live in fresh cells per declaration.</summary>
internal sealed class Compiler(SourceLayer layer, WorkBudget budget)
{
    private readonly Dictionary<FunctionBody, Proto> _protos = [];

    private sealed class FunctionScope(FunctionBody body, Proto proto)
    {
        public FunctionBody Body { get; } = body;
        public Proto Proto { get; } = proto;
        public Dictionary<Symbol, int> Slots { get; } = [];
        public Dictionary<Symbol, int> Upvalues { get; } = [];
    }

    private FunctionScope _scope = null!;

    public Proto CompileMain() => CompileFunction(layer.Chunk.Main);

    internal Proto CompileFunction(FunctionBody body)
    {
        budget.Tick();
        if (_protos.TryGetValue(body, out var existing)) return existing;
        var proto = new Proto(body, layer);
        _protos[body] = proto;
        var saved = _scope;
        _scope = new FunctionScope(body, proto);
        for (var i = 0; i < body.Captures.Count; i++) _scope.Upvalues[body.Captures[i]] = i;
        proto.ParameterSlots = body.Parameters.Select(Allocate).ToArray();
        proto.Run = CompileBlock(body.Body);
        proto.LocalSlots = _scope.Slots;
        _scope = saved;
        return proto;
    }

    private int Allocate(Symbol symbol)
    {
        if (_scope.Slots.TryGetValue(symbol, out var existing)) return existing;
        var slot = symbol.Captured ? ~_scope.Proto.CellCount++ : _scope.Proto.SlotCount++;
        _scope.Slots[symbol] = slot;
        return slot;
    }

    // ---- statements ----------------------------------------------------------------------------------------------

    private Exec CompileBlock(Block block)
    {
        var statements = block.Statements.Where(s => s is not (TypeStmt or CommentStmt)).ToArray();
        var execs = statements.Select(CompileStatement).ToArray();
        var lines = statements.Select(s => layer.Line(s.Span.Start)).ToArray();
        if (layer.Dispatch?.OnPath(block) == true) layer.Dispatch.Blocks[block] = (statements, From);
        if (execs.Length == 0) return _ => Flow.Normal;
        if (execs.Length == 1)
        {
            var only = execs[0]; var line = lines[0];
            return frame => { frame.Machine.Budget.Tick(); frame.CurrentLine = line; return only(frame); };
        }
        return frame => From(frame, 0);

        Flow From(Frame frame, int first)
        {
            var budget = frame.Machine.Budget;
            for (var i = first; i < execs.Length; i++)
            {
                budget.Tick();
                frame.CurrentLine = lines[i];
                var flow = execs[i](frame);
                if (flow != Flow.Normal) return flow;
            }
            return Flow.Normal;
        }
    }

    /// <summary>Where a variable lives: a frame slot, a frame cell, or a cell of the enclosing closure.</summary>
    private enum Home { Slot, Cell, Upvalue }

    private (Home Home, int Index) Locate(Symbol symbol)
    {
        if (_scope.Upvalues.TryGetValue(symbol, out var upvalue)) return (Home.Upvalue, upvalue);
        var slot = Allocate(symbol);
        return slot < 0 ? (Home.Cell, ~slot) : (Home.Slot, slot);
    }

    private Eval Read(Symbol symbol)
    {
        var (home, index) = Locate(symbol);
        return home switch { Home.Upvalue => f => f.Closure.Upvalues[index].Value, Home.Cell => f => f.Cells[index].Value, _ => f => f.Slots[index] };
    }

    /// <summary>A new variable: captured ones get a fresh cell each time their declaration runs.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void Declare(Frame f, int slot, in LuaValue value)
    {
        if (slot >= 0) f.Slots[slot] = value; else f.Cells[~slot] = new Cell(value);
    }

    private static void Assign(Frame f, Home home, int index, in LuaValue value)
    {
        if (home == Home.Slot) f.Slots[index] = value;
        else (home == Home.Cell ? f.Cells[index] : f.Closure.Upvalues[index]).Value = value;
    }

    private static bool IsMany(Expr expression) => expression is CallExpr or MethodCallExpr or VarargExpr;

    private static LuaTable? Plain(Frame f, in LuaValue value) => f.Machine.Host is null && value.Object is LuaTable { Metatable: null } table && value.Kind == ValueKind.Table ? table : null;

    private static void Put(Frame f, in LuaValue target, in LuaValue key, in LuaValue value)
    {
        if (key.Kind is not (ValueKind.Unresolved or ValueKind.Symbolic) && Plain(f, target) is { } table) table.Set(key, value);
        else f.Machine.SetIndex(target, key, value);
    }

    private Exec CompileAssignment(AssignStmt assign)
    {
        if (assign.Targets.Count == 1 && assign.Values.Count == 1)
        {
            var value = CompileExpr(assign.Values[0]); var many = IsMany(assign.Values[0]);
            switch (assign.Targets[0])
            {
                case NameExpr { Symbol: { } symbol }:
                    var (home, index) = Locate(symbol);
                    return home switch
                    {
                        Home.Slot => f => { f.Slots[index] = Scalar(f, value(f)); return Flow.Normal; },
                        Home.Cell => f => { f.Cells[index].Value = Scalar(f, value(f)); return Flow.Normal; },
                        _ => f => { f.Closure.Upvalues[index].Value = Scalar(f, value(f)); return Flow.Normal; },
                    };
                case NameExpr name:
                    var global = LuaValue.FromString(name.Name);
                    // A call that is the whole right side keeps its open tuple, as a table store does.
                    if (many) break;
                    return f => { f.Machine.SetIndex(f.Closure.Environment, global, value(f)); return Flow.Normal; };
                case IndexExpr field when !many:
                    var target = CompileExpr(field.Target); var key = CompileExpr(field.Key);
                    return f => { var t = target(f); var k = key(f); Put(f, t, k, value(f)); return Flow.Normal; };
            }
        }
        var targets = assign.Targets.Select(t => t switch
        {
            NameExpr { Symbol: { } symbol } => (Place: ((Home Home, int Index)?)Locate(symbol), Target: (Eval?)null, Key: (Eval?)null),
            NameExpr name when LuaValue.FromString(name.Name) is var key => (null, f => f.Closure.Environment, _ => key),
            IndexExpr index => (null, CompileExpr(index.Target), CompileExpr(index.Key)),
            _ => throw new AnalysisException("LUA_TARGET", "Invalid assignment target.", t.Span.Start),
        }).ToArray();
        var values = CompileList(assign.Values);
        var names = targets.All(t => t.Target is null);
        return f =>
        {
            // Lua evaluates the places first, then the values, then stores.
            var places = names ? null : new (LuaValue Target, LuaValue Key)[targets.Length];
            if (places is not null) for (var i = 0; i < places.Length; i++) if (targets[i].Target is { } target) { places[i].Target = target(f); places[i].Key = targets[i].Key!(f); }
            var result = values(f);
            for (var i = 0; i < targets.Length; i++)
            {
                var value = At(f, result, i);
                if (targets[i].Place is { } place) Assign(f, place.Home, place.Index, Scalar(f, value));
                else f.Machine.SetIndex(places![i].Target, places[i].Key, value);
            }
            return Flow.Normal;
        };
    }

    private Exec CompileLocal(LocalStmt local)
    {
        // The values see the names' previous meaning, so they are compiled first.
        if (local.Values.Count == 0 || local.Values.Count <= local.Names.Count && !IsMany(local.Values[^1]))
        {
            var single = local.Values.Select(CompileExpr).ToArray();
            var places = local.Names.Select(Allocate).ToArray();
            if (single.Length == 1 && places.Length == 1)
            {
                var value = single[0]; var place = places[0];
                return place >= 0 ? f => { f.Slots[place] = Scalar(f, value(f)); return Flow.Normal; } : f => { f.Cells[~place] = new Cell(Scalar(f, value(f))); return Flow.Normal; };
            }
            return f =>
            {
                for (var i = 0; i < places.Length; i++) Declare(f, places[i], i < single.Length ? Scalar(f, single[i](f)) : LuaValue.Nil);
                return Flow.Normal;
            };
        }
        var values = CompileList(local.Values);
        var slots = local.Names.Select(Allocate).ToArray();
        return f =>
        {
            var result = values(f);
            for (var i = 0; i < slots.Length; i++) Declare(f, slots[i], Scalar(f, At(f, result, i)));
            return Flow.Normal;
        };
    }

    private Exec CompileStatement(Stmt statement)
    {
        budget.Tick();
        switch (statement)
        {
            case LocalStmt local: return CompileLocal(local);
            case AssignStmt assign: return CompileAssignment(assign);
            case CompoundAssignStmt compound:
            {
                var value = CompileExpr(compound.Value);
                switch (compound.Target)
                {
                    case IndexExpr index:
                    {
                        var target = CompileExpr(index.Target); var key = CompileExpr(index.Key);
                        return f =>
                        {
                            var t = target(f);
                            var k = key(f);
                            var old = f.Machine.Index(t, k);
                            f.Machine.SetIndex(t, k, Binary(f.Machine, compound.Op, old, value(f)));
                            return Flow.Normal;
                        };
                    }
                    case NameExpr { Symbol: { } symbol }:
                    {
                        var read = Read(symbol); var (home, index) = Locate(symbol);
                        return f => { var old = read(f); Assign(f, home, index, Scalar(f, Binary(f.Machine, compound.Op, old, value(f)))); return Flow.Normal; };
                    }
                    case NameExpr name:
                    {
                        var read = CompileExpr(name); var key = LuaValue.FromString(name.Name);
                        return f => { var old = read(f); f.Machine.SetIndex(f.Closure.Environment, key, Binary(f.Machine, compound.Op, old, value(f))); return Flow.Normal; };
                    }
                    default: throw new AnalysisException("LUA_TARGET", "Invalid assignment target.", compound.Target.Span.Start);
                }
            }
            case CallStmt call:
            {
                var eval = CompileExpr(call.Call);
                return f => { eval(f); return Flow.Normal; };
            }
            case DoStmt block: return CompileBlock(block.Body);
            case ReturnStmt ret:
            {
                var values = CompileList(ret.Values);
                return f => { f.Returned = values(f); return Flow.Return; };
            }
            case BreakStmt: return _ => Flow.Break;
            case ContinueStmt: return _ => Flow.Continue;
            case IfStmt conditional:
            {
                var clauses = conditional.Clauses.Select(c => (Condition: CompileTest(c.Condition), Body: CompileBlock(c.Body), Marker: layer.Dispatch?.RootClauses.Contains(c.Body) == true)).ToArray();
                var otherwise = conditional.Else is null ? null : CompileBlock(conditional.Else);
                if (otherwise is { } rest && layer.Dispatch?.RootClauses.Contains(conditional.Else!) == true)
                    otherwise = f => { f.Machine.Host?.EnterRootHandler(); return rest(f); };
                if (clauses is [{ Marker: false } only])
                {
                    var (condition, body, _) = only;
                    return otherwise is null ? f => condition(f) ? body(f) : Flow.Normal : f => condition(f) ? body(f) : otherwise(f);
                }
                return f =>
                {
                    foreach (var clause in clauses) if (clause.Condition(f))
                    {
                        if (clause.Marker && f.Machine.Host is { } host) host.EnterRootHandler();
                        return clause.Body(f);
                    }
                    return otherwise is null ? Flow.Normal : otherwise(f);
                };
            }
            case WhileStmt loop:
            {
                var condition = CompileTest(loop.Condition);
                var body = CompileBlock(loop.Body);
                if (layer.Dispatch?.OnPath(loop) == true) layer.Dispatch.Loops[loop] = (CompileExpr(loop.Condition), body);
                var line = layer.Line(loop.Span.Start);
                var target = ReferenceEquals(layer.Dispatch?.Loop, loop);
                return f =>
                {
                    if (target && f.Machine.Host is not null) throw new DispatchReached(f);
                    for (; condition(f); f.CurrentLine = line)
                    {
                        f.Machine.Budget.Tick();
                        var flow = body(f);
                        if (flow == Flow.Return) return flow;
                        if (flow == Flow.Break) break;
                    }
                    return Flow.Normal;
                };
            }
            case RepeatStmt loop:
            {
                var body = CompileBlock(loop.Body);
                var condition = CompileTest(loop.Condition);
                if (layer.Dispatch?.OnPath(loop) == true) layer.Dispatch.Loops[loop] = (CompileExpr(loop.Condition), body);
                var line = layer.Line(loop.Span.Start);
                var target = ReferenceEquals(layer.Dispatch?.Loop, loop);
                return f =>
                {
                    if (target && f.Machine.Host is not null) throw new DispatchReached(f);
                    do
                    {
                        f.Machine.Budget.Tick();
                        var flow = body(f);
                        if (flow == Flow.Return) return flow;
                        if (flow == Flow.Break) break;
                        f.CurrentLine = line;
                    } while (!condition(f));
                    return Flow.Normal;
                };
            }
            case NumericForStmt loop:
            {
                var start = CompileExpr(loop.Start);
                var limit = CompileExpr(loop.Limit);
                var step = loop.Step is null ? _ => LuaValue.FromNumber(1) : CompileExpr(loop.Step);
                var slot = Allocate(loop.Variable);
                var body = CompileBlock(loop.Body);
                return f =>
                {
                    var first = RequireNumber(f, start(f), "initial value");
                    var last = RequireNumber(f, limit(f), "limit");
                    var increment = RequireNumber(f, step(f), "step");
                    for (var n = first; increment > 0 ? n <= last : n >= last; n += increment)
                    {
                        f.Machine.Budget.Tick();
                        Declare(f, slot, n);
                        var flow = body(f);
                        if (flow == Flow.Return) return flow;
                        if (flow == Flow.Break) break;
                    }
                    return Flow.Normal;
                };
            }
            case GenericForStmt loop:
            {
                var values = CompileList(loop.Values);
                var slots = loop.Variables.Select(Allocate).ToArray();
                var body = CompileBlock(loop.Body);
                var line = layer.Line(loop.Span.Start);
                return f =>
                {
                    var iterator = values(f);
                    var function = At(iterator, 0);
                    var state = At(iterator, 1);
                    var control = At(iterator, 2);
                    LuaTable? table = null;
                    var iter = f.Machine.GetMetamethod(function, "__iter");
                    if (!iter.IsNil)
                    {
                        iterator = f.Machine.Call(iter, [function]);
                        function = At(iterator, 0); state = At(iterator, 1); control = At(iterator, 2);
                    }
                    else if (function.IsTable) table = function.AsTable;
                    for (; ; f.CurrentLine = line)
                    {
                        f.Machine.Budget.Tick();
                        if (table is not null)
                        {
                            if (!table.Next(control, out control, out var value)) break;
                            for (var i = 0; i < slots.Length; i++) Declare(f, slots[i], i == 0 ? control : i == 1 ? value : LuaValue.Nil);
                        }
                        else
                        {
                            var result = f.Machine.Call(function, [state, control]);
                            control = At(result, 0);
                            if (control.IsNil) break;
                            for (var i = 0; i < slots.Length; i++) Declare(f, slots[i], At(result, i));
                        }
                        var flow = body(f);
                        if (flow == Flow.Return) return flow;
                        if (flow == Flow.Break) break;
                    }
                    return Flow.Normal;
                };
            }
            case LocalFunctionStmt function:
            {
                var slot = Allocate(function.Name);
                var value = CompileClosure(function.Body);
                if (slot >= 0) return f => { f.Slots[slot] = value(f); return Flow.Normal; };
                return f => { f.Cells[~slot] = new Cell(LuaValue.Nil); f.Cells[~slot].Value = value(f); return Flow.Normal; };
            }
            case FunctionStmt function: return CompileAssignment(new AssignStmt([function.Target], [new FunctionExpr(function.Body)]));
            default: throw new AnalysisException("LUA_STATEMENT", $"Unsupported statement {statement.GetType().Name}.", statement.Span.Start);
        }
    }

    private static double RequireNumber(Frame f, LuaValue value, string role) => LuaMachine.ToNumber(value, out var number)
        ? number : throw f.Machine.Error($"'for' {role} must be a number");

    private Eval CompileClosure(FunctionBody body)
    {
        var proto = CompileFunction(body);
        var captures = body.Captures.Select(symbol =>
        {
            var (home, index) = Locate(symbol);
            return home == Home.Slot ? throw new AnalysisException("LUA_BINDING", $"Unmarked capture {symbol}.") : home == Home.Cell ? ~index : index;
        }).ToArray();
        return f =>
        {
            var cells = captures.Length == 0 ? [] : new Cell[captures.Length];
            for (var i = 0; i < cells.Length; i++) cells[i] = captures[i] < 0 ? f.Cells[~captures[i]] : f.Closure.Upvalues[captures[i]];
            return LuaValue.FromFunction(new LuaClosure(proto, cells, f.Closure.Environment));
        };
    }

    private EvalMany CompileList(List<Expr> expressions)
    {
        if (expressions.Count == 0) return _ => [];
        if (!IsMany(expressions[^1]))
        {
            var all = expressions.Select(CompileExpr).ToArray();
            if (all is [var a]) return f => [a(f)];
            if (all is [var b, var c]) return f => [b(f), c(f)];
            return f =>
            {
                var result = new LuaValue[all.Length];
                for (var i = 0; i < all.Length; i++) result[i] = all[i](f);
                return result;
            };
        }
        var prefix = expressions.Take(expressions.Count - 1).Select(CompileExpr).ToArray();
        var tail = CompileMany(expressions[^1]);
        if (prefix.Length == 0) return tail;
        return f =>
        {
            var head = new LuaValue[prefix.Length];
            for (var i = 0; i < prefix.Length; i++) head[i] = prefix[i](f);
            var rest = tail(f);
            if (rest.Length == 0) return head;
            var result = new LuaValue[head.Length + rest.Length];
            // These lists are short; a loop beats a block copy.
            for (var i = 0; i < head.Length; i++) result[i] = head[i];
            if (rest.Length > 16) rest.CopyTo(result, head.Length); else for (var i = 0; i < rest.Length; i++) result[head.Length + i] = rest[i];
            return result;
        };
    }

    private EvalMany CompileMany(Expr expression)
    {
        switch (expression)
        {
            case VarargExpr: return f => f.Varargs;
            case CallExpr call:
            {
                var function = CompileExpr(call.Function);
                var arguments = CompileList(call.Arguments);
                if (layer.Dispatch?.IsRoot(call) == true)
                    return f =>
                    {
                        var callee = function(f);
                        var values = arguments(f);
                        f.Machine.RootCall?.Invoke(callee, values);
                        return f.Machine.Call(callee, values);
                    };
                return f => { var callee = function(f); return f.Machine.Call(callee, arguments(f)); };
            }
            case MethodCallExpr call:
            {
                var target = CompileExpr(call.Target);
                var arguments = CompileList(call.Arguments);
                var key = LuaValue.FromString(call.Method);
                return f =>
                {
                    var receiver = target(f);
                    var method = f.Machine.Index(receiver, key);
                    var args = arguments(f);
                    var forwarded = new LuaValue[args.Length + 1];
                    forwarded[0] = receiver;
                    args.CopyTo(forwarded, 1);
                    return f.Machine.Call(method, forwarded);
                };
            }
            default:
                var single = CompileExpr(expression);
                return f => [single(f)];
        }
    }

    private Eval CompileExpr(Expr expression)
    {
        budget.Tick();
        switch (expression)
        {
            case NilExpr or BoolExpr or NumberExpr or StringExpr: { var constant = Constant(expression)!.Value; return _ => constant; }
            case NameExpr { Symbol: { } symbol }: return Read(symbol);
            case NameExpr name:
            {
                var key = LuaValue.FromString(name.Name);
                return f =>
                {
                    var value = f.Machine.Index(f.Closure.Environment, key);
                    if (value.IsNil && f.Machine.ResolveGlobal is { } resolver) return resolver(key.AsString);
                    if (value.IsNil) f.Machine.MissingGlobal?.Invoke(key.AsString);
                    return value;
                };
            }
            case VarargExpr: return f => Scalar(f, At(f.Varargs, 0));
            case ParenExpr paren: { var inner = CompileExpr(paren.Inner); return f => Scalar(f, inner(f)); }
            case CastExpr cast: return CompileExpr(cast.Inner);
            case FunctionExpr function: return CompileClosure(function.Body);
            case CallExpr or MethodCallExpr:
            {
                var values = CompileMany(expression);
                return f => Scalar(f, At(values(f), 0));
            }
            case IndexExpr index:
            {
                var target = CompileExpr(index.Target);
                var key = CompileExpr(index.Key);
                return f =>
                {
                    var value = target(f); var k = key(f);
                    if (value.Object is LuaTable table && f.Machine.Host is null && k.Kind is not (ValueKind.Unresolved or ValueKind.Symbolic) && table.Get(k) is { IsNil: false } found) return found;
                    return f.Machine.IndexFrom(f, value, k);
                };
            }
            case UnaryExpr unary:
            {
                var operand = CompileExpr(unary.Operand);
                return unary.Op switch
                {
                    UnaryOp.Not => f => f.Machine.Not(operand(f)),
                    UnaryOp.Neg => f => f.Machine.Negate(operand(f)),
                    UnaryOp.Len => f => f.Machine.Length(operand(f)),
                    _ => throw new ArgumentOutOfRangeException(nameof(expression)),
                };
            }
            case BinaryExpr binary:
            {
                var left = CompileExpr(binary.Left);
                var right = CompileExpr(binary.Right);
                if (binary.Op == BinaryOp.And) return f => { var a = left(f); return True(f, a) ? right(f) : a; };
                if (binary.Op == BinaryOp.Or) return f => { var a = left(f); return True(f, a) ? a : right(f); };
                var op = binary.Op;
                if (op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Mod or BinaryOp.FloorDiv && binary.Right is NumberExpr { Value: var n })
                    return op switch
                    {
                        BinaryOp.Add => f => { var a = left(f); return a.Kind == ValueKind.Number ? LuaValue.FromNumber(a.Number + n) : Binary(f.Machine, op, a, n); },
                        BinaryOp.Sub => f => { var a = left(f); return a.Kind == ValueKind.Number ? LuaValue.FromNumber(a.Number - n) : Binary(f.Machine, op, a, n); },
                        BinaryOp.Mul => f => { var a = left(f); return a.Kind == ValueKind.Number ? LuaValue.FromNumber(a.Number * n) : Binary(f.Machine, op, a, n); },
                        BinaryOp.Div => f => { var a = left(f); return a.Kind == ValueKind.Number ? LuaValue.FromNumber(a.Number / n) : Binary(f.Machine, op, a, n); },
                        BinaryOp.Mod => f => { var a = left(f); return a.Kind == ValueKind.Number ? LuaValue.FromNumber(LuaMachine.Modulo(a.Number, n)) : Binary(f.Machine, op, a, n); },
                        _ => f => { var a = left(f); return Binary(f.Machine, op, a, n); },
                    };
                return op switch
                {
                    BinaryOp.Add => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? LuaValue.FromNumber(a.Number + b.Number) : Binary(f.Machine, op, a, b); },
                    BinaryOp.Sub => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? LuaValue.FromNumber(a.Number - b.Number) : Binary(f.Machine, op, a, b); },
                    BinaryOp.Mul => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? LuaValue.FromNumber(a.Number * b.Number) : Binary(f.Machine, op, a, b); },
                    BinaryOp.Mod => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? LuaValue.FromNumber(LuaMachine.Modulo(a.Number, b.Number)) : Binary(f.Machine, op, a, b); },
                    _ => f => { var a = left(f); return Binary(f.Machine, op, a, right(f)); },
                };
            }
            case IfExpr conditional:
            {
                var clauses = conditional.Clauses.Select(c => (Condition: CompileTest(c.Condition), Value: CompileExpr(c.Value))).ToArray();
                var otherwise = CompileExpr(conditional.Else);
                return f =>
                {
                    foreach (var clause in clauses) if (clause.Condition(f)) return clause.Value(f);
                    return otherwise(f);
                };
            }
            case InterpolatedStringExpr text:
            {
                var parts = text.Parts.Select(CompileExpr).ToArray();
                return f =>
                {
                    var result = text.Segments[0];
                    for (var i = 0; i < parts.Length; i++)
                    {
                        var part = f.Machine.ToLuaString(parts[i](f));
                        f.Machine.Budget.Allocate((long)result.Length + part.Length + text.Segments[i + 1].Length);
                        result = LuaString.Concat(LuaString.Concat(result, part), text.Segments[i + 1]);
                    }
                    return result;
                };
            }
            case TableExpr table:
            {
                var fields = table.Fields.Select((field, i) => (
                    Key: field.Key is null ? null : CompileExpr(field.Key),
                    Value: CompileExpr(field.Value),
                    Many: i == table.Fields.Count - 1 && field.Kind == TableFieldKind.Positional ? CompileMany(field.Value) : null)).ToArray();
                return f =>
                {
                    var result = new LuaTable { Site = table };
                    var next = 1;
                    foreach (var field in fields)
                    {
                        if (field.Key is not null)
                        {
                            var key = field.Key(f);
                            result.Set(key, field.Value(f));
                        }
                        else if (field.Many is not null)
                            foreach (var value in field.Many(f)) result.Set(next++, value);
                        else result.Set(next++, field.Value(f));
                    }
                    return result;
                };
            }
            default: throw new AnalysisException("LUA_EXPRESSION", $"Unsupported expression {expression.GetType().Name}.", expression.Span.Start);
        }
    }

    private static LuaValue? Constant(Expr expression) => expression switch
    {
        NilExpr => LuaValue.Nil, BoolExpr e => LuaValue.FromBool(e.Value), NumberExpr e => LuaValue.FromNumber(e.Value), StringExpr e => LuaValue.FromString(e.Value), _ => (LuaValue?)null,
    };

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool True(Frame f, in LuaValue value) => value.Kind switch
    {
        ValueKind.Boolean => value.Number != 0, ValueKind.Nil => false, ValueKind.Symbolic or ValueKind.Unresolved => f.Machine.Truthy(value), _ => true,
    };

    /// <summary>A condition, without building the boolean value it stands for.</summary>
    private Test CompileTest(Expr expression)
    {
        switch (expression)
        {
            case BinaryExpr { Op: BinaryOp.And } e: { var a = CompileTest(e.Left); var b = CompileTest(e.Right); return f => a(f) && b(f); }
            case BinaryExpr { Op: BinaryOp.Or } e: { var a = CompileTest(e.Left); var b = CompileTest(e.Right); return f => a(f) || b(f); }
            case BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge } e:
            {
                var left = CompileExpr(e.Left); var op = e.Op;
                bool Slow(Frame f, in LuaValue a, in LuaValue b) => True(f, Binary(f.Machine, op, a, b));
                if (e.Right is NumberExpr { Value: var n })
                    return op switch
                    {
                        BinaryOp.Eq => f => { var a = left(f); return a.Kind == ValueKind.Number ? a.Number == n : Slow(f, a, n); },
                        BinaryOp.Ne => f => { var a = left(f); return a.Kind == ValueKind.Number ? a.Number != n : Slow(f, a, n); },
                        BinaryOp.Lt => f => { var a = left(f); return a.Kind == ValueKind.Number ? a.Number < n : Slow(f, a, n); },
                        BinaryOp.Le => f => { var a = left(f); return a.Kind == ValueKind.Number ? a.Number <= n : Slow(f, a, n); },
                        BinaryOp.Gt => f => { var a = left(f); return a.Kind == ValueKind.Number ? a.Number > n : Slow(f, a, n); },
                        _ => f => { var a = left(f); return a.Kind == ValueKind.Number ? a.Number >= n : Slow(f, a, n); },
                    };
                var right = CompileExpr(e.Right);
                return op switch
                {
                    BinaryOp.Eq => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? a.Number == b.Number : Slow(f, a, b); },
                    BinaryOp.Ne => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? a.Number != b.Number : Slow(f, a, b); },
                    BinaryOp.Lt => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? a.Number < b.Number : Slow(f, a, b); },
                    BinaryOp.Le => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? a.Number <= b.Number : Slow(f, a, b); },
                    BinaryOp.Gt => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? a.Number > b.Number : Slow(f, a, b); },
                    _ => f => { var a = left(f); var b = right(f); return a.Kind == ValueKind.Number && b.Kind == ValueKind.Number ? a.Number >= b.Number : Slow(f, a, b); },
                };
            }
            default: { var value = CompileExpr(expression); return f => { var v = value(f); return True(f, v); }; }
        }
    }

    /// <summary>Element <paramref name="index"/> of a value list whose last item may be an open guest tuple.</summary>
    internal static LuaValue At(Frame f, LuaValue[] values, int index) =>
        values.Length > 0 && index >= values.Length && values[^1] is { Kind: ValueKind.Symbolic } last && last.AsSymbol is XSpread spread
            ? f.Machine.Host!.Element(spread, index - values.Length + 1) : At(values, index);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static LuaValue Scalar(Frame f, in LuaValue value) =>
        value.Kind == ValueKind.Symbolic && value.AsSymbol is XSpread spread ? f.Machine.Host!.Element(spread, 0) : value;

    internal static LuaValue At(LuaValue[] values, int index) => index < values.Length ? values[index] : LuaValue.Nil;

    private static LuaValue Binary(LuaMachine machine, BinaryOp op, LuaValue a, LuaValue b) =>
        a.Kind == ValueKind.Symbolic || b.Kind == ValueKind.Symbolic ? machine.Host!.Binary(op, a, b) : op switch
    {
        BinaryOp.Eq => LuaValue.FromBool(machine.ValuesEqual(a, b)),
        BinaryOp.Ne => LuaValue.FromBool(!machine.ValuesEqual(a, b)),
        BinaryOp.Lt => LuaValue.FromBool(machine.LessThan(a, b)),
        BinaryOp.Le => LuaValue.FromBool(machine.LessEqual(a, b)),
        BinaryOp.Gt => LuaValue.FromBool(machine.LessThan(b, a)),
        BinaryOp.Ge => LuaValue.FromBool(machine.LessEqual(b, a)),
        BinaryOp.Concat => machine.Concat(a, b),
        _ => machine.Arithmetic(op, a, b),
    };
}
