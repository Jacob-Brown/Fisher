using Fable.Luau.Syntax;

namespace Fable.Luau.Runtime;

public delegate LuaValue[] BuiltinBody(LuaMachine machine, LuaValue[] args);

public sealed class LuaBuiltin(string name, BuiltinBody body) : LuaFunction
{
    public override string Name { get; } = name;
    public string? ProvenancePath { get; init; }
    public BuiltinBody Body { get; } = body;
    public override string ToString() => "builtin " + Name;
}

public sealed class LuaClosure(Proto proto, Cell[] upvalues, LuaTable environment) : LuaFunction
{
    public Proto Proto { get; } = proto;
    public Cell[] Upvalues { get; } = upvalues;
    public LuaTable Environment { get; set; } = environment;
    public override string Name => Proto.Body.Name ?? "";
    public override string ToString() => $"closure {Proto.Body.Name ?? "anonymous"}@{Proto.Line}";
}

public sealed class LuaSourceFunction(LuaString source) : LuaFunction
{
    public LuaString Source { get; } = source;
    public Chunk? ParsedChunk { get; init; }
    public LuaTable? Environment { get; set; }
    public string ChunkName { get; init; } = "=captured-source";
    public override string Name => "captured-source";
}

public sealed record DynamicSourceCall(LuaString Source, LuaValue[] Arguments);

/// <summary>A source layer the machine executes: its parsed chunk, chunk name and line table.</summary>
public sealed class SourceLayer
{
    private readonly int[] _lineStarts;

    public SourceLayer(Chunk chunk, string chunkName)
    {
        Chunk = chunk;
        ChunkName = chunkName;
        var starts = new List<int> { 0 };
        for (var i = 0; i < chunk.Source.Length; i++)
            if (chunk.Source[i] == '\n') starts.Add(i + 1);
        _lineStarts = starts.ToArray();
    }

    public Chunk Chunk { get; }
    public string ChunkName { get; }
    public Action<LuaMachine, LuaClosure>? EntryGuard { get; init; }
    public LoopCapture? Dispatch { get; init; }

    public int Line(int offset)
    {
        if (offset < 0) return 0;
        var index = Array.BinarySearch(_lineStarts, offset);
        return index >= 0 ? index + 1 : ~index;
    }
}

/// <summary>Raised by an evaluation boundary to stop the machine with the value that crossed it.</summary>
public sealed class BoundaryException(string boundary, object payload) : Exception($"Evaluation reached the {boundary} boundary.")
{
    public string Boundary { get; } = boundary;
    public object Payload { get; } = payload;
}

/// <summary>
/// Bounded Lua/Luau evaluator for loader computations. It has no file, network or process capabilities; every library is
/// modelled in C#. Work is charged to a shared <see cref="WorkBudget"/>.
/// </summary>
public sealed partial class LuaMachine : IDisposable
{
    public const int MaxCallDepth = 4000;

    public LuaMachine(WorkBudget budget)
    {
        Budget = budget;
        Globals = new LuaTable { IsGlobalEnvironment = true };
    }

    public WorkBudget Budget { get; }
    public LuaTable Globals { get; set; }
    public LuaTable? StringMetatable { get; set; }
    public int CallDepth { get; private set; }
    public List<Frame> Stack { get; internal set; } = new(256);
    internal void RestoreDepth(int depth) => CallDepth = depth;
    internal LuaThread? RunningThread;
    internal int YieldBarriers;
    internal readonly List<LuaThread> Threads = [];
    public void Dispose() => CoroutineScheduler.CloseAll(this);

    /// <summary>Called when a global is read that the environment does not contain. Returning normally yields nil.</summary>
    public Action<LuaString>? MissingGlobal { get; set; }
    /// <summary>The last environment name a script looked up and did not find; explains a following "index nil" error.</summary>
    public string? LastMissingGlobal { get; private set; }
    public Func<LuaString, LuaValue>? ResolveGlobal { get; set; }
    /// <summary>Present while the dispatcher is lifted: receives every operation on a guest value.</summary>
    public IGuestHost? Host { get; set; }
    /// <summary>Called before a VM root activation (<c>factory(program, {})(...)</c>) starts.</summary>
    public Action<LuaValue, LuaValue[]>? RootCall { get; set; }
    public Action<LuaValue, LuaValue[]>? BeforeCall { get; set; }
    public TimeProvider? Clock { get; set; }
    /// <summary>Host members of vectors beyond their components.</summary>
    public Func<System.Numerics.Vector3, string, LuaValue?>? VectorMember { get; set; }
    public Action<string, LuaValue>? EnvironmentRead { get; set; }
    public bool CaptureLoadedCalls { get; set; }
    public Func<LuaString, LuaValue[]>? DynamicSourceCompiler { get; set; }
    public LuaTable? BuiltinEnvironment { get; private set; }
    public Action<LuaRuntimeException>? ErrorObserved { get; set; }

    public LuaValue[] Call(in LuaValue function, LuaValue[] args)
    {
        if (Host is null) { if (BeforeCall is null && function.Object is LuaClosure direct) return Invoke(direct, args); }
        else if (Host.TryCall(function, args, out var symbolic)) return symbolic;
        function.RequireResolved("Call");
        BeforeCall?.Invoke(function, args);
        if (function.Kind == ValueKind.Function)
        {
            var callee = function.Object;
            if (callee is LuaSourceFunction source) throw new BoundaryException("dynamic-source-call", new DynamicSourceCall(source.Source, args));
            if (callee is LuaClosure closure) return Invoke(closure, args);
            if (callee is LuaBuiltin builtin)
            {
                Budget.Tick();
                if (++CallDepth > MaxCallDepth) { CallDepth--; throw StackOverflow(); }
                try { return builtin.Body(this, args); }
                finally { CallDepth--; }
            }
        }
        var handler = GetMetamethod(function, "__call");
        if (handler.IsNil) throw Error($"attempt to call a {function.TypeName} value");
        var forwarded = new LuaValue[args.Length + 1];
        forwarded[0] = function;
        args.CopyTo(forwarded, 1);
        return Call(handler, forwarded);
    }

    private static LuaRuntimeException StackOverflow() => new(LuaValue.FromString("stack overflow")) { PendingLevel = 1 };

    private LuaValue[] Invoke(LuaClosure closure, LuaValue[] args)
    {
        Budget.Tick();
        closure.Proto.Layer.EntryGuard?.Invoke(this, closure);
        if (closure.Proto.Native is { } native && native(args) is { } quick) return quick;
        var proto = closure.Proto;
        if (++CallDepth > MaxCallDepth) { CallDepth--; throw StackOverflow(); }
        var frame = new Frame(this, closure, proto.SlotCount, proto.CellCount);
        Stack.Add(frame);
        try
        {
            var parameters = proto.ParameterSlots;
            for (var i = 0; i < parameters.Length; i++)
            {
                var value = Host is null ? i < args.Length ? args[i] : LuaValue.Nil : Host.Pick(args, i);
                var slot = parameters[i];
                if (slot < 0) frame.Cells[~slot] = new Cell(value);
                else frame.Slots[slot] = value;
            }
            if (proto.Body.IsVararg)
                frame.Varargs = Host is null ? args.Length > parameters.Length ? args[parameters.Length..] : [] : Host.Rest(args, parameters.Length);
            proto.Execute(frame);
            return frame.Returned ?? [];
        }
        // A filter that only looks: the error keeps flying without being caught and rethrown in every frame.
        catch (LuaRuntimeException error) when (error.Passes(frame)) { throw; }
        finally
        {
            Stack.RemoveAt(Stack.Count - 1);
            CallDepth--;
        }
    }

    public LuaValue Call1(in LuaValue function, params LuaValue[] args)
    {
        var results = Call(function, args);
        return results.Length > 0 ? results[0] : LuaValue.Nil;
    }

    private LuaValue MetaCall(in LuaValue function, params LuaValue[] args)
    {
        YieldBarriers++;
        try { return Call1(function, args); }
        finally { YieldBarriers--; }
    }

    /// <summary>Compiles one function body of a layer on its own; upvalue slots follow the body's capture order.</summary>
    public Proto CompileBody(FunctionBody body, SourceLayer layer) => new Compiler(layer, Budget).CompileFunction(body);

    /// <summary>Compiles a chunk into a vararg closure over <paramref name="environment"/>.</summary>
    public LuaClosure Load(SourceLayer layer, LuaTable? environment = null)
    {
        var proto = new Compiler(layer, Budget).CompileMain();
        return new LuaClosure(proto, [], environment ?? Globals);
    }

    /// <summary>Luau luaL_sandbox + luaL_sandboxthread: frozen base libraries and a writable environment proxy.</summary>
    public void Sandbox()
    {
        var original = Globals;
        original.IsGlobalEnvironment = false;
        foreach (var pair in original.Pairs()) if (pair.Value.IsTable) pair.Value.AsTable.Frozen = true;
        original.Frozen = true;
        if (StringMetatable is not null) StringMetatable.Frozen = true;
        var metatable = new LuaTable(); metatable.Set("__index", original); metatable.Frozen = true;
        BuiltinEnvironment = original;
        Globals = new LuaTable { Metatable = metatable, IsGlobalEnvironment = true };
    }

    // ---- errors --------------------------------------------------------------------------------------------------

    public LuaRuntimeException Error(string message) => new(LuaValue.FromString(message)) { PendingLevel = 1 };

    // ---- metatables ----------------------------------------------------------------------------------------------

    public LuaTable? GetMetatable(in LuaValue value) => value.Kind switch
    {
        ValueKind.Table => value.AsTable.Metatable,
        ValueKind.String => StringMetatable,
        ValueKind.Userdata => ((LuaUserdata)value.Object!).Metatable,
        _ => null,
    };

    public LuaValue GetMetamethod(in LuaValue value, string name)
    {
        var metatable = GetMetatable(value);
        return metatable is null ? LuaValue.Nil : metatable.Get(name);
    }

    // ---- indexing ------------------------------------------------------------------------------------------------

    public bool Truthy(in LuaValue value) => value.Kind == ValueKind.Symbolic ? Host!.Decide(value.AsSymbol) : value.IsTruthy;

    public LuaValue Not(in LuaValue value) => value.Kind == ValueKind.Symbolic ? Host!.Unary(UnaryOp.Not, value) : LuaValue.FromBool(!value.IsTruthy);

    /// <summary>Index expression evaluated by source code in <paramref name="frame"/>; guest reads of the environment are globals.</summary>
    internal LuaValue IndexFrom(Frame frame, in LuaValue target, in LuaValue key) =>
        Host is not null && target.Kind == ValueKind.Table && target.AsTable.IsGlobalEnvironment && Host.IsGuestFrame(frame) ? Host.Global(key) : Index(target, key);

    public LuaValue Index(in LuaValue target, in LuaValue key)
    {
        if (Host is not null && Host.TryIndex(target, key, out var guest)) return guest;
        target.RequireResolved("Index"); key.RequireResolved("Index key");
        if (target.Kind == ValueKind.Vector && key.IsString)
        {
            return key.AsString.ToLatin1() switch
            {
                "x" or "X" => target.AsVector.X,
                "y" or "Y" => target.AsVector.Y,
                "z" or "Z" => target.AsVector.Z,
                _ => VectorMember?.Invoke(target.AsVector, key.AsString.ToLatin1()) ?? throw Error("invalid vector component"),
            };
        }
        var current = target;
        for (var loop = 0; loop < 100; loop++)
        {
            LuaValue handler;
            if (current.Kind == ValueKind.Table)
            {
                var table = current.AsTable;
                var raw = table.Get(key);
                if (!raw.IsNil) return raw;
                if (table.LibraryName is { } library && key.IsString) return LuaValue.Unresolved($"library member '{library}.{key.AsString.ToLatin1()}'");
                var metatable = table.Metatable;
                handler = metatable is null ? LuaValue.Nil : metatable.Get("__index");
                if (handler.IsNil)
                {
                    if (target is { Kind: ValueKind.Table } && target.AsTable.IsGlobalEnvironment && key.IsString) LastMissingGlobal = key.AsString.ToLatin1();
                    return LuaValue.Nil;
                }
            }
            else
            {
                handler = GetMetamethod(current, "__index");
                if (handler.IsNil) throw IndexError(current, key);
            }
            if (handler.Kind == ValueKind.Function) return MetaCall(handler, current, key);
            current = handler;
        }
        throw Error("'__index' chain too long; possible loop");
    }

    private LuaRuntimeException IndexError(in LuaValue target, in LuaValue key) =>
        key.IsString ? Error($"attempt to index {target.TypeName} with '{key.AsString.ToLatin1()}'") : Error($"attempt to index {target.TypeName} with {key.TypeName}");

    public void SetIndex(in LuaValue target, in LuaValue key, in LuaValue value)
    {
        if (Host is not null && Host.TrySetIndex(target, key, value)) return;
        target.RequireResolved("Assignment target"); key.RequireResolved("Assignment key");
        var current = target;
        for (var loop = 0; loop < 100; loop++)
        {
            LuaValue handler;
            if (current.Kind == ValueKind.Table)
            {
                var table = current.AsTable;
                var metatable = table.Metatable;
                if (metatable is null) { table.Set(key, value); return; }
                handler = metatable.Get("__newindex");
                if (handler.IsNil || !table.Get(key).IsNil) { table.Set(key, value); return; }
            }
            else
            {
                handler = GetMetamethod(current, "__newindex");
                if (handler.IsNil) throw IndexError(current, key);
            }
            if (handler.Kind == ValueKind.Function) { MetaCall(handler, current, key, value); return; }
            current = handler;
        }
        throw Error("'__newindex' chain too long; possible loop");
    }

    // ---- arithmetic ----------------------------------------------------------------------------------------------

    public static bool ToNumber(in LuaValue value, out double number)
    {
        value.RequireResolved("Numeric conversion");
        if (value.Kind == ValueKind.Number) { number = value.Number; return true; }
        if (value.Kind == ValueKind.String && LuaNumber.TryParse(value.AsString, out number)) return true;
        number = 0;
        return false;
    }

    public LuaValue Arithmetic(BinaryOp op, in LuaValue left, in LuaValue right)
    {
        if (left.Kind == ValueKind.Symbolic || right.Kind == ValueKind.Symbolic) return Host!.Binary(op, left, right);
        left.RequireResolved("Arithmetic"); right.RequireResolved("Arithmetic");
        if (left.Kind == ValueKind.Vector && right.Kind != ValueKind.Userdata || right.Kind == ValueKind.Vector && left.Kind != ValueKind.Userdata)
        {
            var aVector = left.Kind == ValueKind.Vector ? left.AsVector : left.IsNumber ? new System.Numerics.Vector3((float)left.Number) : throw Error("invalid vector operand");
            var bVector = right.Kind == ValueKind.Vector ? right.AsVector : right.IsNumber ? new System.Numerics.Vector3((float)right.Number) : throw Error("invalid vector operand");
            if (op is BinaryOp.Add or BinaryOp.Sub && (left.Kind != ValueKind.Vector || right.Kind != ValueKind.Vector)) throw Error("invalid vector operand");
            return LuaValue.FromVector(op switch { BinaryOp.Add => aVector + bVector, BinaryOp.Sub => aVector - bVector, BinaryOp.Mul => aVector * bVector, BinaryOp.Div => aVector / bVector, _ => throw Error("unsupported vector arithmetic") });
        }
        if (left.Kind == ValueKind.Number && right.Kind == ValueKind.Number) return Arith(op, left.Number, right.Number);
        if (ToNumber(left, out var a) && ToNumber(right, out var b) && left.Kind != ValueKind.Table && right.Kind != ValueKind.Table) return Arith(op, a, b);
        var name = op switch
        {
            BinaryOp.Add => "__add", BinaryOp.Sub => "__sub", BinaryOp.Mul => "__mul", BinaryOp.Div => "__div",
            BinaryOp.FloorDiv => "__idiv", BinaryOp.Mod => "__mod", BinaryOp.Pow => "__pow", _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
        var handler = GetMetamethod(left, name);
        if (handler.IsNil) handler = GetMetamethod(right, name);
        if (handler.IsNil)
        {
            var word = name[2..];
            throw Error(left.Kind == right.Kind ? $"attempt to perform arithmetic ({word}) on {left.TypeName}" : $"attempt to perform arithmetic ({word}) on {left.TypeName} and {right.TypeName}");
        }
        return MetaCall(handler, left, right);
    }

    public static double Arith(BinaryOp op, double a, double b) => op switch
    {
        BinaryOp.Add => a + b,
        BinaryOp.Sub => a - b,
        BinaryOp.Mul => a * b,
        BinaryOp.Div => a / b,
        BinaryOp.FloorDiv => Math.Floor(a / b),
        BinaryOp.Mod => Modulo(a, b),
        BinaryOp.Pow => Pow(a, b),
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    /// <summary>Luau <c>luai_nummod</c>: <c>a - floor(a / b) * b</c>.</summary>
    public static double Modulo(double a, double b) => a - Math.Floor(a / b) * b;

    public static double Pow(double a, double b) => b == 2 ? a * a : b == 0.5 ? Math.Sqrt(a) : Math.Pow(a, b);

    public LuaValue Negate(in LuaValue value)
    {
        if (value.Kind == ValueKind.Symbolic) return Host!.Unary(UnaryOp.Neg, value);
        value.RequireResolved("Negation");
        if (value.Kind == ValueKind.Vector) return LuaValue.FromVector(-value.AsVector);
        if (value.Kind == ValueKind.Number) return -value.Number;
        if (value.Kind == ValueKind.String && LuaNumber.TryParse(value.AsString, out var n)) return -n;
        var handler = GetMetamethod(value, "__unm");
        if (handler.IsNil) throw Error($"attempt to perform arithmetic (unm) on {value.TypeName}");
        return MetaCall(handler, value, value);
    }

    public LuaValue Length(in LuaValue value)
    {
        if (value.Kind == ValueKind.Symbolic) return Host!.Unary(UnaryOp.Len, value);
        value.RequireResolved("Length");
        if (value.Kind == ValueKind.String) return value.AsString.Length;
        var handler = GetMetamethod(value, "__len");
        if (!handler.IsNil) return MetaCall(handler, value);
        if (value.Kind == ValueKind.Table) return value.AsTable.Length();
        throw Error($"attempt to get length of a {value.TypeName} value");
    }

    public LuaValue Concat(in LuaValue left, in LuaValue right)
    {
        if (left.Kind == ValueKind.Symbolic || right.Kind == ValueKind.Symbolic) return Host!.Binary(BinaryOp.Concat, left, right);
        left.RequireResolved("Concatenation"); right.RequireResolved("Concatenation");
        if (left.Kind is ValueKind.String or ValueKind.Number && right.Kind is ValueKind.String or ValueKind.Number)
        {
            LuaString a = ToStringCoerced(left), b = ToStringCoerced(right);
            Budget.Allocate((long)a.Length + b.Length);
            return LuaString.Concat(a, b);
        }
        var handler = GetMetamethod(left, "__concat");
        if (handler.IsNil) handler = GetMetamethod(right, "__concat");
        if (handler.IsNil) throw Error($"attempt to concatenate {left.TypeName} with {right.TypeName}");
        return MetaCall(handler, left, right);
    }

    private static LuaString ToStringCoerced(in LuaValue value) => value.Kind == ValueKind.String ? value.AsString : LuaString.FromLatin1(LuaNumber.ToLuauString(value.Number));

    // ---- comparison ----------------------------------------------------------------------------------------------

    public bool ValuesEqual(in LuaValue left, in LuaValue right)
    {
        if (left.Equals(right)) return true;
        if (left.Kind != right.Kind || left.Kind is not (ValueKind.Table or ValueKind.Userdata)) return false;
        var handler = GetMetamethod(left, "__eq");
        if (handler.IsNil) handler = GetMetamethod(right, "__eq");
        return !handler.IsNil && MetaCall(handler, left, right).IsTruthy;
    }

    public bool LessThan(in LuaValue left, in LuaValue right)
    {
        left.RequireResolved("Comparison"); right.RequireResolved("Comparison");
        if (left.Kind == ValueKind.Number && right.Kind == ValueKind.Number) return left.Number < right.Number;
        if (left.Kind == ValueKind.String && right.Kind == ValueKind.String) return left.AsString.CompareTo(right.AsString) < 0;
        return CompareMeta("__lt", left, right);
    }

    public bool LessEqual(in LuaValue left, in LuaValue right)
    {
        left.RequireResolved("Comparison"); right.RequireResolved("Comparison");
        if (left.Kind == ValueKind.Number && right.Kind == ValueKind.Number) return left.Number <= right.Number;
        if (left.Kind == ValueKind.String && right.Kind == ValueKind.String) return left.AsString.CompareTo(right.AsString) <= 0;
        return CompareMeta("__le", left, right);
    }

    private bool CompareMeta(string name, in LuaValue left, in LuaValue right)
    {
        if (left.Kind == right.Kind && left.Kind is ValueKind.Table or ValueKind.Userdata)
        {
            var handler = GetMetamethod(left, name);
            if (handler.IsNil) handler = GetMetamethod(right, name);
            if (!handler.IsNil) return MetaCall(handler, left, right).IsTruthy;
        }
        throw Error(left.Kind == right.Kind
            ? $"attempt to compare two {left.TypeName} values"
            : $"attempt to compare {left.TypeName} {(name == "__lt" ? "<" : "<=")} {right.TypeName}");
    }

    // ---- conversions ---------------------------------------------------------------------------------------------

    public LuaString ToLuaString(in LuaValue value)
    {
        value.RequireResolved("String conversion");
        var handler = GetMetamethod(value, "__tostring");
        if (!handler.IsNil)
        {
            var result = MetaCall(handler, value);
            if (!result.IsString) throw Error("'__tostring' must return a string");
            return result.AsString;
        }
        return value.Kind switch
        {
            ValueKind.String => value.AsString,
            ValueKind.Table or ValueKind.Function or ValueKind.Buffer or ValueKind.Thread or ValueKind.Userdata => throw new AnalysisException("ENV_ADDRESS", $"tostring({value.TypeName}) depends on host identity formatting."),
            ValueKind.Vector => throw new AnalysisException("ENV_VECTOR_STRING", "Vector string formatting has not been established."),
            _ => LuaString.FromLatin1(value.ToString()),
        };
    }

}

/// <summary>Activation record of a compiled Lua function.</summary>
public sealed class Frame(LuaMachine machine, LuaClosure closure, int slots, int cells)
{
    public int CurrentLine = closure.Proto.Line;
    public readonly LuaMachine Machine = machine;
    public readonly LuaClosure Closure = closure;
    public readonly LuaValue[] Slots = slots == 0 ? [] : new LuaValue[slots];
    public readonly Cell[] Cells = cells == 0 ? [] : new Cell[cells];
    public LuaValue[] Varargs = [];
    public LuaValue[]? Returned;
}
