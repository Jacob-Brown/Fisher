using System.Text;
using Fable.Luau;
using Fable.Luau.Syntax;
using Fable.Roblox;

using LuaBlock = Fable.Luau.Syntax.Block;

namespace Fable.Decompiler;

/// <summary>
/// Names variables from evidence in the program itself: names it assigns, where a value comes from, where it goes, and the types
/// and parameter names of the Roblox API it calls. A variable without evidence keeps a neutral name.
/// </summary>
internal static class Naming
{
    private static readonly HashSet<string> Reserved = ["and", "break", "do", "else", "elseif", "end", "false", "for", "function", "if", "in", "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while", "continue", "type", "export"];
    /// <summary>Library names; a local called "string" would compile but mislead the reader.</summary>
    private static readonly HashSet<string> Libraries = ["string", "table", "math", "os", "io", "debug", "coroutine", "bit32", "utf8", "buffer", "vector", "task", "game", "workspace", "script", "shared", "print", "warn", "error", "assert", "typeof", "next", "pairs", "ipairs", "select", "unpack", "pcall", "xpcall", "require", "tostring", "tonumber", "time", "tick", "wait", "delay", "spawn", "_G"];

    /// <summary>Strength of the evidence. What the program calls a thing beats how it was made, which beats how it is used, which beats its type.</summary>
    private enum Weight { Type = 1, Used, Made, Told }

    public static void Apply(FunctionBody main)
    {
        var evidence = new Dictionary<Symbol, (string Name, Weight Weight)>();
        var types = new Dictionary<Symbol, string>(); var api = new ApiTypes(types);
        var parameters = new HashSet<Symbol>(); var globals = new HashSet<string>(Reserved.Concat(Libraries));
        var used = new HashSet<Symbol>(); var bodies = new Dictionary<Symbol, FunctionBody>();
        var made = new Dictionary<Symbol, Created>(); var classes = new HashSet<Symbol>();
        void Hint(Symbol? symbol, string? name, Weight weight) { if (symbol is not null && name is not null && Clean(name) is { } clean && (!evidence.TryGetValue(symbol, out var old) || old.Weight < weight)) evidence[symbol] = (clean, weight); }
        string? Known(Symbol symbol) => evidence.TryGetValue(symbol, out var e) ? e.Name : null;
        static Symbol? Of(Expr e) => e is NameExpr { Symbol: { } symbol } ? symbol : null;

        var nodes = SyntaxTraversal.Descendants(main).ToArray();
        foreach (var node in nodes)
            switch (node)
            {
                case FunctionBody f: parameters.UnionWith(f.Parameters); break;
                case LocalFunctionStmt f: bodies[f.Name] = f.Body; break;
                case NameExpr { Symbol: null } global: globals.Add(global.Name); break;
                case NameExpr { Symbol: { } symbol }: used.Add(symbol); break;
                case LocalStmt { Names: [var name], Values: [CallExpr { Function: IndexExpr { Target: NameExpr { Symbol: null, Name: "Instance" } }, Arguments: [StringExpr type, ..] }] }: made[name] = new(type.Value.ToLatin1()); break;
                // Class.__index = Class
                case AssignStmt { Targets: [IndexExpr { Target: NameExpr { Symbol: { } table }, Key: StringExpr key }], Values: [NameExpr { Symbol: { } same }] } when table == same && key.Value.ToLatin1() == "__index": classes.Add(table); break;
            }

        string? Read(Expr value)
        {
            switch (value)
            {
                case NameExpr { Symbol: { } s }: return Known(s);
                case ParenExpr e: return Read(e.Inner);
                case BinaryExpr { Op: BinaryOp.And } e: return Read(e.Right);
                case BinaryExpr { Op: BinaryOp.Or } e: return Read(e.Left) ?? Read(e.Right);
                case BinaryExpr { Op: BinaryOp.Concat }: return "text";
                case BinaryExpr { Op: BinaryOp.Sub, Left: CallExpr { Function: var now }, Right: NameExpr { Symbol: { } start } } when SyntaxTraversal.Path(now) is "os.clock" or "os.time" or "tick" or "time": Hint(start, "startTime", Weight.Told); return "elapsed";
                case UnaryExpr { Op: UnaryOp.Len } e: return Read(e.Operand) is { } of && of != "list" ? of + "Length" : null;
                case IndexExpr { Key: StringExpr key }: return key.Value.ToLatin1();
                // An element is named after its list.
                case IndexExpr { Target: NameExpr { Symbol: { } list } }: return Known(list) is { } many ? Singular(many) : null;
                case TableExpr { Fields.Count: > 1 } table when table.Fields.All(f => f.Kind == TableFieldKind.Named && f.Value is FunctionExpr): return "handlers";
                // A function called getX returns an x.
                case CallExpr { Function: NameExpr { Symbol: { } s } }: return Known(s) is ['g', 'e', 't', var capital, ..] name && char.IsAsciiLetterUpper(capital) ? name[3..] : null;
                case CallExpr { Function: NameExpr { Symbol: null, Name: "require" }, Arguments: [var module] }: return Read(module);
                case CallExpr { Function: NameExpr { Symbol: null, Name: "setmetatable" }, Arguments: [_, NameExpr { Symbol: { } table }] } when classes.Contains(table): return "self";
                case CallExpr { Function: NameExpr { Symbol: null, Name: var function } }: return function switch { "tonumber" => "number", "tostring" => "text", "type" or "typeof" => "typeName", "tick" or "time" => "now", _ => null };
                case CallExpr { Function: IndexExpr { Target: NameExpr { Symbol: null, Name: "Instance" } }, Arguments: [StringExpr type, ..] }: return type.Value.ToLatin1();
                case CallExpr { Function: IndexExpr { Target: NameExpr { Symbol: null, Name: var library }, Key: StringExpr member } } call:
                    return char.IsAsciiLetterUpper(library[0]) ? library : Result(library, member.Value.ToLatin1(), call.Arguments);
                case MethodCallExpr call:
                {
                    var argument = call.Arguments is [StringExpr text, ..] ? text.Value.ToLatin1() : null;
                    var function = api.Function(call);
                    if (call.Method.EndsWith("Service", StringComparison.Ordinal) && argument is not null && ApiData.Classes.ContainsKey(argument)) return "$" + argument;
                    // Lookups are named after what they look for.
                    if (argument is not null && (function?.Returns is ['@', ..] or "Variant" or null) && (call.Method.StartsWith("Find", StringComparison.Ordinal) || call.Method.StartsWith("WaitFor", StringComparison.Ordinal) || call.Method.StartsWith("Get", StringComparison.Ordinal))) return argument;
                    if (call.Method == "Clone") return Read(call.Target) is { } original ? original + "Clone" : null;
                    if (call.Method == "Wait" && api.Event(call.Target) is { Parameters: [var first, ..] }) return first.Name;
                    if (call.Method is "Connect" or "Once") return "connection";
                    if (function is null && Result("string", call.Method, []) is { } part) return part;
                    if (call.Method.StartsWith("Get", StringComparison.Ordinal) && call.Method.Length > 3) return call.Method[3..];
                    if (function?.Returns is ['@', .. var type] && type != "Instance") return type;
                    return function is { Returns: { Length: > 0 } returned } && char.IsAsciiLetterUpper(returned[0]) && returned is not ("Variant" or "Dictionary" or "Array" or "Instances" or "Tuple" or "Objects") ? returned : null;
                }
            }
            return null;
        }

        void Learn(Symbol symbol, Expr value)
        {
            Hint(symbol, Read(value), Weight.Made);
            if (value is UnaryExpr { Op: UnaryOp.Len }) Hint(symbol, "count", Weight.Type);
            if (api.Of(value) is { } type) types.TryAdd(symbol, type);
        }

        // Each round can use the names and types the previous one found.
        for (var round = 0; round < 4; round++)
            foreach (var node in nodes)
                switch (node)
                {
                    case LocalStmt l:
                        for (var i = 0; i < l.Values.Count && i < l.Names.Count; i++) Learn(l.Names[i], l.Values[i]);
                        // Every capture of a pattern is a match.
                        if (l.Names.Count > 1 && l.Values is [var only] && Read(only) == "match") foreach (var name in l.Names) Hint(name, "match", Weight.Made);
                        if (l.Names.Count == 2 && l.Values is [CallExpr { Function: NameExpr { Symbol: null, Name: "pcall" or "xpcall" } }]) { Hint(l.Names[0], "success", Weight.Told); Hint(l.Names[1], "result", Weight.Told); }
                        break;
                    case NumericForStmt l:
                        if (Of(l.Limit) is { } limit && parameters.Contains(limit)) Hint(limit, "count", Weight.Used);
                        types.TryAdd(l.Variable, "number");
                        break;
                    case GenericForStmt l:
                    {
                        var over = l.Values is [CallExpr { Function: NameExpr { Name: "pairs" or "ipairs" }, Arguments: [var inner] }] ? inner : l.Values[0];
                        var many = Read(over); var item = l.Variables.Count > 1 ? l.Variables[1] : null;
                        if (l.Values is [CallExpr { Function: NameExpr { Name: "ipairs" } }]) Hint(l.Variables[0], "i", Weight.Told); else if (item is not null) Hint(l.Variables[0], api.Of(over) is ['[', ..] ? "i" : "key", Weight.Told);
                        if (many is not null) Hint(item, Singular(many), Weight.Made);
                        Hint(item, "value", Weight.Type);
                        if (item is not null && api.Of(over) is ['[', .. var element, ']']) types.TryAdd(item, element);
                        break;
                    }
                    case AssignStmt { Targets: [IndexExpr { Target: var owner, Key: StringExpr key }], Values: [var value] }:
                    {
                        var name = key.Value.ToLatin1();
                        if (Of(owner) is { } instance && made.TryGetValue(instance, out var created))
                        {
                            if (name == "Name" && value is StringExpr label) Hint(instance, label.Value.ToLatin1(), Weight.Told);
                            if (name == "Text" && value is StringExpr caption) created.Text = caption.Value.ToLatin1();
                            if (name == "Parent") created.Parent = Of(value);
                        }
                        // What a property receives is that property.
                        if (Of(value) is { } source) { Hint(source, name, Weight.Used); if (api.Of(owner) is ['@', .. var type] && ApiData.Classes.GetValueOrDefault(type)?.Find(name) is { } property) types.TryAdd(source, property.Category == 'C' ? "@" + property.Type : property.Type); }
                        if (value is FunctionExpr { Body.Parameters: [var self, ..] } method && Of(owner) is { } holder && classes.Contains(holder) && SyntaxTraversal.Descendants(method.Body).Any(n => n is IndexExpr { Target: NameExpr { Symbol: { } s } } && s == self || n is MethodCallExpr { Target: NameExpr { Symbol: { } m } } && m == self)) Hint(self, "self", Weight.Told);
                        break;
                    }
                    case AssignStmt { Targets: [IndexExpr { Target: NameExpr { Symbol: { } list }, Key: BinaryExpr { Op: BinaryOp.Add, Left: UnaryExpr { Op: UnaryOp.Len, Operand: NameExpr { Symbol: { } same } } } }], Values: [var added] } when list == same: Hint(list, Plural(Read(added)), Weight.Used); break;
                    case CallExpr { Function: IndexExpr { Target: NameExpr { Symbol: null, Name: "table" }, Key: StringExpr insert }, Arguments: [NameExpr { Symbol: { } list }, .., var added] } when insert.Value.ToLatin1() == "insert": Hint(list, Plural(Read(added)), Weight.Used); break;
                    case AssignStmt { Targets: [IndexExpr { Target: NameExpr { Symbol: { } list }, Key: NameExpr { Symbol: { } index } }] } when types.GetValueOrDefault(index) == "number": Hint(list, "list", Weight.Type); break;
                    case AssignStmt { Targets: [NameExpr { Symbol: { } target }], Values: [var value] }: Learn(target, value); break;
                    case CompoundAssignStmt { Op: BinaryOp.Add, Target: NameExpr { Symbol: { } sum }, Value: var step }: Hint(sum, step is NumberExpr { Value: 1 } ? "count" : "total", Weight.Type); break;
                    case CompoundAssignStmt { Op: BinaryOp.Concat, Target: NameExpr { Symbol: { } text } }: Hint(text, "text", Weight.Type); break;
                    // if x > best then best = x end
                    case IfStmt { Else: null, Clauses: [(BinaryExpr { Op: BinaryOp.Gt or BinaryOp.Lt } test, { Statements: [AssignStmt { Targets: [NameExpr { Symbol: { } best }], Values: [var candidate] }] })] } when (Of(test.Left) == best || Of(test.Right) == best) && Read(candidate) is { } what && !what.StartsWith("max") && !what.StartsWith("min"):
                        Hint(best, ((Of(test.Right) == best) == (test.Op == BinaryOp.Gt) ? "max" : "min") + Upper(what), Weight.Told); break;
                    case TableField { Kind: TableFieldKind.Named, Key: StringExpr key, Value: NameExpr { Symbol: { } field } }: Hint(field, key.Value.ToLatin1(), Weight.Told); break;
                    case MethodCallExpr call:
                    {
                        if (call.Method is "Connect" or "Once" or "ConnectParallel" && call.Arguments is [var handler] && call.Target is IndexExpr { Key: StringExpr signal })
                        {
                            Hint(Of(handler), "on" + Upper(signal.Value.ToLatin1()), Weight.Told);
                            if (((handler as FunctionExpr)?.Body ?? (Of(handler) is { } s ? bodies.GetValueOrDefault(s) : null)) is { } body && api.Event(call.Target) is { } raised)
                                for (var i = 0; i < raised.Parameters.Length && i < body.Parameters.Count; i++) { Hint(body.Parameters[i], raised.Parameters[i].Name, Weight.Told); types.TryAdd(body.Parameters[i], raised.Parameters[i].Type); }
                        }
                        // What a function of the API receives is what the API calls that parameter.
                        else if (api.Function(call) is { } function)
                            for (var i = 0; i < call.Arguments.Count && i < function.Parameters.Length; i++) if (Of(call.Arguments[i]) is { } given) { Hint(given, function.Parameters[i].Name, Weight.Used); if (function.Parameters[i].Type is not ("Variant" or "")) types.TryAdd(given, function.Parameters[i].Type); }
                        break;
                    }
                    case CallExpr { Function: NameExpr { Symbol: { } called } } when parameters.Contains(called): Hint(called, "callback", Weight.Used); break;
                    case CallExpr { Function: NameExpr { Symbol: null, Name: "tonumber" }, Arguments: [NameExpr { Symbol: { } p }, ..] } when parameters.Contains(p): Hint(p, "value", Weight.Type); break;
                    case BinaryExpr { Op: BinaryOp.Concat } e: foreach (var side in new[] { e.Left, e.Right }) if (Of(side) is { } p && parameters.Contains(p)) Hint(p, "text", Weight.Type); break;
                    case LocalFunctionStmt f: Hint(f.Name, Purpose(f.Body), Weight.Made); break;
                }

        string? Purpose(FunctionBody body)
        {
            // It returns one kind of thing.
            var results = SyntaxTraversal.Descendants(body.Body, false).OfType<ReturnStmt>().Where(r => r.Values is not ([] or [NilExpr])).Select(r => r.Values is [var only] ? Read(only) : null).ToArray();
            if (results.Length > 0) return results[0] is { Length: > 2 } result && results.All(r => r == result) && !Vague.Contains(result) ? "get" + Upper(result.TrimStart('$')) : null;
            // It does one thing.
            return body.Body.Statements switch
            {
                [AssignStmt { Targets: [IndexExpr { Key: StringExpr key }] }] => "set" + Upper(key.Value.ToLatin1()),
                [AssignStmt { Targets: [IndexExpr { Target: NameExpr { Symbol: { } list }, Key: BinaryExpr }] }] when Known(list) is { } many => "add" + Upper(Singular(many) ?? many),
                [CallStmt { Call: MethodCallExpr { Method: var method, Target: var target } }] when Read(target) is { } on => method + Upper(on.TrimStart('$')),
                _ => null,
            };
        }

        // A parameter that every caller fills with the same kind of thing is that thing.
        foreach (var calls in nodes.OfType<CallExpr>().Where(c => Of(c.Function) is { } s && bodies.ContainsKey(s)).GroupBy(c => Of(c.Function)!))
            for (var i = 0; i < bodies[calls.Key].Parameters.Count; i++)
                if (calls.Select(c => i < c.Arguments.Count ? Read(c.Arguments[i]) : null).Distinct().ToArray() is [{ } common]) Hint(bodies[calls.Key].Parameters[i], common, Weight.Made);
        // The last resort for a value the API typed.
        foreach (var (symbol, type) in types) Hint(symbol, type switch { ['@', .. var name] when name != "Instance" => name, "Vector3" or "CFrame" or "Color3" or "UDim2" or "Vector2" or "TweenInfo" or "RaycastResult" or "RaycastParams" => type, _ => null }, Weight.Type);

        // Several instances of one class: tell them apart by what they show, or by what they belong to.
        foreach (var alike in made.Where(p => evidence.TryGetValue(p.Key, out var e) && e.Weight < Weight.Told).GroupBy(p => p.Value.Class).Where(g => g.Count() > 1).Select(g => g.ToArray()).ToArray())
            foreach (var (symbol, created) in alike)
                if (created.Text is { } text && text.Any(char.IsAsciiLetter) && text.Length <= 24 && Clean(text) is { } shown) evidence[symbol] = (shown + LastWord(created.Class), Weight.Told);
        foreach (var alike in made.Where(p => evidence.TryGetValue(p.Key, out var e) && e.Weight < Weight.Told).GroupBy(p => p.Value.Class).Where(g => g.Count() > 1).Select(g => g.ToArray()).ToArray())
            foreach (var (symbol, created) in alike)
                if (created.Parent is { } parent && parent != symbol && Known(parent) is { } home) evidence[symbol] = (home + LastWord(created.Class), Weight.Told);

        var functions = bodies.Keys.ToHashSet();
        int variables = 0, routines = 0;

        // Names repeat freely in places that cannot see each other, the way people write i and v.
        void Give(Symbol symbol, HashSet<string> visible)
        {
            if (!used.Contains(symbol) && !parameters.Contains(symbol)) { symbol.Name = "_"; return; }
            bool Free(string name) => !visible.Contains(name) && !globals.Contains(name);
            var name = Known(symbol); var arguments = 0;
            if (name is null) do name = parameters.Contains(symbol) ? "arg" + ++arguments : functions.Contains(symbol) ? "fn" + ++routines : "v" + ++variables; while (!Free(name));
            else if (!Free(name)) { var n = 2; while (!Free(name + n)) n++; name += n; }
            symbol.Name = name; visible.Add(name);
        }
        void Counter(Symbol symbol, HashSet<string> visible)
        {
            if (!used.Contains(symbol)) { symbol.Name = "_"; return; }
            if (new[] { "i", "j", "k", "l", "m", "n" }.FirstOrDefault(n => !visible.Contains(n) && !globals.Contains(n)) is { } letter) { symbol.Name = letter; visible.Add(letter); } else Give(symbol, visible);
        }
        void Function(FunctionBody body, HashSet<string> outer)
        {
            var visible = new HashSet<string>(outer);
            foreach (var parameter in body.Parameters) Give(parameter, visible);
            Scope(body.Body, visible);
        }
        void Scope(LuaBlock block, HashSet<string> outer)
        {
            var visible = new HashSet<string>(outer);
            foreach (var statement in block.Statements)
                switch (statement)
                {
                    case LocalFunctionStmt s: Give(s.Name, visible); Function(s.Body, visible); break;
                    case LocalStmt s: foreach (var value in s.Values) Inside(value, visible); foreach (var symbol in s.Names) Give(symbol, visible); break;
                    case DoStmt s: Scope(s.Body, visible); break;
                    case WhileStmt s: Inside(s.Condition, visible); Scope(s.Body, visible); break;
                    case RepeatStmt s: Scope(s.Body, visible); Inside(s.Condition, visible); break;
                    case NumericForStmt s:
                    {
                        Inside(s.Start, visible); Inside(s.Limit, visible); if (s.Step is not null) Inside(s.Step, visible);
                        var inner = new HashSet<string>(visible); Counter(s.Variable, inner); Scope(s.Body, inner); break;
                    }
                    case GenericForStmt s:
                    {
                        foreach (var value in s.Values) Inside(value, visible);
                        var inner = new HashSet<string>(visible); foreach (var symbol in s.Variables) if (Known(symbol) == "i") Counter(symbol, inner); else Give(symbol, inner);
                        Scope(s.Body, inner); break;
                    }
                    case IfStmt s: foreach (var (condition, body) in s.Clauses) { Inside(condition, visible); Scope(body, visible); } if (s.Else is not null) Scope(s.Else, visible); break;
                    default: Inside(statement, visible); break;
                }
        }
        // Functions nested in expressions see what is in scope at that point.
        void Inside(Node node, HashSet<string> visible)
        {
            if (node is FunctionBody body) { Function(body, visible); return; }
            foreach (var child in SyntaxTraversal.Children(node)) Inside(child, visible);
        }
        Function(main, []);
    }

    /// <summary>What the program did with an instance it created.</summary>
    private sealed record Created(string Class) { public string? Text { get; set; } public Symbol? Parent { get; set; } }

    /// <summary>Too vague to name a function after.</summary>
    private static readonly HashSet<string> Vague = ["text", "count", "total", "list", "item", "value", "key", "result", "success", "callback", "number", "self"];

    /// <summary>What a library function gives back.</summary>
    private static string? Result(string library, string function, List<Expr> arguments) => (library, function) switch
    {
        ("string", "format" or "rep" or "sub" or "lower" or "upper" or "gsub" or "reverse" or "char") or ("table", "concat") => "text",
        ("string", "len") => "length", ("string", "split") => "parts", ("string", "byte" or "match") or ("math", "random") => function,
        ("os", "clock" or "time") => "now", ("table", "pack") => "packed", ("table", "create" or "clone") => "list",
        ("coroutine", "create") or ("task", "spawn" or "delay" or "defer") => "thread",
        ("math", "floor" or "ceil" or "round" or "abs") when arguments is [IndexExpr { Key: StringExpr key }] => key.Value.ToLatin1(),
        _ => null,
    };

    private static string Upper(string name) => char.ToUpperInvariant(name[0]) + name[1..];
    private static string LastWord(string name) { var at = name.Length - 1; while (at > 0 && !char.IsAsciiLetterUpper(name[at])) at--; return Upper(name[at..]); }

    /// <summary>One of many: players, entries, children, boxes; null when the word does not look like a plural.</summary>
    internal static string? Singular(string many) => many switch
    {
        "list" => "item", "children" or "Children" => many[..^3],
        _ when many.EndsWith("ies") && many.Length > 4 => many[..^3] + "y",
        _ when many.EndsWith("xes") || many.EndsWith("ches") || many.EndsWith("shes") || many.EndsWith("sses") => many[..^2],
        _ when many.EndsWith('s') && !many.EndsWith("ss") && !many.EndsWith("us") && !many.EndsWith("is") && many.Length > 3 => many[..^1],
        _ => null,
    };
    private static string Plural(string? one) => one is null || one is "text" or "number" or "value" ? "list" : one.TrimStart('$') is var name && name.EndsWith('y') && name.Length > 2 && !"aeiou".Contains(name[^2]) ? name[..^1] + "ies" : name.EndsWith('s') ? name : name.EndsWith('x') || name.EndsWith("ch") || name.EndsWith("sh") ? name + "es" : name + "s";

    /// <summary>Services keep their capital letter; everything else becomes camelCase.</summary>
    private static string? Clean(string name)
    {
        var service = name.StartsWith('$'); if (service) name = name[1..];
        var text = new StringBuilder(); var upper = false;
        foreach (var c in name)
            if (char.IsAsciiLetterOrDigit(c) || c == '_') { text.Append(upper ? char.ToUpperInvariant(c) : c); upper = false; }
            else upper = text.Length > 0;
        if (text.Length is 0 or > 40 || char.IsAsciiDigit(text[0])) return null;
        if (!service)
        {
            // GUI -> gui, HTTPUrl -> httpUrl, PlayerGui -> playerGui
            var run = 0; while (run < text.Length && char.IsAsciiLetterUpper(text[run])) run++;
            for (var i = 0; i < (run == text.Length || run <= 1 ? run : run - 1); i++) text[i] = char.ToLowerInvariant(text[i]);
        }
        return text.ToString();
    }
}
