using System.Text;

namespace Fable.Luau.Runtime;

/// <summary>Library members that are pure functions of their arguments and were not needed by simpler loaders.</summary>
public static partial class StandardLibrary
{
    private static void InstallExtras(LuaMachine m)
    {
        var math = m.Globals.Get("math").AsTable;
        foreach (var (name, operation) in new (string, Func<double, double>)[]
        {
            ("sign", x => x > 0 ? 1 : x < 0 ? -1 : 0), ("round", x => Math.Round(x, MidpointRounding.AwayFromZero)), ("deg", x => x * (180 / Math.PI)), ("rad", x => x * (Math.PI / 180)),
            ("sinh", Math.Sinh), ("cosh", Math.Cosh), ("tanh", Math.Tanh),
        }) Define(math, name, (machine, a) => [operation(Number(machine, a, 0))]);
        Define(math, "atan2", (machine, a) => [Math.Atan2(Number(machine, a, 0), Number(machine, a, 1))]);
        Define(math, "lerp", (machine, a) => { double x = Number(machine, a, 0), y = Number(machine, a, 1), t = Number(machine, a, 2); return [t == 1 ? y : x + (y - x) * t]; });
        Define(math, "map", (machine, a) => { double x = Number(machine, a, 0), lo = Number(machine, a, 1), hi = Number(machine, a, 2), to = Number(machine, a, 3), end = Number(machine, a, 4); return [to + (x - lo) * (end - to) / (hi - lo)]; });
        Define(math, "isnan", (machine, a) => [double.IsNaN(Number(machine, a, 0))]);
        Define(math, "isinf", (machine, a) => [double.IsInfinity(Number(machine, a, 0))]);
        Define(math, "isfinite", (machine, a) => [double.IsFinite(Number(machine, a, 0))]);

        Define(m.Globals.Get("string").AsTable, "split", (machine, a) =>
        {
            var text = Text(machine, a, 0).ToLatin1(); var separator = Arg(a, 1).IsNil ? "," : Text(machine, a, 1).ToLatin1();
            var parts = separator.Length == 0 ? text.Select(c => c.ToString()).ToArray() : text.Split(separator);
            var result = new LuaTable();
            for (var i = 0; i < parts.Length; i++) result.Set(i + 1, LuaValue.FromString(parts[i]));
            return [result];
        });
        Define(m.Globals.Get("table").AsTable, "maxn", (machine, a) => [Table(machine, a, 0).Pairs().Where(p => p.Key.IsNumber).Select(p => p.Key.Number).DefaultIfEmpty(0).Max()]);

        var utf8 = Library(m, "utf8");
        utf8.Set("charpattern", LuaValue.FromString("[\0-\x7F\xC2-\xF4][\x80-\xBF]*"));
        Define(utf8, "char", (machine, a) => [new LuaString(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, a.Length).Select(i => char.ConvertFromUtf32(Int(machine, a, i))))))]);
        Define(utf8, "len", (machine, a) =>
        {
            var bytes = Text(machine, a, 0).Span; var count = 0;
            for (var i = Math.Max(1, Position(Int(machine, a, 1, 1), bytes.Length)) - 1; i < Position(Int(machine, a, 2, -1), bytes.Length);)
            {
                if (Rune.DecodeFromUtf8(bytes[i..], out _, out var size) != System.Buffers.OperationStatus.Done) return [LuaValue.Nil, i + 1];
                i += size; count++;
            }
            return [count];
        });
        Define(utf8, "codepoint", (machine, a) =>
        {
            var bytes = Text(machine, a, 0).Span; var first = Position(Int(machine, a, 1, 1), bytes.Length); var last = Position(Int(machine, a, 2, first), bytes.Length);
            var result = new List<LuaValue>();
            for (var i = first - 1; i < last;)
            {
                if (Rune.DecodeFromUtf8(bytes[i..], out var rune, out var size) != System.Buffers.OperationStatus.Done) throw machine.Error("invalid UTF-8 code");
                result.Add(rune.Value); i += size;
            }
            return result.ToArray();
        });
        Define(utf8, "offset", (machine, a) =>
        {
            var bytes = Text(machine, a, 0).Span; var n = Int(machine, a, 1); var at = Position(Int(machine, a, 2, n > 0 ? 1 : bytes.Length + 1), bytes.Length) - 1;
            static bool Continuation(ReadOnlySpan<byte> b, int i) => i < b.Length && (b[i] & 0xC0) == 0x80;
            if (n > 0) { n--; while (n > 0 && at < bytes.Length) { do at++; while (Continuation(bytes, at)); n--; } }
            else if (n < 0) while (n < 0 && at > 0) { do at--; while (at > 0 && Continuation(bytes, at)); n++; }
            else while (at > 0 && Continuation(bytes, at)) at--;
            return n == 0 ? [at + 1] : [LuaValue.Nil];
        });
    }
}
