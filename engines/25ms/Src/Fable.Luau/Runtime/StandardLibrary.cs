using System.Numerics;
using System.Text;

namespace Fable.Luau.Runtime;

/// <summary>Explicit, host-free library models. Dynamic source is captured rather than executed.</summary>
public static partial class StandardLibrary
{
    public static LuaValue Arg(LuaValue[] args, int i) => i < args.Length ? args[i] : LuaValue.Nil;

    public static double Number(LuaMachine m, LuaValue[] a, int i)
    {
        if (LuaMachine.ToNumber(Arg(a, i), out var value)) return value;
        throw m.Error($"invalid argument #{i + 1} (number expected)");
    }

    public static int Int(LuaMachine m, LuaValue[] a, int i, int? fallback = null)
    {
        if (Arg(a, i).IsNil && fallback.HasValue) return fallback.Value;
        var number = Number(m, a, i);
        if (!double.IsFinite(number) || number < int.MinValue || number > int.MaxValue) throw m.Error("integer argument out of range");
        return (int)Math.Truncate(number);
    }

    public static LuaString Text(LuaMachine m, LuaValue[] a, int i)
    {
        var value = Arg(a, i);
        value.RequireResolved("String argument");
        if (value.IsString) return value.AsString;
        if (value.IsNumber) return LuaString.FromLatin1(LuaNumber.ToLuauString(value.Number));
        throw m.Error($"invalid argument #{i + 1} (string expected)");
    }

    public static LuaTable Table(LuaMachine m, LuaValue[] a, int i)
    {
        var value = Arg(a, i);
        value.RequireResolved("Table argument");
        return value.IsTable ? value.AsTable : throw m.Error($"invalid argument #{i + 1} (table expected)");
    }

    public static void Define(LuaTable table, string name, BuiltinBody body)
        => table.Set(name, new LuaBuiltin(name, body) { ProvenancePath = table.LibraryName is null ? name : table.LibraryName + "." + name });

    public static LuaTable Library(LuaMachine m, string name)
    {
        var table = new LuaTable { LibraryName = name };
        m.Globals.Set(name, table);
        return table;
    }

    public static void Install(LuaMachine m)
    {
        var g = m.Globals;
        g.Set("_G", g);
        g.Set("_VERSION", LuaValue.FromString("Luau"));
        Define(g, "type", (_, a) => { Arg(a, 0).RequireResolved("type"); return [LuaValue.FromString(Arg(a, 0).TypeName)]; });
        Define(g, "typeof", (_, a) => { Arg(a, 0).RequireResolved("typeof"); return [LuaValue.FromString(Arg(a, 0).TypeName)]; });
        Define(g, "tostring", (machine, a) => [machine.ToLuaString(Arg(a, 0))]);
        Define(g, "tonumber", (machine, a) =>
        {
            if (Arg(a, 1).IsNil) return [LuaMachine.ToNumber(Arg(a, 0), out var value) ? value : LuaValue.Nil];
            var radix = Int(machine, a, 1);
            if (radix < 2 || radix > 36) throw machine.Error("base out of range");
            var text = Text(machine, a, 0).ToLatin1().Trim();
            var sign = 1;
            var at = 0;
            if (text.Length > 0 && text[0] is '+' or '-') { sign = text[0] == '-' ? -1 : 1; at++; }
            if (at == text.Length) return [LuaValue.Nil];
            double result = 0;
            for (; at < text.Length; at++)
            {
                var c = text[at];
                var digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'A' and <= 'Z' ? c - 'A' + 10 : c is >= 'a' and <= 'z' ? c - 'a' + 10 : 99;
                if (digit >= radix) return [LuaValue.Nil];
                result = result * radix + digit;
            }
            return [sign * result];
        });
        Define(g, "assert", (machine, a) => Arg(a, 0).IsTruthy ? a : throw new LuaRuntimeException(Arg(a, 1).IsNil ? LuaValue.FromString("assertion failed!") : a[1]) { PendingLevel = 1 });
        Define(g, "error", (_, a) => throw new LuaRuntimeException(Arg(a, 0)) { PendingLevel = a.Length > 1 && a[1].IsNumber ? (int)a[1].Number : 1 });
        Define(g, "pcall", (machine, a) =>
        {
            try { return new LuaValue[] { true }.Concat(machine.Call(Arg(a, 0), a.Skip(1).ToArray())).ToArray(); }
            catch (LuaRuntimeException error) { machine.ErrorObserved?.Invoke(error); return [false, error.Value]; }
        });
        Define(g, "xpcall", (machine, a) =>
        {
            try { return new LuaValue[] { true }.Concat(machine.Call(Arg(a, 0), a.Skip(2).ToArray())).ToArray(); }
            catch (LuaRuntimeException error) { machine.ErrorObserved?.Invoke(error); return [false, machine.Call1(Arg(a, 1), error.Value)]; }
        });
        Define(g, "select", (machine, a) =>
        {
            if (Arg(a, 0).IsString && a[0].AsString.ToLatin1() == "#") return [a.Length - 1];
            var index = Int(machine, a, 0);
            if (index < 0) index = a.Length + index;
            if (index < 1) throw machine.Error("index out of range");
            return a.Skip(Math.Min(index, a.Length)).ToArray();
        });
        Define(g, "next", (machine, a) => Table(machine, a, 0).Next(Arg(a, 1), out var key, out var value) ? [key, value] : [LuaValue.Nil]);
        Define(g, "pairs", (machine, a) => [g.Get("next"), Table(machine, a, 0), LuaValue.Nil]);
        var ipairs = new LuaBuiltin("ipairsaux", (machine, a) =>
        {
            var index = Int(machine, a, 1) + 1;
            var value = Table(machine, a, 0).Get(index);
            return value.IsNil ? [] : [index, value];
        });
        Define(g, "ipairs", (machine, a) => [ipairs, Table(machine, a, 0), 0]);
        Define(g, "rawget", (machine, a) => [Table(machine, a, 0).Get(Arg(a, 1))]);
        Define(g, "rawset", (machine, a) => { var t = Table(machine, a, 0); t.Set(Arg(a, 1), Arg(a, 2)); return [t]; });
        Define(g, "rawequal", (_, a) => [Arg(a, 0).Equals(Arg(a, 1))]);
        Define(g, "rawlen", (machine, a) => [Arg(a, 0).IsString ? a[0].AsString.Length : Table(machine, a, 0).Length()]);
        Define(g, "getmetatable", (machine, a) =>
        {
            var mt = machine.GetMetatable(Arg(a, 0));
            if (mt is null) return [LuaValue.Nil];
            var protection = mt.Get("__metatable");
            return [protection.IsNil ? mt : protection];
        });
        Define(g, "setmetatable", (machine, a) =>
        {
            var t = Table(machine, a, 0);
            if (t.Frozen) throw machine.Error("attempt to modify a readonly table");
            if (t.Metatable is { } old && !old.Get("__metatable").IsNil) throw machine.Error("cannot change a protected metatable");
            t.Metatable = Arg(a, 1).IsNil ? null : Table(machine, a, 1);
            return [t];
        });
        Define(g, "getfenv", (machine, a) =>
        {
            var target = Arg(a, 0);
            if (target.Object is LuaClosure closure) return [closure.Environment];
            if (target.Object is LuaSourceFunction captured) return [captured.Environment ?? machine.Globals];
            if (target.Object is LuaBuiltin) return [machine.Globals];
            var level = target.IsNil ? 1 : Int(machine, a, 0);
            if (level == 0) return [machine.Globals];
            if (level < 0 || level > machine.Stack.Count) throw machine.Error("invalid level");
            return [machine.Stack[^level].Closure.Environment];
        });
        Define(g, "setfenv", (machine, a) =>
        {
            var target = Arg(a, 0);
            if (target.Object is LuaSourceFunction captured) { captured.Environment = Table(machine, a, 1); return [target]; }
            LuaClosure closure;
            if (target.Object is LuaClosure resolved) closure = resolved;
            else if (target.IsNumber)
            {
                var level = Int(machine, a, 0);
                if (level <= 0 || level > machine.Stack.Count) throw new AnalysisException("ENV_SETFENV", "setfenv level is outside the modeled Lua stack.");
                closure = machine.Stack[^level].Closure;
            }
            else throw machine.Error("function or level expected");
            closure.Environment = Table(machine, a, 1);
            return [closure];
        });
        foreach (var name in new[] { "loadstring", "load" })
            Define(g, name, (machine, a) => machine.DynamicSourceCompiler is { } compiler ? compiler(Text(machine, a, 0)) : machine.CaptureLoadedCalls ? [new LuaSourceFunction(Text(machine, a, 0))] : throw new BoundaryException("dynamic-source", Text(machine, a, 0)));
        foreach (var name in new[] { "require", "print", "warn", "collectgarbage", "newproxy" })
            Define(g, name, (_, _) => throw new AnalysisException("ENV_CAPABILITY", $"Loader requires unavailable capability '{name}'."));
        InstallMath(m);
        InstallBit32(m);
        InstallTable(m);
        InstallString(m);
        InstallBuffer(m);
        InstallExtras(m);
        var debug = Library(m, "debug");
        Define(debug, "info", (machine, a) =>
        {
            var function = Arg(a, 0);
            function.RequireResolved("Debug information");
            int? currentLine = null;
            if (function.IsNumber)
            {
                var level = Int(machine, a, 0);
                if (level < 1 || level > machine.Stack.Count) throw new AnalysisException("ENV_DEBUG_STACK", $"debug.info level {level} is outside the modeled Lua stack.");
                currentLine = machine.Stack[^level].CurrentLine;
                function = machine.Stack[^level].Closure;
            }
            if (function.Kind != ValueKind.Function) throw machine.Error("function or level expected");
            var options = Text(machine, a, 1).ToLatin1();
            var result = new List<LuaValue>();
            foreach (var option in options)
            {
                switch (option)
                {
                    case 's':
                        if (function.Object is LuaClosure sourceClosure)
                        {
                            var name = sourceClosure.Proto.Layer.ChunkName;
                            if (name.StartsWith('=') || name.StartsWith('@')) result.Add(name[1..]);
                            else throw new AnalysisException("ENV_DEBUG_SOURCE", "Source display formatting for unnamed chunks is not modeled.");
                        }
                        else if (function.Object is LuaBuiltin) result.Add("[C]");
                        else throw new AnalysisException("ENV_DEBUG_SOURCE", "Source metadata for a captured, unexecuted chunk requires its original chunk-name model.");
                        break;
                    case 'n': result.Add(LuaValue.FromString(function.AsFunction.Name)); break;
                    case 'f': result.Add(function); break;
                    case 'l': result.Add(currentLine ?? (function.Object is LuaClosure source ? source.Proto.Line : function.Object is LuaSourceFunction ? 0 : -1)); break;
                    case 'a': result.Add(function.Object is LuaClosure c ? c.Proto.Body.Parameters.Count : 0); result.Add(function.Object is not LuaClosure c2 || c2.Proto.Body.IsVararg); break;
                    default: throw new AnalysisException("ENV_DEBUG_INFO", $"debug.info option '{option}' has no established host model.");
                }
            }
            return result.ToArray();
        });
        CoroutineScheduler.Install(m);
        var integer = Library(m, "integer");
        Define(integer, "tonumber", (machine, a) => Arg(a, 0).Kind == ValueKind.Integer ? [(double)a[0].AsInteger] : throw machine.Error("integer expected"));
        var os = Library(m, "os");
        var vector = Library(m, "vector");
        Define(vector, "create", (machine, a) => [LuaValue.FromVector(new((float)Number(machine, a, 0), (float)Number(machine, a, 1), (float)Number(machine, a, 2)))]);
        Define(os, "time", (machine, a) =>
        {
            if (a.Length != 0) throw new AnalysisException("ENV_CLOCK", "os.time(table) is not modeled.");
            if (machine.Clock is null) throw new AnalysisException("ENV_CLOCK", "os.time requires an explicit clock model.");
            var seconds = LuaValue.FromNumber(machine.Clock.GetUtcNow().ToUnixTimeSeconds());
            machine.EnvironmentRead?.Invoke("os.time", seconds);
            return [seconds];
        });
        foreach (var name in new[] { "clock", "difftime", "date" })
            Define(os, name, (_, _) => throw new AnalysisException("ENV_CLOCK", $"os.{name} requires an explicit host time model."));
    }

    private static void InstallMath(LuaMachine m)
    {
        var math = Library(m, "math");
        math.Set("huge", double.PositiveInfinity); math.Set("pi", Math.PI);
        foreach (var (name, operation) in new (string, Func<double, double>)[] { ("floor", Math.Floor), ("ceil", Math.Ceiling), ("abs", Math.Abs), ("sqrt", Math.Sqrt), ("sin", Math.Sin), ("cos", Math.Cos), ("tan", Math.Tan), ("exp", Math.Exp), ("log10", Math.Log10), ("acos", Math.Acos), ("asin", Math.Asin), ("atan", Math.Atan) })
            Define(math, name, (machine, a) => [operation(Number(machine, a, 0))]);
        Define(math, "log", (machine, a) => [Arg(a, 1).IsNil ? Math.Log(Number(machine, a, 0)) : Math.Log(Number(machine, a, 0), Number(machine, a, 1))]);
        Define(math, "pow", (machine, a) => [Math.Pow(Number(machine, a, 0), Number(machine, a, 1))]);
        Define(math, "fmod", (machine, a) => [Number(machine, a, 0) % Number(machine, a, 1)]);
        Define(math, "min", (machine, a) => [Enumerable.Range(0, a.Length).Select(i => Number(machine, a, i)).DefaultIfEmpty(double.PositiveInfinity).Min()]);
        Define(math, "max", (machine, a) => [Enumerable.Range(0, a.Length).Select(i => Number(machine, a, i)).DefaultIfEmpty(double.NegativeInfinity).Max()]);
        Define(math, "clamp", (machine, a) => [Math.Clamp(Number(machine, a, 0), Number(machine, a, 1), Number(machine, a, 2))]);
        Define(math, "modf", (machine, a) => { var n = Number(machine, a, 0); var integral = Math.Truncate(n); return [integral, n - integral]; });
        Define(math, "ldexp", (machine, a) => [Math.ScaleB(Number(machine, a, 0), Int(machine, a, 1))]);
        Define(math, "frexp", (machine, a) => { var n = Number(machine, a, 0); var e = n == 0 || !double.IsFinite(n) ? 0 : Math.ILogB(n) + 1; return [Math.ScaleB(n, -e), e]; });
        foreach (var name in new[] { "random", "randomseed", "noise" }) Define(math, name, (_, _) => throw new AnalysisException("ENV_RANDOM", $"math.{name} has an unresolved environment dependency."));
    }

    internal static uint UInt(LuaMachine m, LuaValue[] a, int i)
    {
        var n = Math.Truncate(Number(m, a, i));
        if (!double.IsFinite(n)) return 0;
        return unchecked((uint)(long)(n % 4294967296.0));
    }

    private static void InstallBit32(LuaMachine m)
    {
        var bit = Library(m, "bit32");
        foreach (var name in new[] { "band", "bor", "bxor", "btest" })
            Define(bit, name, (machine, a) =>
            {
                var result = name is "band" or "btest" ? uint.MaxValue : 0u;
                for (var i = 0; i < a.Length; i++) result = name is "band" or "btest" ? result & UInt(machine, a, i) : name == "bor" ? result | UInt(machine, a, i) : result ^ UInt(machine, a, i);
                return [name == "btest" ? LuaValue.FromBool(result != 0) : result];
            });
        Define(bit, "bnot", (machine, a) => [~UInt(machine, a, 0)]);
        Define(bit, "lshift", (machine, a) => [Shift(UInt(machine, a, 0), Int(machine, a, 1), true)]);
        Define(bit, "rshift", (machine, a) => [Shift(UInt(machine, a, 0), Int(machine, a, 1), false)]);
        Define(bit, "arshift", (machine, a) =>
        {
            var n = UInt(machine, a, 0); var shift = Int(machine, a, 1);
            return [shift < 0 ? Shift(n, -(long)shift, true) : shift >= 32 ? (n >= 0x80000000 ? uint.MaxValue : 0u) : unchecked((uint)((int)n >> shift))];
        });
        Define(bit, "lrotate", (machine, a) => [BitOperations.RotateLeft(UInt(machine, a, 0), Int(machine, a, 1))]);
        Define(bit, "rrotate", (machine, a) => [BitOperations.RotateRight(UInt(machine, a, 0), Int(machine, a, 1))]);
        Define(bit, "countlz", (machine, a) => [BitOperations.LeadingZeroCount(UInt(machine, a, 0))]);
        Define(bit, "countrz", (machine, a) => [BitOperations.TrailingZeroCount(UInt(machine, a, 0))]);
        Define(bit, "byteswap", (machine, a) => [System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(UInt(machine, a, 0))]);
        foreach (var name in new[] { "extract", "replace" }) Define(bit, name, (machine, a) =>
        {
            var replace = name == "replace";
            var field = Int(machine, a, replace ? 2 : 1);
            var width = Int(machine, a, replace ? 3 : 2, 1);
            if (field < 0 || width < 1 || field > 32 - width) throw machine.Error("field out of range");
            var mask = width == 32 ? uint.MaxValue : (1u << width) - 1;
            var value = UInt(machine, a, 0);
            return [replace ? (value & ~(mask << field)) | ((UInt(machine, a, 1) & mask) << field) : (value >> field) & mask];
        });
    }

    private static uint Shift(uint value, long count, bool left) => count < 0 ? Shift(value, -count, !left) : count >= 32 ? 0 : left ? value << (int)count : value >> (int)count;

    private static void InstallTable(LuaMachine m)
    {
        var table = Library(m, "table");
        Define(table, "create", (machine, a) =>
        {
            var count = Int(machine, a, 0);
            if (count < 0) throw machine.Error("negative table size");
            machine.Budget.Allocate(count * 32L + 64);
            var t = new LuaTable(count, 0);
            var value = Arg(a, 1);
            if (!value.IsNil) for (var i = 1; i <= count; i++) { machine.Budget.Tick(); t.Set(i, value); }
            return [t];
        });
        Define(table, "pack", (_, a) => { var t = new LuaTable(); for (var i = 0; i < a.Length; i++) t.Set(i + 1, a[i]); t.Set("n", a.Length); return [t]; });
        Define(table, "unpack", UnpackTable);
        m.Globals.Set("unpack", table.Get("unpack"));
        Define(table, "concat", (machine, a) =>
        {
            var t = Table(machine, a, 0);
            var separator = Arg(a, 1).IsNil ? "" : Text(machine, a, 1).ToLatin1();
            var first = Int(machine, a, 2, 1); var last = Int(machine, a, 3, t.Length());
            var result = new StringBuilder();
            for (var i = (long)first; i <= last; i++)
            {
                machine.Budget.Tick();
                var value = t.Get((int)i);
                if (value.Kind is not (ValueKind.String or ValueKind.Number)) throw machine.Error("invalid value in table for 'concat'");
                var text = Text(machine, [value], 0).ToLatin1();
                machine.Budget.Allocate(text.Length + (i > first ? separator.Length : 0));
                if (i > first) result.Append(separator);
                result.Append(text);
            }
            return [LuaValue.FromString(result.ToString())];
        });
        Define(table, "insert", (machine, a) =>
        {
            var t = Table(machine, a, 0); var n = t.Length(); var position = a.Length == 2 ? n + 1 : Int(machine, a, 1);
            if (position < 1 || position > n + 1) throw machine.Error("position out of bounds");
            for (var i = n; i >= position; i--) { machine.Budget.Tick(); t.Set(i + 1, t.Get(i)); }
            t.Set(position, Arg(a, a.Length == 2 ? 1 : 2)); return [];
        });
        Define(table, "remove", (machine, a) =>
        {
            var t = Table(machine, a, 0); var n = t.Length(); var position = Int(machine, a, 1, n);
            if (position < 1 || position > n) return [];
            var value = t.Get(position);
            for (var i = position; i < n; i++) { machine.Budget.Tick(); t.Set(i, t.Get(i + 1)); }
            t.Set(n, LuaValue.Nil); return [value];
        });
        Define(table, "move", (machine, a) =>
        {
            var source = Table(machine, a, 0); var first = Int(machine, a, 1); var last = Int(machine, a, 2); var destination = Int(machine, a, 3);
            var target = Arg(a, 4).IsNil ? source : Table(machine, a, 4);
            var count = Math.Max(0, (long)last - first + 1);
            if ((long)destination + count - 1 > int.MaxValue) throw machine.Error("destination wrap around");
            if (ReferenceEquals(source, target) && destination > first && destination <= last)
                for (var i = count - 1; i >= 0; i--) { machine.Budget.Tick(); target.Set((int)(destination + i), source.Get((int)(first + i))); }
            else for (long i = 0; i < count; i++) { machine.Budget.Tick(); target.Set((int)(destination + i), source.Get((int)(first + i))); }
            return [target];
        });
        Define(table, "clear", (machine, a) => { var t = Table(machine, a, 0); if (t.Frozen) throw machine.Error("readonly table"); t.Clear(); return []; });
        Define(table, "clone", (machine, a) => [Table(machine, a, 0).Clone()]);
        Define(table, "freeze", (machine, a) => { var t = Table(machine, a, 0); if (t.Frozen) throw machine.Error("already frozen"); t.Frozen = true; return [t]; });
        Define(table, "isfrozen", (machine, a) => [Table(machine, a, 0).Frozen]);
        Define(table, "find", (machine, a) => { var t = Table(machine, a, 0); for (var i = Int(machine, a, 2, 1); i <= t.Length(); i++) { machine.Budget.Tick(); if (t.Get(i).Equals(Arg(a, 1))) return [i]; } return [LuaValue.Nil]; });
    }

    private static LuaValue[] UnpackTable(LuaMachine m, LuaValue[] a)
    {
        var t = Table(m, a, 0); var first = Int(m, a, 1, 1); var last = Int(m, a, 2, t.Length());
        var count = Math.Max(0, (long)last - first + 1);
        m.Budget.Allocate(count * 32);
        if (count > int.MaxValue) throw m.Error("too many results to unpack");
        var result = new LuaValue[(int)count];
        for (var i = 0; i < result.Length; i++) { m.Budget.Tick(); result[i] = t.Get(first + i); }
        return result;
    }
}
