using Fable.Decompiler;
using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;

namespace Fable.Engines.TwentyFiveMs;

/// <summary>
/// Functions the author excluded from virtualization. The interpreter carries them as source, <c>function(captures, ...)</c>, and
/// hands the program a small wrapper: <c>function(...) return entry[1](captures, ...) end</c>.
/// </summary>
public sealed partial class Lifter
{

    private readonly Dictionary<FunctionBody, FunctionBody> _nativeSources = [];

    private bool TryNative(LuaClosure wrapper, out LuaValue result)
    {
        result = default;
        LuaValue Known(Expr expr) => expr switch
        {
            ParenExpr e => Known(e.Inner),
            NameExpr { Symbol: { } symbol } when wrapper.Proto.Body.Captures.IndexOf(symbol) is >= 0 and var index => wrapper.Upvalues[index].Value,
            IndexExpr { Key: NumberExpr key } e when Known(e.Target) is { IsTable: true } table => table.AsTable.Get(key.Value),
            IndexExpr { Key: StringExpr key } e when Known(e.Target) is { IsTable: true } table => table.AsTable.Get(key.Value),
            _ => LuaValue.Nil,
        };
        foreach (var call in SyntaxTraversal.Descendants(wrapper.Proto.Body.Body, false).OfType<CallExpr>())
        {
            if (call.Arguments is not [var list, VarargExpr] || Known(call.Function).Object is not LuaClosure body || dispatch.Contains(body.Proto.Body) || body.Proto.Body.Parameters.Count == 0) continue;
            if (Known(list) is not { IsTable: true } captures) continue;
            var arguments = new LuaValue[dispatch.CapturesArgument + 1]; arguments[dispatch.CapturesArgument] = captures;
            var function = new GuestFunction($"{_function.Name}.{_counter.Value}.{_temps}.native") { Parent = _function, Pending = new PendingFunction(arguments), Source = Clean(body) };
            _created.Add(function);
            result = Emit(OpKind.Closure, [], function: function);
            return true;
        }
        return false;
    }

    /// <summary>The body without its text-level obfuscation; anything it takes from the loader's scope is resolved to its value.</summary>
    private FunctionBody Clean(LuaClosure body)
    {
        if (_nativeSources.TryGetValue(body.Proto.Body, out var known)) return known;
        var copy = Cloner.Clone(body.Proto.Body);
        var scope = body.Proto.Body.Captures.Select((s, i) => (s, i)).ToDictionary(p => p.s, p => body.Upvalues[p.i].Value);

        static Expr? Literal(LuaValue value) => value.Kind is ValueKind.Nil or ValueKind.Boolean or ValueKind.Number or ValueKind.String ? SourceWriter.Literal(value) : null;
        static LuaValue? Constant(Expr e) => e switch
        {
            NilExpr => LuaValue.Nil, BoolExpr b => LuaValue.FromBool(b.Value), NumberExpr n => n.Value, StringExpr s => s.Value, UnaryExpr { Op: UnaryOp.Neg, Operand: NumberExpr n } => -n.Value, _ => (LuaValue?)null,
        };
        Expr? Outside(Expr expr)
        {
            switch (expr)
            {
                case NameExpr { Symbol: { } symbol } when scope.TryGetValue(symbol, out var value):
                    if (Literal(value) is { } literal) return literal;
                    if (value.Object is LuaBuiltin { ProvenancePath: { } path }) return path.Split('.').Skip(1).Aggregate((Expr)new NameExpr(path.Split('.')[0], null), (at, part) => new IndexExpr(at, new StringExpr(LuaString.FromLatin1(part))));
                    if (value.IsTable && value.AsTable.IsGlobalEnvironment) return null;
                    return null;
                // A loader helper applied to constants, such as a string decoder, has one possible result.
                case CallExpr { Function: NameExpr { Symbol: { } helper } } call when scope.TryGetValue(helper, out var function) && function.Object is LuaClosure && call.Arguments.Select(Constant).ToArray() is var constants && constants.All(c => c is not null):
                    return Evaluate(function, constants.Select(c => c!.Value).ToArray());
                // environment.name is a global.
                case IndexExpr { Target: NameExpr { Symbol: { } table }, Key: StringExpr name } when scope.TryGetValue(table, out var environment) && environment.IsTable && environment.AsTable.IsGlobalEnvironment && Printer.IsIdentifier(name.Value):
                    return new NameExpr(name.Value.ToLatin1(), null);
            }
            return null;
        }
        Expr? Evaluate(LuaValue function, LuaValue[] args)
        {
            var host = machine.Host; machine.Host = null; var stack = machine.Stack.Count;
            try { return machine.Call(function, args) is [var only] ? Literal(only) : null; }
            catch (Exception error) when (error is LuaRuntimeException or AnalysisException { Code: not ("TIMEOUT" or "BUDGET_STEPS" or "BUDGET_MEMORY") }) { machine.Stack.RemoveRange(stack, machine.Stack.Count - stack); return null; }
            finally { machine.Host = host; }
        }
        AstSimplifier.Run(copy, Outside);
        if (SyntaxTraversal.Descendants(copy).OfType<NameExpr>().Any(n => n.Symbol is not null && scope.ContainsKey(n.Symbol))) Diagnostics.Add($"{_function.Name}: an unvirtualized function uses a loader variable that could not be resolved.");
        return _nativeSources[body.Proto.Body] = copy;
    }
}
