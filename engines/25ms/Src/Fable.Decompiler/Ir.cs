using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;

namespace Fable.Decompiler;

/// <summary>The value storage location <paramref name="Name"/> held when the current VM step began.</summary>
public sealed record XLoc(string Name) : X { public override string ToString() => $"[{Name}]"; }
/// <summary>The result of operation <paramref name="Id"/> of the current VM step.</summary>
public sealed record XTemp(int Id) : X { public override string ToString() => $"t{Id}"; }
/// <summary>The caller's extra arguments.</summary>
public sealed record XVarargs : X { public override string ToString() => "..."; }
public sealed record XParam(int Index) : X { public override string ToString() => $"arg{Index}"; }
/// <summary>A nil deliberately written to guest storage, as opposed to storage never written.</summary>
public sealed record XNil : X;
/// <summary>An interpreter object held in guest storage (<paramref name="Id"/> 0: its absence). It is never a guest value.</summary>
public sealed record XToken(string Place, int Id) : X { public static readonly XToken Nothing = new("", 0); }

public enum OpKind { Global, SetGlobal, Index, SetIndex, Call, Binary, Unary, Element, Table, Closure, NewCell, Load, Store, Native }

/// <summary>One guest operation. <see cref="Args"/> are constants or symbols; an open tuple may only be the last one.</summary>
public sealed record Op(int Id, OpKind Kind, LuaValue[] Args)
{
    public BinaryOp Binary { get; init; }
    public UnaryOp Unary { get; init; }
    /// <summary>Location for <see cref="OpKind.Store"/>/<see cref="OpKind.NewCell"/>; name for globals and natives.</summary>
    public string Name { get; init; } = "";
    public int Skip { get; init; }
    /// <summary>Keys of a <see cref="OpKind.Table"/> op, parallel to <see cref="Args"/>; nil marks a positional field.</summary>
    public LuaValue[] Keys { get; init; } = [];
    public GuestFunction? Function { get; init; }

    public string Describe() => Kind switch
    {
        OpKind.Store => $"{Name} := {Text(Args[0])}",
        OpKind.Load => $"t{Id} = [{Name}]",
        OpKind.NewCell => $"new {Name}",
        OpKind.Global => $"t{Id} = _G.{Name}",
        OpKind.SetGlobal => $"_G.{Name} = {Text(Args[0])}",
        OpKind.Index => $"t{Id} = {Text(Args[0])}[{Text(Args[1])}]",
        OpKind.SetIndex => $"{Text(Args[0])}[{Text(Args[1])}] = {Text(Args[2])}",
        OpKind.Call => $"t{Id} = {Text(Args[0])}({string.Join(", ", Args.Skip(1).Select(Text))})",
        OpKind.Binary => $"t{Id} = {Text(Args[0])} {Printer.OperatorText(Binary)} {Text(Args[1])}",
        OpKind.Unary => $"t{Id} = {Unary} {Text(Args[0])}",
        OpKind.Element => $"t{Id} = element {Skip + 1} of {Text(Args[0])}",
        OpKind.Table => $"t{Id} = {{{string.Join(", ", Args.Select((a, i) => Keys[i].IsNil ? Text(a) : $"[{Text(Keys[i])}]={Text(a)}"))}}}",
        OpKind.Closure => $"t{Id} = function {Function!.Name}({string.Join(", ", Function.Captures.Select(c => c.ToString()))})",
        _ => $"t{Id} = native {Name}",
    };

    public static string Text(LuaValue value) => value.IsString ? value.AsString.ToLiteral() : value.ToString();
}

/// <summary>A captured variable: the parent's cell <see cref="Cell"/>, or an immutable value.</summary>
public sealed record Capture(string? Cell, LuaValue Value)
{
    public override string ToString() => Cell is null ? "val " + Op.Text(Value) : "ref " + Cell;
}

public abstract record End;
public sealed record Goto(GuestNode Target) : End;
public sealed record Return(LuaValue[] Values) : End;
public sealed record Throw(LuaValue Value) : End;
/// <summary>The VM itself refuses this path (integrity trap, or a path no real execution can take).</summary>
public sealed record Trap(string Reason) : End;
public sealed record Branch(LuaValue Condition, Segment Then, Segment Else) : End;

public sealed class Segment
{
    public List<Op> Ops { get; } = [];
    public End End { get; set; } = null!;
}

public sealed class GuestNode(int id, string key)
{
    public int Id { get; } = id;
    public string Key { get; } = key;
    public Segment Body { get; set; } = null!;
    /// <summary>The lifter's own state for a node it has not decoded yet.</summary>
    public object? Pending { get; set; }
    /// <summary>Set when the node is the head of a loop the interpreter leaves to Luau's own <c>for</c>: that loop's number.</summary>
    public double? Loop { get; init; }
}

public sealed class GuestFunction(string name)
{
    public string Name { get; } = name;
    public GuestFunction? Parent { get; init; }
    /// <summary>
    /// Source the obfuscator kept as source. Its first parameter is the list of captured variables: <c>captures[k][1]</c> is the
    /// variable in cell k, <c>captures[k]</c> a captured value.
    /// </summary>
    public Fable.Luau.Syntax.FunctionBody? Source { get; init; }

    /// <summary>Whether <see cref="Source"/> assigns capture <paramref name="index"/>, or hides what it does with the list.</summary>
    public bool SourceWrites(int index)
    {
        if (Source is null) return false;
        var list = Source.Parameters[0];
        bool Slot(Fable.Luau.Syntax.Expr e) => e is IndexExpr { Target: IndexExpr { Target: NameExpr { Symbol: { } s }, Key: NumberExpr k }, Key: NumberExpr { Value: 1 } } && s == list && k.Value == index;
        var nodes = SyntaxTraversal.Descendants(Source).ToArray();
        return nodes.Any(n => n is AssignStmt a && a.Targets.Any(Slot) || n is CompoundAssignStmt c && Slot(c.Target) || n is FunctionStmt f && Slot(f.Target))
            || nodes.OfType<NameExpr>().Count(n => n.Symbol == list) != nodes.OfType<IndexExpr>().Count(n => n is { Target: NameExpr { Symbol: { } s }, Key: NumberExpr } && s == list);
    }

    /// <summary>A block the obfuscator moved into a function that is called on the spot; it belongs back in its parent.</summary>
    public bool IsMovedBlock { get; set; }
    /// <summary>Tells storage of the program's own variables from the interpreter's evaluation stack.</summary>
    public Func<string, bool> IsVariable { get; set; } = _ => false;
    public List<Capture> Captures { get; set; } = [];
    public int Parameters { get; set; }
    public bool IsVararg { get; set; }
    public Segment Entry { get; set; } = null!;
    public List<GuestNode> Nodes { get; } = [];
    public List<GuestFunction> Children { get; } = [];
    /// <summary>The lifter's own state for a function it has not decoded yet.</summary>
    public object? Pending { get; set; }
}
