using System.Globalization;
using System.Text;

namespace Fable.Luau.Syntax;

public enum TokenKind
{
    EndOfFile, Name, Number, String,
    /// <summary>Interpolated string without expressions; <c>InterpBegin</c>/<c>InterpMid</c>/<c>InterpEnd</c> bracket expression parts.</summary>
    InterpSimple, InterpBegin, InterpMid, InterpEnd,
    And, Break, Do, Else, ElseIf, End, False, For, Function, If, In, Local, Nil, Not, Or, Repeat, Return, Then, True, Until, While,
    Plus, Minus, Star, Slash, DoubleSlash, Percent, Caret, Hash, Ampersand, Pipe, Question,
    Equal, NotEqual, LessEqual, GreaterEqual, Less, Greater, Assign,
    LParen, RParen, LBrace, RBrace, LBracket, RBracket, Semicolon, Colon, DoubleColon, Comma, Dot, Concat, Ellipsis, Arrow, At,
    PlusAssign, MinusAssign, StarAssign, SlashAssign, DoubleSlashAssign, PercentAssign, CaretAssign, ConcatAssign,
}

public readonly record struct Token(TokenKind Kind, int Start, int End, string? Name = null, double Number = 0, LuaString? Value = null);

/// <summary>Luau lexer. Strings are decoded to exact bytes; numeric spellings follow the Luau reader (underscores, hex, binary).</summary>
public sealed class Lexer
{
    private static readonly Dictionary<string, TokenKind> Keywords = new(StringComparer.Ordinal)
    {
        ["and"] = TokenKind.And, ["break"] = TokenKind.Break, ["do"] = TokenKind.Do, ["else"] = TokenKind.Else,
        ["elseif"] = TokenKind.ElseIf, ["end"] = TokenKind.End, ["false"] = TokenKind.False, ["for"] = TokenKind.For,
        ["function"] = TokenKind.Function, ["if"] = TokenKind.If, ["in"] = TokenKind.In, ["local"] = TokenKind.Local,
        ["nil"] = TokenKind.Nil, ["not"] = TokenKind.Not, ["or"] = TokenKind.Or, ["repeat"] = TokenKind.Repeat,
        ["return"] = TokenKind.Return, ["then"] = TokenKind.Then, ["true"] = TokenKind.True, ["until"] = TokenKind.Until,
        ["while"] = TokenKind.While,
    };

    private readonly string _text;
    private int _pos;
    private readonly List<bool> _braces = [];
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

    private Lexer(string text) => _text = text;

    public static List<Token> Tokenize(string text, WorkBudget? budget = null)
    {
        var lexer = new Lexer(text);
        var tokens = new List<Token>(text.Length / 3);
        while (true)
        {
            var token = lexer.Next();
            budget?.Tick(Math.Max(1, token.End - token.Start));
            budget?.Allocate(64);
            tokens.Add(token);
            if (token.Kind == TokenKind.EndOfFile) return tokens;
        }
    }

    private char Peek(int ahead = 0) => _pos + ahead < _text.Length ? _text[_pos + ahead] : '\0';

    private AnalysisException Error(string message, int at) => new("LUA_LEX", $"{SourcePosition.Describe(_text, at)}: {message}", at);

    private Token Next()
    {
        SkipTrivia();
        var start = _pos;
        if (_pos >= _text.Length) return new(TokenKind.EndOfFile, start, start);
        var c = _text[_pos];
        if (char.IsAsciiLetter(c) || c == '_')
        {
            while (_pos < _text.Length && (char.IsAsciiLetterOrDigit(_text[_pos]) || _text[_pos] == '_')) _pos++;
            var word = _text.Substring(start, _pos - start);
            if (Keywords.TryGetValue(word, out var keyword)) return new(keyword, start, _pos);
            if (!_names.TryGetValue(word, out var interned)) _names[word] = interned = word;
            return new(TokenKind.Name, start, _pos, interned);
        }
        if (char.IsAsciiDigit(c) || c == '.' && char.IsAsciiDigit(Peek(1))) return ReadNumber(start);
        switch (c)
        {
            case '"': case '\'':
            {
                var quoted = ReadQuoted(c);
                return new Token(TokenKind.String, start, _pos, Value: quoted);
            }
            case '`': _pos++; return ReadInterpolated(start, true);
            case '[':
                if (Peek(1) == '[' || Peek(1) == '=')
                {
                    var level = LongBracketLevel();
                    if (level >= 0) { var value = ReadLongBracket(level); return new(TokenKind.String, start, _pos, Value: value); }
                }
                _pos++; return new(TokenKind.LBracket, start, _pos);
            case '{': _pos++; _braces.Add(false); return new(TokenKind.LBrace, start, _pos);
            case '}':
                _pos++;
                if (_braces.Count > 0)
                {
                    var interpolation = _braces[^1];
                    _braces.RemoveAt(_braces.Count - 1);
                    if (interpolation) return ReadInterpolated(start, false);
                }
                return new(TokenKind.RBrace, start, _pos);
        }
        _pos++;
        TokenKind Op(TokenKind kind, int extra = 0) { _pos += extra; return kind; }
        var kindOf = c switch
        {
            '+' => Peek() == '=' ? Op(TokenKind.PlusAssign, 1) : TokenKind.Plus,
            '-' => Peek() == '=' ? Op(TokenKind.MinusAssign, 1) : Peek() == '>' ? Op(TokenKind.Arrow, 1) : TokenKind.Minus,
            '*' => Peek() == '=' ? Op(TokenKind.StarAssign, 1) : TokenKind.Star,
            '/' => Peek() == '/' ? (Peek(1) == '=' ? Op(TokenKind.DoubleSlashAssign, 2) : Op(TokenKind.DoubleSlash, 1)) : Peek() == '=' ? Op(TokenKind.SlashAssign, 1) : TokenKind.Slash,
            '%' => Peek() == '=' ? Op(TokenKind.PercentAssign, 1) : TokenKind.Percent,
            '^' => Peek() == '=' ? Op(TokenKind.CaretAssign, 1) : TokenKind.Caret,
            '#' => TokenKind.Hash,
            '&' => TokenKind.Ampersand,
            '|' => TokenKind.Pipe,
            '?' => TokenKind.Question,
            '=' => Peek() == '=' ? Op(TokenKind.Equal, 1) : TokenKind.Assign,
            '~' => Peek() == '=' ? Op(TokenKind.NotEqual, 1) : throw Error("unexpected '~'", start),
            '<' => Peek() == '=' ? Op(TokenKind.LessEqual, 1) : TokenKind.Less,
            '>' => Peek() == '=' ? Op(TokenKind.GreaterEqual, 1) : TokenKind.Greater,
            '(' => TokenKind.LParen,
            ')' => TokenKind.RParen,
            ']' => TokenKind.RBracket,
            ';' => TokenKind.Semicolon,
            ':' => Peek() == ':' ? Op(TokenKind.DoubleColon, 1) : TokenKind.Colon,
            ',' => TokenKind.Comma,
            '@' => TokenKind.At,
            '.' => Peek() == '.' ? (Peek(1) == '.' ? Op(TokenKind.Ellipsis, 2) : Peek(1) == '=' ? Op(TokenKind.ConcatAssign, 2) : Op(TokenKind.Concat, 1)) : TokenKind.Dot,
            _ => throw Error($"unexpected character 0x{(int)c:X2}", start),
        };
        return new(kindOf, start, _pos);
    }

    private void SkipTrivia()
    {
        while (_pos < _text.Length)
        {
            var c = _text[_pos];
            if (c is ' ' or '\t' or '\r' or '\n' or '\f' or '\v') { _pos++; continue; }
            if (c == '-' && Peek(1) == '-')
            {
                _pos += 2;
                if (Peek() == '[')
                {
                    var level = LongBracketLevel();
                    if (level >= 0) { ReadLongBracket(level); continue; }
                }
                while (_pos < _text.Length && _text[_pos] != '\n' && _text[_pos] != '\r') _pos++;
                continue;
            }
            break;
        }
    }

    /// <summary>Level of a long bracket opening at the current position, or -1 when it is not one.</summary>
    private int LongBracketLevel()
    {
        var p = _pos + 1;
        var level = 0;
        while (p < _text.Length && _text[p] == '=') { level++; p++; }
        return p < _text.Length && _text[p] == '[' ? level : -1;
    }

    private LuaString ReadLongBracket(int level)
    {
        var start = _pos;
        _pos += level + 2;
        if (Peek() == '\r') { _pos++; if (Peek() == '\n') _pos++; }
        else if (Peek() == '\n') { _pos++; if (Peek() == '\r') _pos++; }
        var contentStart = _pos;
        while (_pos < _text.Length)
        {
            if (_text[_pos] == ']')
            {
                var p = _pos + 1;
                var n = 0;
                while (p < _text.Length && _text[p] == '=') { n++; p++; }
                if (n == level && p < _text.Length && _text[p] == ']')
                {
                    var value = LuaString.FromLatin1(_text.Substring(contentStart, _pos - contentStart));
                    _pos = p + 1;
                    return value;
                }
            }
            _pos++;
        }
        throw Error("unfinished long string or comment", start);
    }

    private Token ReadNumber(int start)
    {
        // Luau's reader: digits, '.', '_'; then an optional exponent sign; then any trailing alphanumerics.
        while (_pos < _text.Length && (char.IsAsciiDigit(_text[_pos]) || _text[_pos] is '.' or '_')) _pos++;
        if (Peek() is 'e' or 'E')
        {
            _pos++;
            if (Peek() is '+' or '-') _pos++;
        }
        while (_pos < _text.Length && (char.IsAsciiLetterOrDigit(_text[_pos]) || _text[_pos] == '_')) _pos++;
        var spelling = _text.Substring(start, _pos - start);
        if (!TryParseNumber(spelling, out var value)) throw Error($"malformed number '{spelling}'", start);
        return new(TokenKind.Number, start, _pos, Number: value);
    }

    /// <summary>Parses a Luau numeric literal spelling (also used for string-to-number coercion of literal syntax).</summary>
    public static bool TryParseNumber(string spelling, out double value)
    {
        value = 0;
        var clean = spelling.Replace("_", "", StringComparison.Ordinal);
        if (clean.Length == 0) return false;
        if (clean.Length > 2 && clean[0] == '0' && clean[1] is 'x' or 'X')
        {
            ulong result = 0;
            foreach (var ch in clean.AsSpan(2))
            {
                var digit = char.IsAsciiDigit(ch) ? ch - '0' : ch is >= 'a' and <= 'f' ? ch - 'a' + 10 : ch is >= 'A' and <= 'F' ? ch - 'A' + 10 : -1;
                if (digit < 0) return false;
                // Luau accepts overflow as a lint observation and keeps strtoull's saturated value.
                result = result > ulong.MaxValue >> 4 ? ulong.MaxValue : result << 4 | (uint)digit;
            }
            value = result;
            return true;
        }
        if (clean.Length > 2 && clean[0] == '0' && clean[1] is 'b' or 'B')
        {
            ulong result = 0;
            foreach (var ch in clean.AsSpan(2))
            {
                if (ch is not ('0' or '1')) return false;
                result = result > ulong.MaxValue >> 1 ? ulong.MaxValue : result << 1 | (uint)(ch - '0');
            }
            value = result;
            return true;
        }
        foreach (var ch in clean)
            if (!(char.IsAsciiDigit(ch) || ch is '.' or 'e' or 'E' or '+' or '-')) return false;
        return double.TryParse(clean, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value);
    }

    private LuaString ReadQuoted(char quote)
    {
        var start = _pos;
        _pos++;
        var bytes = new List<byte>();
        while (true)
        {
            if (_pos >= _text.Length) throw Error("unfinished string", start);
            var c = _text[_pos];
            if (c == quote) { _pos++; break; }
            if (c is '\n' or '\r') throw Error("unfinished string", start);
            if (c == '\\') { _pos++; ReadEscape(bytes, start); continue; }
            bytes.Add((byte)c);
            _pos++;
        }
        return new(bytes.ToArray());
    }

    private void ReadEscape(List<byte> bytes, int stringStart)
    {
        if (_pos >= _text.Length) throw Error("unfinished string", stringStart);
        var e = _text[_pos];
        switch (e)
        {
            case '\n': _pos++; if (Peek() == '\r') _pos++; bytes.Add((byte)'\n'); return;
            case '\r': _pos++; if (Peek() == '\n') _pos++; bytes.Add((byte)'\n'); return;
            case 'a': _pos++; bytes.Add(7); return;
            case 'b': _pos++; bytes.Add(8); return;
            case 'f': _pos++; bytes.Add(12); return;
            case 'n': _pos++; bytes.Add(10); return;
            case 'r': _pos++; bytes.Add(13); return;
            case 't': _pos++; bytes.Add(9); return;
            case 'v': _pos++; bytes.Add(11); return;
            case 'z':
                _pos++;
                while (_pos < _text.Length && _text[_pos] is ' ' or '\t' or '\r' or '\n' or '\f' or '\v') _pos++;
                return;
            case 'x':
            {
                _pos++;
                var value = 0;
                for (var i = 0; i < 2; i++)
                {
                    var h = Peek();
                    var digit = char.IsAsciiHexDigit(h) ? Convert.ToInt32(h.ToString(), 16) : throw Error("invalid hexadecimal escape", _pos);
                    value = value * 16 + digit;
                    _pos++;
                }
                bytes.Add((byte)value);
                return;
            }
            case 'u':
            {
                _pos++;
                if (Peek() != '{') throw Error("invalid unicode escape", _pos);
                _pos++;
                long code = 0;
                var digits = 0;
                while (char.IsAsciiHexDigit(Peek()))
                {
                    code = code * 16 + Convert.ToInt32(Peek().ToString(), 16);
                    if (code > 0x10FFFF) throw Error("unicode escape out of range", _pos);
                    digits++;
                    _pos++;
                }
                if (digits == 0 || Peek() != '}') throw Error("invalid unicode escape", _pos);
                _pos++;
                AppendUtf8(bytes, (int)code);
                return;
            }
            default:
                if (char.IsAsciiDigit(e))
                {
                    var value = 0;
                    for (var i = 0; i < 3 && char.IsAsciiDigit(Peek()); i++) { value = value * 10 + (Peek() - '0'); _pos++; }
                    if (value > 255) throw Error("decimal escape too large", _pos);
                    bytes.Add((byte)value);
                    return;
                }
                // Luau keeps the character of an unrecognised escape ("\H" is "H").
                bytes.Add((byte)e);
                _pos++;
                return;
        }
    }

    internal static void AppendUtf8(List<byte> bytes, int code)
    {
        if (code < 0x80) bytes.Add((byte)code);
        else if (code < 0x800) { bytes.Add((byte)(0xC0 | code >> 6)); bytes.Add((byte)(0x80 | code & 0x3F)); }
        else if (code < 0x10000) { bytes.Add((byte)(0xE0 | code >> 12)); bytes.Add((byte)(0x80 | code >> 6 & 0x3F)); bytes.Add((byte)(0x80 | code & 0x3F)); }
        else { bytes.Add((byte)(0xF0 | code >> 18)); bytes.Add((byte)(0x80 | code >> 12 & 0x3F)); bytes.Add((byte)(0x80 | code >> 6 & 0x3F)); bytes.Add((byte)(0x80 | code & 0x3F)); }
    }

    /// <summary>Reads one interpolated-string segment, starting after a backtick or after the closing brace of a part.</summary>
    private Token ReadInterpolated(int start, bool first)
    {
        var bytes = new List<byte>();
        while (true)
        {
            if (_pos >= _text.Length) throw Error("unfinished interpolated string", start);
            var c = _text[_pos];
            if (c == '`')
            {
                _pos++;
                return new(first ? TokenKind.InterpSimple : TokenKind.InterpEnd, start, _pos, Value: new(bytes.ToArray()));
            }
            if (c == '{')
            {
                if (Peek(1) == '{') throw Error("double braces are not permitted in interpolated strings", _pos);
                _pos++;
                _braces.Add(true);
                return new(first ? TokenKind.InterpBegin : TokenKind.InterpMid, start, _pos, Value: new(bytes.ToArray()));
            }
            if (c is '\n' or '\r') throw Error("unfinished interpolated string", start);
            if (c == '\\') { _pos++; ReadEscape(bytes, start); continue; }
            bytes.Add((byte)c);
            _pos++;
        }
    }
}

public static class SourcePosition
{
    public static (int Line, int Column) LineColumn(string text, int offset)
    {
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < offset && i < text.Length; i++)
            if (text[i] == '\n') { line++; lineStart = i + 1; }
        return (line, offset - lineStart + 1);
    }

    public static string Describe(string text, int offset)
    {
        var (line, column) = LineColumn(text, offset);
        return $"{line}:{column}";
    }

    public static string Excerpt(string text, int offset, int radius = 40)
    {
        var from = Math.Max(0, offset - radius);
        var to = Math.Min(text.Length, offset + radius);
        var builder = new StringBuilder();
        foreach (var c in text.AsSpan(from, to - from)) builder.Append(c is '\n' or '\r' or '\t' ? ' ' : c < 32 || c > 126 ? '?' : c);
        return builder.ToString();
    }
}
