using Fable.Luau.Syntax;

namespace Fable.Luau.Runtime;

/// <summary>A value of the program under analysis that the evaluator only knows by name.</summary>
public abstract record X;

/// <summary>An open tuple: every value of <paramref name="Source"/> from offset <paramref name="Skip"/>.</summary>
public sealed record XSpread(X Source, int Skip) : X { public override string ToString() => $"{Source}[{Skip + 1}..]"; }

/// <summary>Receives every operation on a symbolic value while an engine evaluates an interpreter without running its guest.</summary>
public interface IGuestHost
{
    bool Decide(X condition);
    LuaValue Unary(UnaryOp op, in LuaValue value);
    LuaValue Binary(BinaryOp op, in LuaValue left, in LuaValue right);
    bool TryIndex(in LuaValue target, in LuaValue key, out LuaValue result);
    bool TrySetIndex(in LuaValue target, in LuaValue key, in LuaValue value);
    bool TryCall(in LuaValue function, LuaValue[] args, out LuaValue[] result);
    LuaValue Element(XSpread tuple, int index);
    /// <summary>Argument <paramref name="index"/> of a call whose last argument may be an open tuple.</summary>
    LuaValue Pick(LuaValue[] args, int index);
    LuaValue[] Rest(LuaValue[] args, int skip);
    bool IsGuestFrame(Frame frame);
    LuaValue Global(in LuaValue key);
    void EnterRootHandler();
}

/// <summary>Asks the compiler to expose the pieces of one loop so an engine can run it a step at a time.</summary>
public abstract class LoopCapture
{
    public required Stmt Loop { get; init; }
    /// <summary>Clauses whose execution is reported to <see cref="IGuestHost.EnterRootHandler"/>.</summary>
    public HashSet<Block> RootClauses { get; } = [];
    protected HashSet<Node> Path { get; } = new(ReferenceEqualityComparer.Instance);
    protected HashSet<CallExpr> Roots { get; } = [];
    public Dictionary<Block, (Stmt[] Statements, BlockRunner Run)> Blocks { get; } = [];
    public Dictionary<Stmt, (Eval Condition, Exec Body)> Loops { get; } = [];
    internal bool OnPath(Node node) => Path.Contains(node);
    internal bool IsRoot(CallExpr call) => Roots.Contains(call);
}

/// <summary>Raised when the captured loop is about to start a step and a guest host is present.</summary>
public sealed class DispatchReached(Frame frame) : Exception { public Frame Frame { get; } = frame; }
