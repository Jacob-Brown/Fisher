using System.Globalization;

namespace Fable.Luau;

/// <summary>Number conversions with Luau semantics (shortest round-trip digits, Luau's fixed/scientific switch).</summary>
public static class LuaNumber
{
    /// <summary><c>tostring(n)</c> as Luau prints it.</summary>
    public static string ToLuauString(double value)
    {
        if (double.IsNaN(value)) return double.IsNegative(value) ? "-nan" : "nan";
        if (double.IsPositiveInfinity(value)) return "inf";
        if (double.IsNegativeInfinity(value)) return "-inf";
        if (value == 0) return double.IsNegative(value) ? "-0" : "0";
        // Shortest digits that round-trip.
        var shortest = value.ToString("R", CultureInfo.InvariantCulture);
        var negative = value < 0;
        var (digits, exponent) = Decompose(shortest.TrimStart('-'));
        string body;
        if (exponent >= -6 && exponent < 21)
        {
            if (exponent >= digits.Length - 1) body = digits + new string('0', exponent - digits.Length + 1);
            else if (exponent >= 0) body = digits[..(exponent + 1)] + "." + digits[(exponent + 1)..];
            else body = "0." + new string('0', -exponent - 1) + digits;
        }
        else
        {
            var mantissa = digits.Length == 1 ? digits : digits[0] + "." + digits[1..];
            var sign = exponent < 0 ? "-" : "+";
            var magnitude = Math.Abs(exponent).ToString(CultureInfo.InvariantCulture);
            if (magnitude.Length < 2) magnitude = "0" + magnitude;
            body = mantissa + "e" + sign + magnitude;
        }
        return negative ? "-" + body : body;
    }

    /// <summary>Splits a round-trip spelling into significant digits and the decimal exponent of the first digit.</summary>
    private static (string Digits, int Exponent) Decompose(string text)
    {
        var exponent = 0;
        var e = text.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            text = text[..e];
        }
        var dot = text.IndexOf('.');
        var integerPart = dot >= 0 ? text[..dot] : text;
        var fraction = dot >= 0 ? text[(dot + 1)..] : "";
        var all = integerPart + fraction;
        var leading = 0;
        while (leading < all.Length - 1 && all[leading] == '0') leading++;
        var digits = all[leading..].TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        exponent += integerPart.Length - 1 - leading;
        return (digits, exponent);
    }

    /// <summary>A source literal that parses back to exactly <paramref name="value"/> in Lua 5.1 and Luau.</summary>
    public static string ToSourceLiteral(double value)
    {
        if (double.IsNaN(value)) return "0/0";
        if (double.IsPositiveInfinity(value)) return "math.huge";
        if (double.IsNegativeInfinity(value)) return "-math.huge";
        if (value == 0) return double.IsNegative(value) ? "-0" : "0";
        if (Math.Abs(value) < 9007199254740992.0 && value == Math.Floor(value)) return ((long)value).ToString(CultureInfo.InvariantCulture);
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.Replace("E+", "e+", StringComparison.Ordinal).Replace("E-", "e-", StringComparison.Ordinal);
    }

    /// <summary>Lua string-to-number coercion (<c>tonumber</c> with base 10 rules plus hexadecimal), surrounding whitespace allowed.</summary>
    public static bool TryParse(LuaString text, out double value)
    {
        value = 0;
        var s = text.ToLatin1().Trim(' ', '\t', '\n', '\r', '\f', '\v');
        if (s.Length == 0) return false;
        var negative = false;
        var body = s;
        if (body[0] is '-' or '+')
        {
            negative = body[0] == '-';
            body = body[1..];
        }
        if (body.Length > 2 && body[0] == '0' && body[1] is 'x' or 'X')
        {
            ulong result = 0;
            foreach (var ch in body.AsSpan(2))
            {
                if (!char.IsAsciiHexDigit(ch)) return false;
                result = unchecked(result * 16 + (ulong)Convert.ToInt32(ch.ToString(), 16));
            }
            value = negative ? -(double)result : result;
            return true;
        }
        foreach (var ch in body)
            if (!(char.IsAsciiDigit(ch) || ch is '.' or 'e' or 'E' or '+' or '-')) return body is "inf" or "nan" ? false : false;
        if (!double.TryParse(body, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var parsed)) return false;
        value = negative ? -parsed : parsed;
        return true;
    }
}
