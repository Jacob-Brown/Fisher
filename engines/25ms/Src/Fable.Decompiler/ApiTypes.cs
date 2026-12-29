using Fable.Luau;
using Fable.Luau.Syntax;
using Fable.Roblox;

namespace Fable.Decompiler;

/// <summary>
/// What the Roblox API says about an expression. Types are the API's own names; <c>@Part</c> is an instance of a class,
/// <c>[@Player]</c> a list, <c>Class.Event!</c> a signal.
/// </summary>
internal sealed class ApiTypes(Dictionary<Symbol, string> known)
{
    public sealed record Member(string Name, string Returns, (string Name, string Type)[] Parameters);

    private static readonly Dictionary<(string Class, string Member), Member> Functions = [], Events = [];
    private static readonly ILookup<string, Member> AnyFunction, AnyEvent;

    static ApiTypes()
    {
        using var reader = new StreamReader(typeof(ApiData).Assembly.GetManifestResourceStream("signatures.txt")!);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('|');
            var member = new Member(parts[1][1..], parts[2], parts.Skip(3).Select(p => (p[..p.IndexOf(':')], p[(p.IndexOf(':') + 1)..])).ToArray());
            (parts[1][0] == 'e' ? Events : Functions)[(parts[0], member.Name)] = member;
        }
        AnyFunction = Functions.Values.ToLookup(m => m.Name); AnyEvent = Events.Values.ToLookup(m => m.Name);
    }

    private static Member? Find(Dictionary<(string, string), Member> members, ILookup<string, Member> any, string? owner, string name)
    {
        if (owner is ['@', .. var type])
            for (var at = ApiData.Classes.GetValueOrDefault(type); at is not null; at = at.Super)
                if (members.TryGetValue((at.Name, name), out var found)) return found;
        // The receiver's class is unknown: the member still counts when every class that has it agrees.
        var all = any[name].ToArray();
        if (all.Length == 0) return null;
        return all.All(m => m.Returns == all[0].Returns && m.Parameters.Select(p => p.Name).SequenceEqual(all[0].Parameters.Select(p => p.Name))) ? all[0] : null;
    }

    public Member? Function(MethodCallExpr call) => Find(Functions, AnyFunction, Of(call.Target), call.Method);
    /// <summary>The event an expression such as <c>button.Activated</c> stands for.</summary>
    public Member? Event(Expr signal) => signal is IndexExpr { Key: StringExpr key } e ? Find(Events, AnyEvent, Of(e.Target), key.Value.ToLatin1()) : null;

    private static string? Text(Expr? e) => e is StringExpr s ? s.Value.ToLatin1() : null;
    private static string? Instance(string? name) => name is not null && ApiData.Classes.ContainsKey(name) ? "@" + name : null;

    public string? Of(Expr expr)
    {
        switch (expr)
        {
            case NameExpr { Symbol: { } symbol }: return known.GetValueOrDefault(symbol);
            case NameExpr { Name: "game" }: return "@DataModel";
            case NameExpr { Name: "workspace" }: return "@Workspace";
            case NameExpr { Name: "script" }: return "@LuaSourceContainer";
            case StringExpr or InterpolatedStringExpr: return "string";
            case NumberExpr: return "number";
            case BoolExpr: return "bool";
            case ParenExpr e: return Of(e.Inner);
            case UnaryExpr e: return e.Op == UnaryOp.Not ? "bool" : e.Op == UnaryOp.Len ? "number" : Of(e.Operand);
            case BinaryExpr { Op: BinaryOp.And } e: return Of(e.Right);
            case BinaryExpr { Op: BinaryOp.Or } e: return Of(e.Left) ?? Of(e.Right);
            case BinaryExpr { Op: BinaryOp.Concat }: return "string";
            case BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge }: return "bool";
            case BinaryExpr e: return Of(e.Left) is { } left && left != "number" ? left : Of(e.Right) is { } right && right != "number" ? right : "number";
            case IndexExpr { Key: StringExpr key } e:
            {
                var name = key.Value.ToLatin1();
                if (Of(e.Target) is not ['@', .. var owner] || !ApiData.Classes.TryGetValue(owner, out var type)) return null;
                if (type.Find(name) is { } property) return property.Category == 'C' ? "@" + property.Type : property.Type;
                // game.Players
                return owner == "DataModel" && ApiData.Classes.TryGetValue(name, out var service) && service.IsService ? "@" + name : null;
            }
            case IndexExpr e: return Of(e.Target) is ['[', .. var element, ']'] ? element : null;
            case CallExpr { Function: IndexExpr { Target: NameExpr { Symbol: null, Name: var library }, Key: StringExpr member }, Arguments: var arguments }:
                if (library == "Instance" && member.Value.ToLatin1() is "new" or "fromExisting" && arguments.Count > 0) return Instance(Text(arguments[0])) ?? Of(arguments[0]);
                return char.IsAsciiLetterUpper(library[0]) ? library : null;
            case CallExpr { Function: NameExpr { Symbol: null, Name: "tostring" or "type" or "typeof" } }: return "string";
            case CallExpr { Function: NameExpr { Symbol: null, Name: "tonumber" or "tick" or "time" } }: return "number";
            case MethodCallExpr call:
            {
                var argument = call.Arguments.Count > 0 ? Text(call.Arguments[0]) : null;
                // The argument names the class of the result.
                if (call.Method.EndsWith("OfClass", StringComparison.Ordinal) || call.Method.EndsWith("WhichIsA", StringComparison.Ordinal) || call.Method.EndsWith("Service", StringComparison.Ordinal)) if (Instance(argument) is { } named) return named;
                if (call.Method == "Clone") return Of(call.Target);
                if (call.Method == "Wait" && Event(call.Target) is { Parameters: [var only, ..] }) return only.Type;
                if (Function(call) is not { } function) return null;
                // Lists say what they hold in their name: GetPlayers returns players.
                if (function.Returns == "Instances") return "[" + (function.Name.StartsWith("Get", StringComparison.Ordinal) && Naming.Singular(function.Name[3..]) is { } one && Instance(one) is { } held ? held : "@Instance") + "]";
                return function.Returns is "" or "null" or "Variant" ? null : function.Returns;
            }
        }
        return null;
    }
}
