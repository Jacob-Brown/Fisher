namespace Fable.Luau.Syntax;

/// <summary>
/// Luau parser with lexical binding performed during the parse. Every declaration gets its own <see cref="Symbol"/>; a name
/// resolves to the most recent visible declaration, so later parameters with a repeated name shadow earlier ones exactly
/// as Luau binds them. Type syntax is parsed for its extent and discarded.
/// </summary>
public sealed class Parser
{
    private readonly string _text;
    private readonly List<Token> _tokens;
    private int _index;
    private int _symbolIds;
    private int _functionIds;
    private int _depth;
    private readonly WorkBudget? _budget;
    private readonly List<Symbol> _scope = [];
    private readonly List<(FunctionBody Body, int ScopeBase)> _functions = [];

    private Parser(string text, WorkBudget? budget)
    {
        _text = text;
        _budget = budget;
        _tokens = Lexer.Tokenize(text, budget);
    }

    public static Chunk Parse(string text, int maxBytes = 64 * 1024 * 1024, WorkBudget? budget = null)
    {
        if (text.Length > maxBytes) throw new AnalysisException("INPUT_SIZE", $"Input exceeds the {maxBytes / (1024 * 1024)} MiB parser limit.");
        budget?.Check();
        var parser = new Parser(text, budget);
        var main = new FunctionBody { IsVararg = true, Name = "main", Id = parser._functionIds++ };
        main.Span = new(0, text.Length);
        parser._functions.Add((main, 0));
        main.Body = parser.ParseBlock();
        parser.Expect(TokenKind.EndOfFile, "end of input");
        var pending = new Stack<(Node Node, int Depth)>();
        pending.Push((main, 0));
        while (pending.TryPop(out var item))
        {
            budget?.Tick();
            if (item.Depth > 256) throw new AnalysisException("LUA_NESTING", "Syntax tree depth exceeds the supported depth of 256.", item.Node.Span.Start);
            foreach (var child in SyntaxTraversal.Children(item.Node)) pending.Push((child, item.Depth + 1));
        }
        return new Chunk(main, text, parser._symbolIds, parser._functionIds);
    }

    // ---- token helpers -------------------------------------------------------------------------------------------

    private Token Current => _tokens[_index];
    private Token PeekToken(int ahead = 1) => _tokens[Math.Min(_index + ahead, _tokens.Count - 1)];
    private TokenKind Kind => _tokens[_index].Kind;
    private int PreviousEnd => _index > 0 ? _tokens[_index - 1].End : 0;

    private Token Advance()
    {
        _budget?.Tick();
        return _tokens[_index < _tokens.Count - 1 ? _index++ : _index];
    }

    private DepthScope Enter()
    {
        _budget?.Check();
        if (++_depth > 256) throw new AnalysisException("LUA_NESTING", "Syntax nesting exceeds the supported depth of 256.", Current.Start);
        return new(this);
    }

    private readonly struct DepthScope(Parser parser) : IDisposable
    {
        public void Dispose() => parser._depth--;
    }

    private bool Accept(TokenKind kind)
    {
        if (Kind != kind) return false;
        Advance();
        return true;
    }

    private Token Expect(TokenKind kind, string what)
    {
        if (Kind != kind) throw Error($"{what} expected near {Describe(Current)}");
        return Advance();
    }

    private bool IsName(string name) => Kind == TokenKind.Name && Current.Name == name;

    private string ExpectName()
    {
        if (Kind != TokenKind.Name) throw Error($"name expected near {Describe(Current)}");
        return Advance().Name!;
    }

    private string Describe(Token token) => token.Kind == TokenKind.EndOfFile ? "end of input" : $"'{_text.Substring(token.Start, Math.Min(token.End - token.Start, 24))}'";

    private AnalysisException Error(string message) =>
        new("LUA_PARSE", $"{SourcePosition.Describe(_text, Current.Start)}: {message}", Current.Start);

    private T Spanned<T>(T node, int start) where T : Node
    {
        node.Span = new(start, PreviousEnd);
        return node;
    }

    // ---- scopes --------------------------------------------------------------------------------------------------

    private FunctionBody CurrentFunction => _functions[^1].Body;

    private Symbol Declare(string name, int at, bool isConst = false)
    {
        var symbol = new Symbol(name, _symbolIds++, isConst) { Owner = CurrentFunction, Declaration = new(at, at + name.Length) };
        _scope.Add(symbol);
        return symbol;
    }

    private Symbol? Resolve(string name)
    {
        for (var i = _scope.Count - 1; i >= 0; i--)
        {
            var symbol = _scope[i];
            if (symbol.Name != name) continue;
            if (!ReferenceEquals(symbol.Owner, CurrentFunction))
            {
                symbol.Captured = true;
                for (var f = _functions.Count - 1; f >= 0 && !ReferenceEquals(_functions[f].Body, symbol.Owner); f--)
                    if (!_functions[f].Body.Captures.Contains(symbol)) _functions[f].Body.Captures.Add(symbol);
            }
            return symbol;
        }
        return null;
    }

    private int OpenScope() => _scope.Count;
    private void CloseScope(int mark) => _scope.RemoveRange(mark, _scope.Count - mark);

    // ---- statements ----------------------------------------------------------------------------------------------

    private static bool BlockEnds(TokenKind kind) => kind is TokenKind.EndOfFile or TokenKind.End or TokenKind.Else or TokenKind.ElseIf or TokenKind.Until;

    private Block ParseBlock()
    {
        using var nesting = Enter();
        var start = Current.Start;
        var block = new Block();
        while (!BlockEnds(Kind))
        {
            if (Accept(TokenKind.Semicolon)) continue;
            var statement = ParseStatement();
            block.Statements.Add(statement);
            if (statement is ReturnStmt or BreakStmt or ContinueStmt)
            {
                Accept(TokenKind.Semicolon);
                if (statement is ReturnStmt && !BlockEnds(Kind)) throw Error("'return' must be the last statement of a block");
                if (!BlockEnds(Kind) && statement is not ReturnStmt) throw Error($"'{(statement is BreakStmt ? "break" : "continue")}' must be the last statement of a block");
                break;
            }
        }
        block.Span = new(start, PreviousEnd);
        return block;
    }

    private Block ParseScopedBlock()
    {
        var mark = OpenScope();
        var block = ParseBlock();
        CloseScope(mark);
        return block;
    }

    private Stmt ParseStatement()
    {
        var start = Current.Start;
        switch (Kind)
        {
            case TokenKind.If: return Spanned(ParseIf(), start);
            case TokenKind.While:
            {
                Advance();
                var condition = ParseExpr();
                Expect(TokenKind.Do, "'do'");
                var body = ParseScopedBlock();
                Expect(TokenKind.End, "'end'");
                return Spanned(new WhileStmt(condition, body), start);
            }
            case TokenKind.Do:
            {
                Advance();
                var body = ParseScopedBlock();
                Expect(TokenKind.End, "'end'");
                return Spanned(new DoStmt(body), start);
            }
            case TokenKind.For: return Spanned(ParseFor(), start);
            case TokenKind.Repeat:
            {
                Advance();
                var mark = OpenScope();
                var body = ParseBlock();
                Expect(TokenKind.Until, "'until'");
                var condition = ParseExpr();
                CloseScope(mark);
                return Spanned(new RepeatStmt(body, condition), start);
            }
            case TokenKind.Function:
            {
                Advance();
                var nameStart = Current.Start;
                var name = ExpectName();
                Expr target = Spanned(new NameExpr(name, Resolve(name)), nameStart);
                if (target is NameExpr { Symbol: { } local }) local.Reassigned = true;
                var qualified = name;
                var method = false;
                while (Kind is TokenKind.Dot or TokenKind.Colon)
                {
                    method = Kind == TokenKind.Colon;
                    Advance();
                    var keyStart = Current.Start;
                    var key = ExpectName();
                    qualified += (method ? ":" : ".") + key;
                    target = Spanned(new IndexExpr(target, Spanned(new StringExpr(LuaString.FromLatin1(key)), keyStart)), nameStart);
                    if (method) break;
                }
                var body = ParseFunctionBody(start, qualified, method);
                return Spanned(new FunctionStmt(target, body), start);
            }
            case TokenKind.Local:
            {
                Advance();
                if (Accept(TokenKind.Function))
                {
                    var nameStart = Current.Start;
                    var name = ExpectName();
                    var symbol = Declare(name, nameStart);
                    var body = ParseFunctionBody(start, name, false);
                    return Spanned(new LocalFunctionStmt(symbol, body), start);
                }
                return Spanned(ParseLocal(false), start);
            }
            case TokenKind.Return:
            {
                Advance();
                var values = BlockEnds(Kind) || Kind == TokenKind.Semicolon ? [] : ParseExprList();
                return Spanned(new ReturnStmt(values), start);
            }
            case TokenKind.Break: Advance(); return Spanned(new BreakStmt(), start);
            case TokenKind.At:
                // Function attributes (for example @native) carry no semantics the analysis needs.
                while (Accept(TokenKind.At)) ExpectName();
                return ParseStatement();
            case TokenKind.Name:
                if (Current.Name == "continue" && !ContinuesExpression(PeekToken().Kind)) { Advance(); return Spanned(new ContinueStmt(), start); }
                if (Current.Name == "const" && PeekToken().Kind == TokenKind.Name) { Advance(); return Spanned(ParseLocal(true), start); }
                if (Current.Name == "type" && PeekToken().Kind == TokenKind.Name && PeekToken(2).Kind is TokenKind.Assign or TokenKind.Less) { SkipTypeAlias(); return Spanned(new TypeStmt(), start); }
                if (Current.Name == "export" && PeekToken().Kind == TokenKind.Name && PeekToken().Name == "type") { Advance(); SkipTypeAlias(); return Spanned(new TypeStmt(), start); }
                break;
        }
        return ParseExpressionStatement(start);
    }

    private static bool ContinuesExpression(TokenKind next) => next is TokenKind.LParen or TokenKind.Dot or TokenKind.LBracket or TokenKind.Colon
        or TokenKind.Assign or TokenKind.Comma or TokenKind.LBrace or TokenKind.String or TokenKind.DoubleColon
        or TokenKind.PlusAssign or TokenKind.MinusAssign or TokenKind.StarAssign or TokenKind.SlashAssign or TokenKind.DoubleSlashAssign
        or TokenKind.PercentAssign or TokenKind.CaretAssign or TokenKind.ConcatAssign;

    private Stmt ParseExpressionStatement(int start)
    {
        var first = ParseSuffixedExpr();
        if (Kind is TokenKind.Assign or TokenKind.Comma)
        {
            var targets = new List<Expr> { CheckAssignable(first) };
            while (Accept(TokenKind.Comma)) targets.Add(CheckAssignable(ParseSuffixedExpr()));
            Expect(TokenKind.Assign, "'='");
            var values = ParseExprList();
            return Spanned(new AssignStmt(targets, values), start);
        }
        var compound = Kind switch
        {
            TokenKind.PlusAssign => BinaryOp.Add, TokenKind.MinusAssign => BinaryOp.Sub, TokenKind.StarAssign => BinaryOp.Mul,
            TokenKind.SlashAssign => BinaryOp.Div, TokenKind.DoubleSlashAssign => BinaryOp.FloorDiv, TokenKind.PercentAssign => BinaryOp.Mod,
            TokenKind.CaretAssign => BinaryOp.Pow, TokenKind.ConcatAssign => BinaryOp.Concat, _ => (BinaryOp?)null,
        };
        if (compound is { } op)
        {
            Advance();
            var target = CheckAssignable(first);
            var value = ParseExpr();
            return Spanned(new CompoundAssignStmt(op, target, value), start);
        }
        if (first is not (CallExpr or MethodCallExpr)) throw Error("syntax error: expression statement must be a call or an assignment");
        return Spanned(new CallStmt(first), start);
    }

    private Expr CheckAssignable(Expr target)
    {
        switch (target)
        {
            case NameExpr name:
                if (name.Symbol is { } symbol)
                {
                    if (symbol.IsConst) throw new AnalysisException("LUA_PARSE", $"{SourcePosition.Describe(_text, target.Span.Start)}: assignment to const '{symbol.Name}'", target.Span.Start);
                    symbol.Reassigned = true;
                }
                return target;
            case IndexExpr: return target;
            default: throw Error("syntax error: cannot assign to this expression");
        }
    }

    private LocalStmt ParseLocal(bool isConst)
    {
        var names = new List<(string Name, int At)>();
        do
        {
            var at = Current.Start;
            names.Add((ExpectName(), at));
            if (Accept(TokenKind.Colon)) SkipType();
        } while (Accept(TokenKind.Comma));
        var values = Accept(TokenKind.Assign) ? ParseExprList() : [];
        if (isConst && values.Count == 0) throw Error("const declaration requires a value");
        var symbols = names.Select(n => Declare(n.Name, n.At, isConst)).ToList();
        return new LocalStmt(symbols, values, isConst);
    }

    private IfStmt ParseIf()
    {
        var clauses = new List<(Expr, Block)>();
        Block? otherwise = null;
        Advance();
        var condition = ParseExpr();
        Expect(TokenKind.Then, "'then'");
        clauses.Add((condition, ParseScopedBlock()));
        while (true)
        {
            if (Accept(TokenKind.ElseIf))
            {
                var next = ParseExpr();
                Expect(TokenKind.Then, "'then'");
                clauses.Add((next, ParseScopedBlock()));
                continue;
            }
            if (Accept(TokenKind.Else)) otherwise = ParseScopedBlock();
            Expect(TokenKind.End, "'end'");
            return new IfStmt(clauses, otherwise);
        }
    }

    private Stmt ParseFor()
    {
        Advance();
        var firstAt = Current.Start;
        var first = ExpectName();
        if (Accept(TokenKind.Colon)) SkipType();
        if (Accept(TokenKind.Assign))
        {
            var from = ParseExpr();
            Expect(TokenKind.Comma, "','");
            var limit = ParseExpr();
            var step = Accept(TokenKind.Comma) ? ParseExpr() : null;
            Expect(TokenKind.Do, "'do'");
            var mark = OpenScope();
            var variable = Declare(first, firstAt);
            var body = ParseBlock();
            CloseScope(mark);
            Expect(TokenKind.End, "'end'");
            return new NumericForStmt(variable, from, limit, step, body);
        }
        var names = new List<(string, int)> { (first, firstAt) };
        while (Accept(TokenKind.Comma))
        {
            var at = Current.Start;
            names.Add((ExpectName(), at));
            if (Accept(TokenKind.Colon)) SkipType();
        }
        Expect(TokenKind.In, "'in' or '='");
        var values = ParseExprList();
        Expect(TokenKind.Do, "'do'");
        var scope = OpenScope();
        var variables = names.Select(n => Declare(n.Item1, n.Item2)).ToList();
        var loopBody = ParseBlock();
        CloseScope(scope);
        Expect(TokenKind.End, "'end'");
        return new GenericForStmt(variables, values, loopBody);
    }

    private FunctionBody ParseFunctionBody(int start, string? name, bool method)
    {
        var body = new FunctionBody { Name = name, Parent = CurrentFunction, Id = _functionIds++, IsMethod = method };
        if (Kind == TokenKind.Less) SkipBalanced(TokenKind.Less, TokenKind.Greater);
        Expect(TokenKind.LParen, "'('");
        _functions.Add((body, _scope.Count));
        var mark = OpenScope();
        if (method) body.Parameters.Add(Declare("self", start));
        if (Kind != TokenKind.RParen)
        {
            do
            {
                if (Accept(TokenKind.Ellipsis))
                {
                    body.IsVararg = true;
                    if (Accept(TokenKind.Colon)) SkipType();
                    break;
                }
                var at = Current.Start;
                var parameter = ExpectName();
                if (Accept(TokenKind.Colon)) SkipType();
                body.Parameters.Add(Declare(parameter, at));
            } while (Accept(TokenKind.Comma));
        }
        Expect(TokenKind.RParen, "')'");
        if (Accept(TokenKind.Colon)) SkipType();
        body.Body = ParseBlock();
        Expect(TokenKind.End, "'end'");
        CloseScope(mark);
        _functions.RemoveAt(_functions.Count - 1);
        body.Span = new(start, PreviousEnd);
        return body;
    }

    // ---- expressions ---------------------------------------------------------------------------------------------

    private List<Expr> ParseExprList()
    {
        var list = new List<Expr> { ParseExpr() };
        while (Accept(TokenKind.Comma)) list.Add(ParseExpr());
        return list;
    }

    public Expr ParseExpr() => ParseSubExpr(0);

    private static (int Left, int Right, BinaryOp Op)? BinaryPriority(TokenKind kind) => kind switch
    {
        TokenKind.Plus => (6, 6, BinaryOp.Add), TokenKind.Minus => (6, 6, BinaryOp.Sub),
        TokenKind.Star => (7, 7, BinaryOp.Mul), TokenKind.Slash => (7, 7, BinaryOp.Div),
        TokenKind.DoubleSlash => (7, 7, BinaryOp.FloorDiv), TokenKind.Percent => (7, 7, BinaryOp.Mod),
        TokenKind.Caret => (10, 9, BinaryOp.Pow), TokenKind.Concat => (5, 4, BinaryOp.Concat),
        TokenKind.Equal => (3, 3, BinaryOp.Eq), TokenKind.NotEqual => (3, 3, BinaryOp.Ne),
        TokenKind.Less => (3, 3, BinaryOp.Lt), TokenKind.LessEqual => (3, 3, BinaryOp.Le),
        TokenKind.Greater => (3, 3, BinaryOp.Gt), TokenKind.GreaterEqual => (3, 3, BinaryOp.Ge),
        TokenKind.And => (2, 2, BinaryOp.And), TokenKind.Or => (1, 1, BinaryOp.Or),
        _ => null,
    };

    private const int UnaryPriority = 8;

    private Expr ParseSubExpr(int limit)
    {
        using var nesting = Enter();
        var start = Current.Start;
        Expr left;
        UnaryOp? unary = Kind switch { TokenKind.Not => UnaryOp.Not, TokenKind.Minus => UnaryOp.Neg, TokenKind.Hash => UnaryOp.Len, _ => null };
        if (unary is { } u)
        {
            Advance();
            var operand = ParseSubExpr(UnaryPriority);
            left = Spanned(new UnaryExpr(u, operand), start);
        }
        else left = ParseAssertionExpr();
        while (BinaryPriority(Kind) is { } priority && priority.Left > limit)
        {
            Advance();
            var right = ParseSubExpr(priority.Right);
            left = Spanned(new BinaryExpr(priority.Op, left, right), start);
        }
        return left;
    }

    private Expr ParseAssertionExpr()
    {
        var start = Current.Start;
        var expr = ParseSimpleExpr();
        while (Kind == TokenKind.DoubleColon)
        {
            Advance();
            var typeStart = Current.Start;
            SkipType();
            expr = Spanned(new CastExpr(expr, Spanned(new TypeNode(), typeStart)), start);
        }
        return expr;
    }

    private Expr ParseSimpleExpr()
    {
        var start = Current.Start;
        switch (Kind)
        {
            case TokenKind.Number: return Spanned(new NumberExpr(Advance().Number), start);
            case TokenKind.String: case TokenKind.InterpSimple: return Spanned(new StringExpr(Advance().Value!), start);
            case TokenKind.InterpBegin: return ParseInterpolated(start);
            case TokenKind.Nil: Advance(); return Spanned(new NilExpr(), start);
            case TokenKind.True: Advance(); return Spanned(new BoolExpr(true), start);
            case TokenKind.False: Advance(); return Spanned(new BoolExpr(false), start);
            case TokenKind.Ellipsis:
                if (!CurrentFunction.IsVararg) throw Error("cannot use '...' outside a vararg function");
                Advance();
                return Spanned(new VarargExpr(), start);
            case TokenKind.Function:
                Advance();
                return Spanned(new FunctionExpr(ParseFunctionBody(start, null, false)), start);
            case TokenKind.LBrace: return ParseTable();
            case TokenKind.If: return ParseIfExpr();
            default: return ParseSuffixedExpr();
        }
    }

    private Expr ParseInterpolated(int start)
    {
        var segments = new List<LuaString> { Advance().Value! };
        var parts = new List<Expr>();
        while (true)
        {
            parts.Add(ParseExpr());
            if (Kind is TokenKind.InterpMid) { segments.Add(Advance().Value!); continue; }
            if (Kind is TokenKind.InterpEnd) { segments.Add(Advance().Value!); break; }
            throw Error("malformed interpolated string");
        }
        return Spanned(new InterpolatedStringExpr(segments, parts), start);
    }

    private Expr ParseIfExpr()
    {
        var start = Current.Start;
        Advance();
        var clauses = new List<(Expr, Expr)>();
        var condition = ParseExpr();
        Expect(TokenKind.Then, "'then'");
        clauses.Add((condition, ParseExpr()));
        while (Accept(TokenKind.ElseIf))
        {
            var next = ParseExpr();
            Expect(TokenKind.Then, "'then'");
            clauses.Add((next, ParseExpr()));
        }
        Expect(TokenKind.Else, "'else'");
        var otherwise = ParseExpr();
        return Spanned(new IfExpr(clauses, otherwise), start);
    }

    private Expr ParsePrimaryExpr()
    {
        var start = Current.Start;
        if (Kind == TokenKind.Name)
        {
            var name = Advance().Name!;
            return Spanned(new NameExpr(name, Resolve(name)), start);
        }
        if (Accept(TokenKind.LParen))
        {
            var inner = ParseExpr();
            Expect(TokenKind.RParen, "')'");
            return Spanned(new ParenExpr(inner), start);
        }
        throw Error($"unexpected symbol near {Describe(Current)}");
    }

    private Expr ParseSuffixedExpr()
    {
        var start = Current.Start;
        var expr = ParsePrimaryExpr();
        while (true)
        {
            switch (Kind)
            {
                case TokenKind.Dot:
                {
                    Advance();
                    var keyStart = Current.Start;
                    var key = ExpectName();
                    expr = Spanned(new IndexExpr(expr, Spanned(new StringExpr(LuaString.FromLatin1(key)), keyStart)), start);
                    break;
                }
                case TokenKind.LBracket:
                {
                    Advance();
                    var key = ParseExpr();
                    Expect(TokenKind.RBracket, "']'");
                    expr = Spanned(new IndexExpr(expr, key), start);
                    break;
                }
                case TokenKind.Colon:
                {
                    Advance();
                    var method = ExpectName();
                    var args = ParseCallArguments();
                    expr = Spanned(new MethodCallExpr(expr, method, args), start);
                    break;
                }
                case TokenKind.LParen: case TokenKind.String: case TokenKind.LBrace:
                    expr = Spanned(new CallExpr(expr, ParseCallArguments()), start);
                    break;
                default:
                    return expr;
            }
        }
    }

    private List<Expr> ParseCallArguments()
    {
        var start = Current.Start;
        switch (Kind)
        {
            case TokenKind.String: return [Spanned(new StringExpr(Advance().Value!), start)];
            case TokenKind.LBrace: return [ParseTable()];
            case TokenKind.LParen:
                Advance();
                if (Accept(TokenKind.RParen)) return [];
                var list = ParseExprList();
                Expect(TokenKind.RParen, "')'");
                return list;
            default: throw Error("function arguments expected");
        }
    }

    private Expr ParseTable()
    {
        var start = Current.Start;
        Expect(TokenKind.LBrace, "'{'");
        var fields = new List<TableField>();
        while (Kind != TokenKind.RBrace)
        {
            var fieldStart = Current.Start;
            if (Accept(TokenKind.LBracket))
            {
                var key = ParseExpr();
                Expect(TokenKind.RBracket, "']'");
                Expect(TokenKind.Assign, "'='");
                fields.Add(Spanned(new TableField(TableFieldKind.Keyed, key, ParseExpr()), fieldStart));
            }
            else if (Kind == TokenKind.Name && PeekToken().Kind == TokenKind.Assign)
            {
                var name = Advance().Name!;
                var key = Spanned(new StringExpr(LuaString.FromLatin1(name)), fieldStart);
                Advance();
                fields.Add(Spanned(new TableField(TableFieldKind.Named, key, ParseExpr()), fieldStart));
            }
            else fields.Add(Spanned(new TableField(TableFieldKind.Positional, null, ParseExpr()), fieldStart));
            if (!Accept(TokenKind.Comma) && !Accept(TokenKind.Semicolon)) break;
        }
        Expect(TokenKind.RBrace, "'}'");
        return Spanned(new TableExpr(fields), start);
    }

    // ---- types (extent only) -------------------------------------------------------------------------------------

    private void SkipTypeAlias()
    {
        Advance(); // 'type'
        ExpectName();
        if (Kind == TokenKind.Less) SkipBalanced(TokenKind.Less, TokenKind.Greater);
        Expect(TokenKind.Assign, "'='");
        SkipType();
    }

    private void SkipBalanced(TokenKind open, TokenKind close)
    {
        var depth = 0;
        do
        {
            if (Kind == TokenKind.EndOfFile) throw Error("unbalanced type syntax");
            if (Kind == open) depth++;
            else if (Kind == close) depth--;
            Advance();
        } while (depth > 0);
    }

    private void SkipType()
    {
        using var nesting = Enter();
        if (Kind is TokenKind.Pipe or TokenKind.Ampersand) Advance();
        SkipSuffixedType();
        while (Kind is TokenKind.Pipe or TokenKind.Ampersand)
        {
            Advance();
            SkipSuffixedType();
        }
    }

    private void SkipSuffixedType()
    {
        SkipSimpleType();
        while (Kind == TokenKind.Question) Advance();
    }

    private void SkipSimpleType()
    {
        switch (Kind)
        {
            case TokenKind.Nil: case TokenKind.True: case TokenKind.False: case TokenKind.String: case TokenKind.InterpSimple:
                Advance();
                return;
            case TokenKind.Name:
                if (Current.Name == "typeof" && PeekToken().Kind == TokenKind.LParen)
                {
                    Advance();
                    SkipBalanced(TokenKind.LParen, TokenKind.RParen);
                    return;
                }
                Advance();
                if (Kind == TokenKind.Dot) { Advance(); ExpectName(); }
                if (Kind == TokenKind.Less) SkipBalanced(TokenKind.Less, TokenKind.Greater);
                else if (Kind == TokenKind.Ellipsis) Advance();
                return;
            case TokenKind.LBrace:
                SkipBalanced(TokenKind.LBrace, TokenKind.RBrace);
                return;
            case TokenKind.Less:
                SkipBalanced(TokenKind.Less, TokenKind.Greater);
                SkipParenthesisedTypes();
                Expect(TokenKind.Arrow, "'->'");
                SkipType();
                return;
            case TokenKind.LParen:
                SkipParenthesisedTypes();
                if (Accept(TokenKind.Arrow)) SkipType();
                return;
            case TokenKind.Ellipsis:
                Advance();
                SkipType();
                return;
            default:
                throw Error($"type expected near {Describe(Current)}");
        }
    }

    private void SkipParenthesisedTypes()
    {
        Expect(TokenKind.LParen, "'('");
        if (Accept(TokenKind.RParen)) return;
        do
        {
            if (Kind == TokenKind.Name && PeekToken().Kind == TokenKind.Colon) { Advance(); Advance(); }
            SkipType();
        } while (Accept(TokenKind.Comma));
        Expect(TokenKind.RParen, "')'");
    }
}
