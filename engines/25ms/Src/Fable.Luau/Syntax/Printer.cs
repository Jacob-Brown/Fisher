using System.Text;

namespace Fable.Luau.Syntax;

public sealed record PrintOptions
{
    public string Indent { get; init; } = "    ";
    /// <summary>Print <c>const</c> declarations as such instead of <c>local</c>.</summary>
    public bool KeepConst { get; init; }
    /// <summary>Names to use for symbols; when absent the symbol's own name is printed.</summary>
    public Func<Symbol, string>? Name { get; init; }
}

/// <summary>Precedence-aware Lua/Luau source printer. Types are not printed; casts keep their single-value adjustment.</summary>
public sealed class Printer
{
    private readonly StringBuilder _out = new();
    private readonly PrintOptions _options;
    private int _depth;

    private Printer(PrintOptions options) => _options = options;

    public static string Print(Block block, PrintOptions? options = null)
    {
        var printer = new Printer(options ?? new());
        printer.WriteBlock(block);
        return printer._out.ToString();
    }

    public static string PrintExpr(Expr expr, PrintOptions? options = null)
    {
        var printer = new Printer(options ?? new());
        printer.WriteExpr(expr, 0);
        return printer._out.ToString();
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "if", "in", "local", "nil", "not", "or",
        "repeat", "return", "then", "true", "until", "while", "goto", "continue",
    };

    public static bool IsIdentifier(LuaString value)
    {
        if (value.Length == 0) return false;
        var span = value.Span;
        if (!(char.IsAsciiLetter((char)span[0]) || span[0] == '_')) return false;
        foreach (var b in span)
            if (!(char.IsAsciiLetterOrDigit((char)b) || b == '_')) return false;
        return !Reserved.Contains(value.ToLatin1());
    }

    private string NameOf(Symbol symbol) => _options.Name?.Invoke(symbol) ?? symbol.Name;

    private void Line(string text)
    {
        for (var i = 0; i < _depth; i++) _out.Append(_options.Indent);
        _out.Append(text).Append('\n');
    }

    private void BeginLine()
    {
        for (var i = 0; i < _depth; i++) _out.Append(_options.Indent);
    }

    private void WriteBlock(Block block)
    {
        for (var i = 0; i < block.Statements.Count; i++)
        {
            var start = _out.Length + _depth * _options.Indent.Length;
            WriteStatement(block.Statements[i]);
            // Luau rejects a line that starts with "(" after another statement: it could be that statement's arguments.
            if (i > 0 && start < _out.Length && _out[start] == '(') _out.Insert(start, ';');
        }
    }

    private void Nested(Block block)
    {
        _depth++;
        WriteBlock(block);
        _depth--;
    }

    private void WriteStatement(Stmt statement)
    {
        switch (statement)
        {
            case LocalStmt local:
                BeginLine();
                _out.Append(local.IsConst && _options.KeepConst ? "const " : "local ");
                _out.Append(string.Join(", ", local.Names.Select(NameOf)));
                if (local.Values.Count > 0) { _out.Append(" = "); WriteList(local.Values); }
                _out.Append('\n');
                break;
            case AssignStmt assign:
                BeginLine();
                WriteList(assign.Targets);
                _out.Append(" = ");
                WriteList(assign.Values);
                _out.Append('\n');
                break;
            case CompoundAssignStmt compound:
                BeginLine();
                WriteExpr(compound.Target, 0);
                _out.Append(' ').Append(OperatorText(compound.Op)).Append("= ");
                WriteExpr(compound.Value, 0);
                _out.Append('\n');
                break;
            case CallStmt call:
                BeginLine();
                WriteExpr(call.Call, 0);
                _out.Append('\n');
                break;
            case DoStmt block:
                Line("do");
                Nested(block.Body);
                Line("end");
                break;
            case WhileStmt loop:
                BeginLine();
                _out.Append("while ");
                WriteExpr(loop.Condition, 0);
                _out.Append(" do\n");
                Nested(loop.Body);
                Line("end");
                break;
            case RepeatStmt loop:
                Line("repeat");
                Nested(loop.Body);
                BeginLine();
                _out.Append("until ");
                WriteExpr(loop.Condition, 0);
                _out.Append('\n');
                break;
            case IfStmt branch:
                for (var i = 0; i < branch.Clauses.Count; i++)
                {
                    BeginLine();
                    _out.Append(i == 0 ? "if " : "elseif ");
                    WriteExpr(branch.Clauses[i].Condition, 0);
                    _out.Append(" then\n");
                    Nested(branch.Clauses[i].Body);
                }
                if (branch.Else is { } otherwise)
                {
                    Line("else");
                    Nested(otherwise);
                }
                Line("end");
                break;
            case NumericForStmt loop:
                BeginLine();
                _out.Append("for ").Append(NameOf(loop.Variable)).Append(" = ");
                WriteExpr(loop.Start, 0);
                _out.Append(", ");
                WriteExpr(loop.Limit, 0);
                if (loop.Step is { } step) { _out.Append(", "); WriteExpr(step, 0); }
                _out.Append(" do\n");
                Nested(loop.Body);
                Line("end");
                break;
            case GenericForStmt loop:
                BeginLine();
                _out.Append("for ").Append(string.Join(", ", loop.Variables.Select(NameOf))).Append(" in ");
                WriteList(loop.Values);
                _out.Append(" do\n");
                Nested(loop.Body);
                Line("end");
                break;
            case FunctionStmt function:
                BeginLine();
                _out.Append("function ");
                WriteFunctionName(function.Target, function.Body.IsMethod);
                WriteFunctionTail(function.Body);
                _out.Append('\n');
                break;
            case LocalFunctionStmt function:
                BeginLine();
                _out.Append("local function ").Append(NameOf(function.Name));
                WriteFunctionTail(function.Body);
                _out.Append('\n');
                break;
            case ReturnStmt ret:
                BeginLine();
                _out.Append("return");
                if (ret.Values.Count > 0) { _out.Append(' '); WriteList(ret.Values); }
                _out.Append('\n');
                break;
            case BreakStmt: Line("break"); break;
            case ContinueStmt: Line("continue"); break;
            case TypeStmt: break;
            case CommentStmt comment:
                foreach (var text in comment.Text.Split('\n')) Line("-- " + text);
                break;
            default: throw new InvalidOperationException($"Unprintable statement {statement.GetType().Name}.");
        }
    }

    private void WriteFunctionName(Expr target, bool method)
    {
        switch (target)
        {
            case NameExpr name: _out.Append(name.Symbol is { } s ? NameOf(s) : name.Name); break;
            case IndexExpr { Key: StringExpr key } index:
                WriteFunctionName(index.Target, false);
                _out.Append(method ? ':' : '.').Append(key.Value.ToLatin1());
                break;
            default: throw new InvalidOperationException("Function statement target must be a name path.");
        }
    }

    private void WriteFunctionTail(FunctionBody body)
    {
        var parameters = body.Parameters.Skip(body.IsMethod ? 1 : 0).Select(NameOf).ToList();
        if (body.IsVararg) parameters.Add("...");
        _out.Append('(').Append(string.Join(", ", parameters)).Append(')');
        if (body.Body.Statements.Count == 0) { _out.Append(" end"); return; }
        _out.Append('\n');
        Nested(body.Body);
        BeginLine();
        _out.Append("end");
    }

    private void WriteList(List<Expr> list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0) _out.Append(", ");
            WriteExpr(list[i], 0);
        }
    }

    public static string OperatorText(BinaryOp op) => op switch
    {
        BinaryOp.Add => "+", BinaryOp.Sub => "-", BinaryOp.Mul => "*", BinaryOp.Div => "/", BinaryOp.FloorDiv => "//",
        BinaryOp.Mod => "%", BinaryOp.Pow => "^", BinaryOp.Concat => "..", BinaryOp.Eq => "==", BinaryOp.Ne => "~=",
        BinaryOp.Lt => "<", BinaryOp.Le => "<=", BinaryOp.Gt => ">", BinaryOp.Ge => ">=", BinaryOp.And => "and", BinaryOp.Or => "or",
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private static int Precedence(BinaryOp op) => op switch
    {
        BinaryOp.Or => 1, BinaryOp.And => 2,
        BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge => 3,
        BinaryOp.Concat => 5, BinaryOp.Add or BinaryOp.Sub => 6,
        BinaryOp.Mul or BinaryOp.Div or BinaryOp.FloorDiv or BinaryOp.Mod => 7, BinaryOp.Pow => 10,
        _ => 0,
    };

    private const int UnaryLevel = 8;
    private const int Atom = 100;

    private static int Level(Expr expr) => expr switch
    {
        BinaryExpr b => Precedence(b.Op),
        UnaryExpr => UnaryLevel,
        NumberExpr n when n.Value < 0 || double.IsNegative(n.Value) || double.IsNegativeInfinity(n.Value) => UnaryLevel,
        NumberExpr n when double.IsNaN(n.Value) => Precedence(BinaryOp.Div),
        IfExpr => 0,
        _ => Atom,
    };

    private static bool IsPrefix(Expr expr) => expr is NameExpr or IndexExpr or CallExpr or MethodCallExpr or ParenExpr
        || expr is CastExpr { Inner: CallExpr or MethodCallExpr or VarargExpr };

    private void WritePrefix(Expr expr)
    {
        if (IsPrefix(expr)) WriteExpr(expr, Atom);
        else
        {
            _out.Append('(');
            WriteExpr(expr, 0);
            _out.Append(')');
        }
    }

    private void WriteExpr(Expr expr, int required)
    {
        var level = Level(expr);
        if (level < required)
        {
            _out.Append('(');
            WriteExpr(expr, 0);
            _out.Append(')');
            return;
        }
        switch (expr)
        {
            case NilExpr: _out.Append("nil"); break;
            case BoolExpr b: _out.Append(b.Value ? "true" : "false"); break;
            case NumberExpr n: _out.Append(LuaNumber.ToSourceLiteral(n.Value)); break;
            case StringExpr s: _out.Append(s.Value.ToLiteral()); break;
            case VarargExpr: _out.Append("..."); break;
            case NameExpr name: _out.Append(name.Symbol is { } symbol ? NameOf(symbol) : name.Name); break;
            case IndexExpr index:
                WritePrefix(index.Target);
                if (index.Key is StringExpr key && IsIdentifier(key.Value)) _out.Append('.').Append(key.Value.ToLatin1());
                else
                {
                    _out.Append('[');
                    WriteExpr(index.Key, 0);
                    _out.Append(']');
                }
                break;
            case CallExpr call:
                WritePrefix(call.Function);
                _out.Append('(');
                WriteList(call.Arguments);
                _out.Append(')');
                break;
            case MethodCallExpr call:
                WritePrefix(call.Target);
                _out.Append(':').Append(call.Method).Append('(');
                WriteList(call.Arguments);
                _out.Append(')');
                break;
            case ParenExpr paren:
                _out.Append('(');
                WriteExpr(paren.Inner, 0);
                _out.Append(')');
                break;
            case CastExpr cast:
                if (cast.Inner is CallExpr or MethodCallExpr or VarargExpr)
                {
                    _out.Append('(');
                    WriteExpr(cast.Inner, 0);
                    _out.Append(')');
                }
                else WriteExpr(cast.Inner, required);
                break;
            case BinaryExpr binary:
            {
                var precedence = Precedence(binary.Op);
                var rightAssociative = binary.Op is BinaryOp.Pow or BinaryOp.Concat;
                WriteExpr(binary.Left, rightAssociative ? precedence + 1 : precedence);
                _out.Append(' ').Append(OperatorText(binary.Op)).Append(' ');
                WriteExpr(binary.Right, rightAssociative ? precedence : precedence + 1);
                break;
            }
            case UnaryExpr unary:
            {
                _out.Append(unary.Op switch { UnaryOp.Neg => "-", UnaryOp.Not => "not ", _ => "#" });
                var start = _out.Length;
                WriteExpr(unary.Operand, UnaryLevel);
                if (unary.Op == UnaryOp.Neg && _out.Length > start && _out[start] == '-') _out.Insert(start, ' ');
                break;
            }
            case IfExpr branch:
                for (var i = 0; i < branch.Clauses.Count; i++)
                {
                    _out.Append(i == 0 ? "if " : " elseif ");
                    WriteExpr(branch.Clauses[i].Condition, 0);
                    _out.Append(" then ");
                    WriteExpr(branch.Clauses[i].Value, 0);
                }
                _out.Append(" else ");
                WriteExpr(branch.Else, 0);
                break;
            case InterpolatedStringExpr interpolated:
                _out.Append('`');
                for (var i = 0; i < interpolated.Segments.Count; i++)
                {
                    var literal = interpolated.Segments[i].ToLiteral();
                    _out.Append(literal[1..^1].Replace("`", "\\`", StringComparison.Ordinal).Replace("{", "\\{", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal));
                    if (i < interpolated.Parts.Count)
                    {
                        _out.Append('{');
                        WriteExpr(interpolated.Parts[i], 0);
                        _out.Append('}');
                    }
                }
                _out.Append('`');
                break;
            case FunctionExpr function:
                _out.Append("function");
                WriteFunctionTail(function.Body);
                break;
            case TableExpr table: WriteTable(table); break;
            default: throw new InvalidOperationException($"Unprintable expression {expr.GetType().Name}.");
        }
    }

    private static bool Compact(Expr expr) => expr is NilExpr or BoolExpr or NumberExpr or StringExpr { Value.Length: < 40 } or NameExpr or VarargExpr
        || expr is IndexExpr { Target: NameExpr, Key: StringExpr or NumberExpr };

    private void WriteTable(TableExpr table)
    {
        if (table.Fields.Count == 0) { _out.Append("{}"); return; }
        var inline = table.Fields.Count <= 6 && table.Fields.All(f => Compact(f.Value) && (f.Key is null || Compact(f.Key)));
        if (inline)
        {
            _out.Append('{');
            for (var i = 0; i < table.Fields.Count; i++)
            {
                if (i > 0) _out.Append(", ");
                WriteField(table.Fields[i]);
            }
            _out.Append('}');
            return;
        }
        _out.Append("{\n");
        _depth++;
        foreach (var field in table.Fields)
        {
            BeginLine();
            WriteField(field);
            _out.Append(",\n");
        }
        _depth--;
        BeginLine();
        _out.Append('}');
    }

    private void WriteField(TableField field)
    {
        switch (field.Kind)
        {
            case TableFieldKind.Positional:
                WriteExpr(field.Value, 0);
                break;
            case TableFieldKind.Named when field.Key is StringExpr key && IsIdentifier(key.Value):
                _out.Append(key.Value.ToLatin1()).Append(" = ");
                WriteExpr(field.Value, 0);
                break;
            default:
                _out.Append('[');
                WriteExpr(field.Key!, 0);
                _out.Append("] = ");
                WriteExpr(field.Value, 0);
                break;
        }
    }
}
