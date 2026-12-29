namespace Fable.Luau.Syntax;

/// <summary>Source range of a node in its layer's text. Synthesised nodes use <see cref="None"/>.</summary>
public readonly record struct TextSpan(int Start, int End)
{
    public static readonly TextSpan None = new(-1, -1);
    public int Length => End - Start;
    public bool IsNone => Start < 0;
}

public abstract class Node
{
    public TextSpan Span { get; set; } = TextSpan.None;
}

/// <summary>A lexical binding. Every declaration creates a distinct symbol, so shadowing and repeated parameter names keep their identities.</summary>
public sealed class Symbol(string name, int id, bool isConst = false)
{
    public string Name { get; set; } = name;
    public int Id { get; } = id;
    public bool IsConst { get; } = isConst;
    /// <summary>A variable of the original program rather than an evaluation temporary.</summary>
    public bool Keep { get; set; }
    /// <summary>Referenced from a function nested inside the declaring function.</summary>
    public bool Captured { get; set; }
    /// <summary>Assigned after its declaration.</summary>
    public bool Reassigned { get; set; }
    public FunctionBody? Owner { get; set; }
    public TextSpan Declaration { get; set; } = TextSpan.None;
    public override string ToString() => $"{Name}#{Id}";
}

public enum BinaryOp { Add, Sub, Mul, Div, FloorDiv, Mod, Pow, Concat, Eq, Ne, Lt, Le, Gt, Ge, And, Or }
public enum UnaryOp { Neg, Not, Len }

public abstract class Expr : Node;

public sealed class NilExpr : Expr;
public sealed class BoolExpr(bool value) : Expr { public bool Value { get; } = value; }
public sealed class NumberExpr(double value) : Expr { public double Value { get; } = value; }
public sealed class StringExpr(LuaString value) : Expr { public LuaString Value { get; } = value; }
public sealed class VarargExpr : Expr;

public sealed class NameExpr(string name, Symbol? symbol) : Expr
{
    public string Name { get; } = name;
    /// <summary>Null for a global (environment) reference.</summary>
    public Symbol? Symbol { get; set; } = symbol;
}

public sealed class IndexExpr(Expr target, Expr key) : Expr
{
    public Expr Target { get; set; } = target;
    public Expr Key { get; set; } = key;
}

public sealed class CallExpr(Expr function, List<Expr> arguments) : Expr
{
    public Expr Function { get; set; } = function;
    public List<Expr> Arguments { get; } = arguments;
}

public sealed class MethodCallExpr(Expr target, string method, List<Expr> arguments) : Expr
{
    public Expr Target { get; set; } = target;
    public string Method { get; } = method;
    public List<Expr> Arguments { get; } = arguments;
}

/// <summary>Parenthesised expression: adjusts a multiple-value expression to exactly one value.</summary>
public sealed class ParenExpr(Expr inner) : Expr { public Expr Inner { get; set; } = inner; }

public sealed class BinaryExpr(BinaryOp op, Expr left, Expr right) : Expr
{
    public BinaryOp Op { get; } = op;
    public Expr Left { get; set; } = left;
    public Expr Right { get; set; } = right;
}

public sealed class UnaryExpr(UnaryOp op, Expr operand) : Expr
{
    public UnaryOp Op { get; } = op;
    public Expr Operand { get; set; } = operand;
}

public sealed class IfExpr(List<(Expr Condition, Expr Value)> clauses, Expr otherwise) : Expr
{
    public List<(Expr Condition, Expr Value)> Clauses { get; } = clauses;
    public Expr Else { get; set; } = otherwise;
}

/// <summary>Luau interpolated string: <c>Segments.Count == Parts.Count + 1</c>.</summary>
public sealed class InterpolatedStringExpr(List<LuaString> segments, List<Expr> parts) : Expr
{
    public List<LuaString> Segments { get; } = segments;
    public List<Expr> Parts { get; } = parts;
}

/// <summary>Luau type assertion <c>e :: T</c>. It adjusts a multiple-value operand to one value and has no other runtime effect.</summary>
public sealed class CastExpr(Expr inner, TypeNode type) : Expr
{
    public Expr Inner { get; set; } = inner;
    public TypeNode Type { get; } = type;
}

public sealed class FunctionExpr(FunctionBody body) : Expr { public FunctionBody Body { get; } = body; }

public enum TableFieldKind { Positional, Named, Keyed }

public sealed class TableField(TableFieldKind kind, Expr? key, Expr value) : Node
{
    public TableFieldKind Kind { get; } = kind;
    /// <summary>A <see cref="StringExpr"/> for named fields, the key expression for keyed fields, null for positional ones.</summary>
    public Expr? Key { get; set; } = key;
    public Expr Value { get; set; } = value;
}

public sealed class TableExpr(List<TableField> fields) : Expr { public List<TableField> Fields { get; } = fields; }

/// <summary>Type syntax is retained only as a span: types have no runtime semantics.</summary>
public sealed class TypeNode : Node;

public sealed class FunctionBody : Node
{
    public List<Symbol> Parameters { get; } = [];
    public bool IsVararg { get; set; }
    /// <summary>Declared with <c>function a:b()</c>; the first parameter is the implicit <c>self</c>.</summary>
    public bool IsMethod { get; set; }
    public Block Body { get; set; } = new();
    public string? Name { get; set; }
    public FunctionBody? Parent { get; set; }
    /// <summary>Symbols of enclosing functions this function (or one nested in it) references, in first-use order.</summary>
    public List<Symbol> Captures { get; } = [];
    public int Id { get; set; }
}

public sealed class Block : Node
{
    public List<Stmt> Statements { get; } = [];
}

public abstract class Stmt : Node;

public sealed class LocalStmt(List<Symbol> names, List<Expr> values, bool isConst) : Stmt
{
    public List<Symbol> Names { get; } = names;
    public List<Expr> Values { get; } = values;
    public bool IsConst { get; } = isConst;
}

public sealed class AssignStmt(List<Expr> targets, List<Expr> values) : Stmt
{
    public List<Expr> Targets { get; } = targets;
    public List<Expr> Values { get; } = values;
}

/// <summary><c>a op= b</c>: the target's subexpressions are evaluated once.</summary>
public sealed class CompoundAssignStmt(BinaryOp op, Expr target, Expr value) : Stmt
{
    public BinaryOp Op { get; } = op;
    public Expr Target { get; set; } = target;
    public Expr Value { get; set; } = value;
}

public sealed class CallStmt(Expr call) : Stmt { public Expr Call { get; set; } = call; }
public sealed class DoStmt(Block body) : Stmt { public Block Body { get; } = body; }

public sealed class WhileStmt(Expr condition, Block body) : Stmt
{
    public Expr Condition { get; set; } = condition;
    public Block Body { get; } = body;
}

/// <summary>The condition is inside the body's scope.</summary>
public sealed class RepeatStmt(Block body, Expr condition) : Stmt
{
    public Block Body { get; } = body;
    public Expr Condition { get; set; } = condition;
}

public sealed class IfStmt(List<(Expr Condition, Block Body)> clauses, Block? otherwise) : Stmt
{
    public List<(Expr Condition, Block Body)> Clauses { get; } = clauses;
    public Block? Else { get; set; } = otherwise;
}

public sealed class NumericForStmt(Symbol variable, Expr start, Expr limit, Expr? step, Block body) : Stmt
{
    public Symbol Variable { get; set; } = variable;
    public Expr Start { get; set; } = start;
    public Expr Limit { get; set; } = limit;
    public Expr? Step { get; set; } = step;
    public Block Body { get; } = body;
}

public sealed class GenericForStmt(List<Symbol> variables, List<Expr> values, Block body) : Stmt
{
    public List<Symbol> Variables { get; } = variables;
    public List<Expr> Values { get; } = values;
    public Block Body { get; } = body;
}

/// <summary><c>function a.b:c() end</c>: an assignment of a closure to <see cref="Target"/>.</summary>
public sealed class FunctionStmt(Expr target, FunctionBody body) : Stmt
{
    public Expr Target { get; set; } = target;
    public FunctionBody Body { get; } = body;
}

public sealed class LocalFunctionStmt(Symbol name, FunctionBody body) : Stmt
{
    public Symbol Name { get; set; } = name;
    public FunctionBody Body { get; } = body;
}

public sealed class ReturnStmt(List<Expr> values) : Stmt { public List<Expr> Values { get; } = values; }
public sealed class BreakStmt : Stmt;
public sealed class ContinueStmt : Stmt;
/// <summary>Type alias or other declaration without runtime effect.</summary>
public sealed class TypeStmt : Stmt;

/// <summary>A comment line in generated source.</summary>
public sealed class CommentStmt(string text) : Stmt { public string Text { get; } = text; }

public sealed class Chunk(FunctionBody main, string source, int symbolCount, int functionCount)
{
    /// <summary>The chunk as a vararg function.</summary>
    public FunctionBody Main { get; } = main;
    public string Source { get; } = source;
    public int SymbolCount { get; } = symbolCount;
    public int FunctionCount { get; } = functionCount;
}
