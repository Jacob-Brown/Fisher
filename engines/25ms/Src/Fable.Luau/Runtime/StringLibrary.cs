using System.Text;

namespace Fable.Luau.Runtime;

public static partial class StandardLibrary
{
    private static int Position(int index, int length) => index < 0 ? Math.Max(0, length + index + 1) : index;

    private static void InstallString(LuaMachine m)
    {
        var text = Library(m, "string");
        m.StringMetatable = new LuaTable();
        m.StringMetatable.Set("__index", text);
        Define(text, "len", (machine, a) => [Text(machine, a, 0).Length]);
        Define(text, "sub", (machine, a) =>
        {
            var value = Text(machine, a, 0);
            var first = Math.Max(1, Position(Int(machine, a, 1), value.Length));
            var last = Math.Min(value.Length, Position(Int(machine, a, 2, -1), value.Length));
            var length = Math.Max(0, last - first + 1);
            machine.Budget.Allocate(length);
            return [value.Substring(first - 1, length)];
        });
        Define(text, "byte", (machine, a) =>
        {
            var value = Text(machine, a, 0); var index = Int(machine, a, 1, 1);
            var first = Math.Max(1, Position(index, value.Length));
            var last = Math.Min(value.Length, Position(Int(machine, a, 2, index), value.Length));
            var length = Math.Max(0, last - first + 1);
            machine.Budget.Allocate(length * 32L);
            var result = new LuaValue[length];
            for (var i = 0; i < result.Length; i++) result[i] = value[first + i - 1];
            return result;
        });
        Define(text, "char", (machine, a) =>
        {
            machine.Budget.Allocate(a.Length);
            var result = new byte[a.Length];
            for (var i = 0; i < result.Length; i++) { var n = Int(machine, a, i); if ((uint)n > 255) throw machine.Error("invalid character value"); result[i] = (byte)n; }
            return [new LuaString(result)];
        });
        Define(text, "rep", (machine, a) =>
        {
            var value = Text(machine, a, 0); var count = Math.Max(0, Int(machine, a, 1));
            var length = (long)value.Length * count;
            machine.Budget.Allocate(length);
            if (length > int.MaxValue) throw machine.Error("string too large");
            var result = new byte[(int)length];
            for (var i = 0; i < count; i++) { machine.Budget.Tick(); value.Span.CopyTo(result.AsSpan(i * value.Length)); }
            return [new LuaString(result)];
        });
        foreach (var name in new[] { "lower", "upper", "reverse" }) Define(text, name, (machine, a) =>
        {
            var value = Text(machine, a, 0); machine.Budget.Allocate(value.Length); var data = value.Span.ToArray();
            if (name == "reverse") Array.Reverse(data);
            else for (var i = 0; i < data.Length; i++) if (name == "lower" && data[i] is >= 65 and <= 90 || name == "upper" && data[i] is >= 97 and <= 122) data[i] = (byte)(name == "lower" ? data[i] + 32 : data[i] - 32);
            return [new LuaString(data)];
        });
        Define(text, "find", (machine, a) => Find(machine, a, true));
        Define(text, "match", (machine, a) => Find(machine, a, false));
        Define(text, "gsub", GSub);
        Define(text, "format", Format);
        Define(text, "gmatch", (machine, a) =>
        {
            var source = Text(machine, a, 0).ToLatin1(); var pattern = Text(machine, a, 1).ToLatin1(); var position = 0; var lastEnd = -1;
            return [new LuaBuiltin("gmatch_iterator", (inner, _) =>
            {
                var matcher = new LuaPattern(inner, source, pattern);
                while (position <= source.Length)
                {
                    inner.Budget.Tick(); var end = matcher.MatchAt(position, 0);
                    if (end >= 0 && end != lastEnd) { var start = position; position = end; lastEnd = end; return matcher.Captures(start, end, true); }
                    position++;
                }
                return [];
            })];
        });
        Define(text, "pack", Pack);
        Define(text, "unpack", Unpack);
        Define(text, "packsize", PackSize);
    }

    private static LuaValue[] Format(LuaMachine m, LuaValue[] a)
    {
        var format = Text(m, a, 0).ToLatin1(); var output = new StringBuilder(); var argument = 1;
        for (var i = 0; i < format.Length; i++)
        {
            m.Budget.Tick();
            if (format[i] != '%') { output.Append(format[i]); continue; }
            if (++i == format.Length) throw m.Error("incomplete format");
            if (format[i] == '%') { output.Append('%'); continue; }
            var left = false; var plus = false; var space = false; var zero = false; var alternate = false;
            while (i < format.Length && "-+ 0#".Contains(format[i]))
            {
                left |= format[i] == '-'; plus |= format[i] == '+'; space |= format[i] == ' '; zero |= format[i] == '0'; alternate |= format[i] == '#'; i++;
            }
            var width = 0;
            while (i < format.Length && char.IsAsciiDigit(format[i])) { width = checked(width * 10 + format[i++] - '0'); if (width > 99) throw m.Error("format width too long"); }
            var precision = -1;
            if (i < format.Length && format[i] == '.')
            {
                precision = 0; i++;
                while (i < format.Length && char.IsAsciiDigit(format[i])) { precision = checked(precision * 10 + format[i++] - '0'); if (precision > 99) throw m.Error("format precision too long"); }
            }
            if (i == format.Length || argument >= a.Length) throw m.Error("missing format argument");
            var conversion = format[i]; var numeric = false; string body;
            switch (conversion)
            {
                case 's': case '*':
                    body = conversion == '*' ? m.ToLuaString(a[argument++]).ToLatin1() : Text(m, a, argument++).ToLatin1();
                    if (precision >= 0 && body.Length > precision) body = body[..precision];
                    break;
                case 'q': body = Text(m, a, argument++).ToLiteral(); break;
                case 'c': body = ((char)(Int(m, a, argument++) & 255)).ToString(); break;
                case 'd': case 'i': case 'u': case 'x': case 'X': case 'o':
                {
                    var n = Number(m, a, argument++);
                    if (!double.IsFinite(n) || n < long.MinValue || n >= 9223372036854775808.0) throw m.Error("format integer out of range");
                    var integral = (long)n; var bits = unchecked((ulong)integral); numeric = true;
                    if (conversion is 'd' or 'i') body = Math.Abs((decimal)integral).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    else body = conversion == 'u' ? bits.ToString(System.Globalization.CultureInfo.InvariantCulture) : conversion == 'o' ? Convert.ToString(integral, 8) : bits.ToString(conversion.ToString(), System.Globalization.CultureInfo.InvariantCulture);
                    if (precision >= 0) { body = precision == 0 && integral == 0 ? "" : body.PadLeft(precision, '0'); zero = false; }
                    if (conversion is 'd' or 'i') body = (integral < 0 ? "-" : plus ? "+" : space ? " " : "") + body;
                    else if (alternate && integral != 0) body = (conversion == 'x' ? "0x" : conversion == 'X' ? "0X" : conversion == 'o' ? "0" : "") + body;
                    break;
                }
                case 'f': case 'F': case 'e': case 'E': case 'g': case 'G':
                {
                    numeric = true;
                    var n = Number(m, a, argument++); var digits = precision < 0 ? 6 : conversion is 'g' or 'G' ? Math.Max(1, precision) : precision;
                    body = n.ToString(conversion + digits.ToString(System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
                    var exponent = body.IndexOfAny(['e', 'E']);
                    if (exponent >= 0)
                    {
                        var power = int.Parse(body[(exponent + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                        body = body[..(exponent + 1)] + (power < 0 ? "-" : "+") + Math.Abs(power).ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
                    }
                    if (alternate && !body.Contains('.')) body = exponent >= 0 ? body.Insert(exponent, ".") : body + ".";
                    if (n >= 0 && !double.IsNegative(n)) body = (plus ? "+" : space ? " " : "") + body;
                    break;
                }
                default: throw new AnalysisException("STRING_FORMAT", $"Format conversion '%{conversion}' has no established model.");
            }
            var padding = Math.Max(0, width - body.Length);
            m.Budget.Allocate(body.Length + padding);
            if (left) output.Append(body).Append(' ', padding);
            else if (zero && numeric && padding > 0)
            {
                var sign = body.Length > 0 && body[0] is '-' or '+' or ' ' ? 1 : body.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
                output.Append(body.AsSpan(0, sign)).Append('0', padding).Append(body.AsSpan(sign));
            }
            else output.Append(' ', padding).Append(body);
        }
        return [LuaValue.FromString(output.ToString())];
    }

    private static LuaValue[] Find(LuaMachine m, LuaValue[] a, bool indices)
    {
        var source = Text(m, a, 0).ToLatin1(); var pattern = Text(m, a, 1).ToLatin1();
        var start = Math.Max(0, Position(Int(m, a, 2, 1), source.Length) - 1);
        if (start > source.Length) return [LuaValue.Nil];
        if (indices && Arg(a, 3).IsTruthy)
        {
            var found = source.IndexOf(pattern, start, StringComparison.Ordinal);
            return found < 0 ? [LuaValue.Nil] : [found + 1, found + pattern.Length];
        }
        var matcher = new LuaPattern(m, source, pattern);
        var anchored = pattern.StartsWith('^');
        for (var at = start; at <= source.Length; at++)
        {
            m.Budget.Tick(); var end = matcher.MatchAt(at, anchored ? 1 : 0);
            if (end >= 0) return indices ? new LuaValue[] { at + 1, end }.Concat(matcher.Captures(at, end, false)).ToArray() : matcher.Captures(at, end, true);
            if (anchored) break;
        }
        return [LuaValue.Nil];
    }

    private static LuaValue[] GSub(LuaMachine m, LuaValue[] a)
    {
        var source = Text(m, a, 0).ToLatin1(); var pattern = Text(m, a, 1).ToLatin1(); var replacement = Arg(a, 2);
        var limit = Int(m, a, 3, source.Length + 1); var count = 0; var position = 0; var lastEnd = -1;
        var result = new StringBuilder(); var matcher = new LuaPattern(m, source, pattern); var anchored = pattern.StartsWith('^');
        while (count < limit && position <= source.Length)
        {
            m.Budget.Tick();
            var end = matcher.MatchAt(position, anchored ? 1 : 0);
            if (end >= 0 && end != lastEnd)
            {
                var whole = source[position..end]; var captures = matcher.Captures(position, end, true); LuaValue value;
                if (replacement.IsFunction) value = m.Call1(replacement, captures);
                else if (replacement.IsTable) value = m.Index(replacement, captures[0]);
                else if (replacement.Kind is ValueKind.String or ValueKind.Number)
                {
                    var rep = Text(m, [replacement], 0).ToLatin1(); var builder = new StringBuilder();
                    // Charged before it is built: a short replacement can repeat a long match many times.
                    void Add(string part) { m.Budget.Allocate(part.Length); if ((long)builder.Length + part.Length > 1 << 29) m.Budget.Allocate((long)builder.Length + part.Length); builder.Append(part); }
                    for (var i = 0; i < rep.Length; i++)
                    {
                        if (rep[i] != '%') { builder.Append(rep[i]); continue; }
                        if (++i >= rep.Length) throw m.Error("invalid use of '%' in replacement string");
                        var c = rep[i];
                        if (c == '%') builder.Append('%');
                        else if (c == '0') Add(whole);
                        else if (c is >= '1' and <= '9') Add(Text(m, [matcher.Capture(c - '1', position, end)], 0).ToLatin1());
                        else throw m.Error("invalid use of '%' in replacement string");
                    }
                    value = LuaValue.FromString(builder.ToString());
                }
                else throw m.Error("invalid replacement value");
                var added = value.IsNil || value.Equals(LuaValue.False) ? whole : Text(m, [value], 0).ToLatin1();
                m.Budget.Allocate(added.Length);
                result.Append(added); count++; position = end; lastEnd = end;
            }
            else if (position < source.Length) { m.Budget.Allocate(1); result.Append(source[position++]); }
            else break;
            if (anchored) break;
        }
        m.Budget.Allocate(source.Length - position);
        result.Append(source.AsSpan(position));
        return [LuaValue.FromString(result.ToString()), count];
    }
}
