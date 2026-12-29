using System.Security.Cryptography;
using System.Text;
using Fable.Decompiler;
using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;
using Fable.Roblox;

namespace Fable.Engines.TwentyFiveMs;

/// <summary>
/// Comparisons with a hidden constant. The obfuscator drops the constant of <c>if x == K then body end</c> and encrypts the body
/// under a key derived from K, so running the interpreter's own decryption with the right guess authenticates it.
/// </summary>
public sealed partial class Lifter
{
    private const int MaxTries = 60_000;

    private readonly Dictionary<FunctionBody, bool> _unlockers = [];
    private readonly Dictionary<(object Blob, double Counter), LuaValue?> _secrets = [];
    private readonly List<LuaValue> _constants = [];
    private readonly HashSet<LuaValue> _constantSet = [];

    /// <summary>Remembers a constant of the program: hidden constants are often repeated in plain sight.</summary>
    private void Remember(in LuaValue value)
    {
        if (value.Kind is ValueKind.String or ValueKind.Number && _constantSet.Add(value)) _constants.Add(value);
    }

    private bool TryUnlock(LuaClosure helper, LuaValue[] args, out LuaValue[] result)
    {
        result = [];
        var body = helper.Proto.Body;
        if (body == dispatch.Factory || dispatch.Contains(body) || _searching) return false;
        var secret = -1;
        for (var i = 0; i < args.Length; i++)
            if (args[i].IsSymbolic && args[i].AsSymbol is not (XSpread or XToken)) { if (secret >= 0) return false; secret = i; }
        if (secret < 0 || !args[0].IsTable || secret == 0) return false;
        if (_unlockers.TryGetValue(body, out var known) && !known) return false;

        LuaValue[]? Try(LuaValue guess)
        {
            var attempt = (LuaValue[])args.Clone(); attempt[secret] = guess;
            var stack = machine.Stack.Count;
            try { return machine.Call(LuaValue.FromFunction(helper), attempt); }
            catch (LuaRuntimeException) { machine.Stack.RemoveRange(stack, machine.Stack.Count - stack); return null; }
        }

        _searching = true;
        try
        {
            // A helper that answers a senseless key with "nothing, and a reason" is a guarded decryption.
            if (!known)
            {
                var probe = Try(LuaValue.FromString("\u0001no such key\u0002"));
                if (!(_unlockers[body] = probe is [{ IsNil: true }, { IsNumber: true }])) return false;
            }
            var place = ((object)args[0].AsTable, _counter.Value.Number);
            if (!_secrets.TryGetValue(place, out var found))
            {
                found = null;
                var tries = 0;
                foreach (var guess in Guesses())
                {
                    if (++tries > MaxTries) break;
                    if (Try(guess) is [{ IsNil: false }, ..]) { found = guess; break; }
                }
                _secrets[place] = found;
                if (found is { } hit) Remember(hit);
            }
            if (found is not { } constant)
            {
                Diagnostics.Add($"{_function.Name}@{_counter.Value}: a comparison with a hidden constant could not be recovered; its body stays encrypted.");
                result = [LuaValue.FromSymbol(XToken.Nothing), 1];
                return true;
            }
            if (Decide(Emit(OpKind.Binary, [args[secret], constant], binary: BinaryOp.Eq).AsSymbol))
            {
                result = Try(constant)!;
                if (result[0].IsTable && _tokenIds.TryAdd(result[0].AsTable, _tokenObjects.Count)) _tokenObjects.Add(result[0].AsTable);
            }
            else result = [LuaValue.FromSymbol(XToken.Nothing), 1];
            return true;
        }
        finally { _searching = false; }
    }
    private bool _searching;

    private IEnumerable<LuaValue> Guesses()
    {
        yield return LuaValue.True; yield return LuaValue.False; yield return LuaValue.Nil;
        foreach (var constant in _constants.ToArray()) yield return constant;
        for (var i = 0; i <= 1024; i++) { yield return i; if (i > 0) yield return -i; }
        foreach (var name in Names.Value) yield return LuaValue.FromString(name);
        for (var i = 20_000; i > 19_900; i--) yield return i; // how deep Luau lets a function call itself
        for (var i = 1025; i <= 10_000; i++) yield return i;
        for (var i = 1; i < 100; i++) { yield return i / 10.0; yield return i / 100.0; }
        for (var i = 11_000; i <= 1_000_000; i += 1000) yield return i;
    }

    /// <summary>Words scripts compare against: types, single characters, keys, classes and other engine names.</summary>
    private static readonly Lazy<string[]> Names = new(() =>
    {
        var names = new List<string> { "", "string", "number", "boolean", "table", "function", "nil", "userdata", "thread", "vector", "buffer", "true", "false", "yes", "no", "on", "off", "all", "me", "others", "none", "default", "success", "error", "ok", "OK", "hello", "test", "admin", "password", "GET", "POST" };
        for (var c = 32; c < 127; c++) names.Add(((char)c).ToString());
        foreach (var name in new[] { "KeyCode", "UserInputType", "Material", "HumanoidStateType", "HumanoidRigType", "PartType", "NormalId", "UserInputState" }) names.AddRange(ApiData.Enums[name].Select(i => i.Name));
        names.AddRange(ApiData.Classes.Keys);
        return names.Distinct().ToArray();
    });
}

/// <summary>Replaces hash functions found in a loader, by behaviour, with the platform's own.</summary>
internal static class NativeHashes
{
    public static int Install(LuaMachine machine, LuaClosure root)
    {
        var seen = new HashSet<Proto>(); var installed = 0;
        var queue = new Queue<LuaClosure>([root]);
        var visited = new HashSet<LuaClosure>();
        while (queue.TryDequeue(out var closure))
        {
            if (!visited.Add(closure)) continue;
            foreach (var cell in closure.Upvalues) if (cell.Value.Object is LuaClosure next) queue.Enqueue(next);
            if (closure == root || !seen.Add(closure.Proto) || closure.Proto.Body.Parameters.Count < 2) continue;
            if (Match(machine, closure)) installed++;
        }
        return installed;
    }

    private static readonly LuaValue Yes = LuaValue.True, No = LuaValue.Nil;
    private static LuaValue Hex(byte[] bytes) => LuaValue.FromString(Convert.ToHexStringLower(bytes));
    private static LuaValue Raw(byte[] bytes) => new LuaString(bytes);
    private static LuaValue S(string text) => LuaValue.FromString(text);

    private static bool Match(LuaMachine machine, LuaClosure closure)
    {
        LuaValue? Ask(params LuaValue[] args)
        {
            var stack = machine.Stack.Count;
            try { return machine.Call(LuaValue.FromFunction(closure), args) is [var only, ..] ? only : (LuaValue?)null; }
            catch (Exception error) when (error is LuaRuntimeException or AnalysisException { Code: not ("TIMEOUT" or "BUDGET_STEPS" or "BUDGET_MEMORY") }) { machine.Stack.RemoveRange(stack, machine.Stack.Count - stack); return null; }
        }
        bool Is(LuaValue? answer, LuaValue expected) => answer is { IsString: true } a && a.Equals(expected);
        var message = Encoding.Latin1.GetBytes("abc"); var key = Encoding.Latin1.GetBytes("key"); var longKey = Encoding.Latin1.GetBytes(new string('k', 100));

        // sha256(text, true[, _, _, raw])
        if (Is(Ask(S("abc"), Yes), Hex(SHA256.HashData(message))))
        {
            var raw = Is(Ask(S("abc"), Yes, No, No, Yes), Raw(SHA256.HashData(message)));
            closure.Proto.Native = args =>
            {
                if (args.Length < 2 || !args[0].IsString || !args[1].Equals(LuaValue.True) || args.Length > 2 && !args[2].IsNil || args.Length > 3 && !args[3].IsNil) return null;
                var binary = args.Length > 4 && !args[4].IsNil;
                if (binary && !raw) return null;
                var digest = SHA256.HashData(args[0].AsString.Span);
                return [binary ? Raw(digest) : Hex(digest)];
            };
            return true;
        }
        // hmac(message, key)
        if (Is(Ask(S("abc"), S("key")), Hex(HMACSHA256.HashData(key, message))) && Is(Ask(S("abc"), new LuaString(longKey)), Hex(HMACSHA256.HashData(longKey, message))))
        {
            closure.Proto.Native = args => args is [{ IsString: true } text, { IsString: true } secret] ? [Hex(HMACSHA256.HashData(secret.AsString.Span, text.AsString.Span))] : null;
            return true;
        }
        return false;
    }
}
