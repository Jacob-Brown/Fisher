// Adapted from the sibling IronBrewFable general Lua pattern model.
namespace Fable.Luau.Runtime;

/// <summary>Lua 5.1 pattern matching over byte strings (a direct port of the reference matcher's semantics).</summary>
internal sealed class LuaPattern
{
    private const int MaxCaptures = 32;
    private const int CapUnfinished = -1;
    private const int CapPosition = -2;
    private const int MaxDepth = 200;

    private readonly string _source;
    private readonly string _pattern;
    private readonly int[] _captureStart = new int[MaxCaptures];
    private readonly int[] _captureLength = new int[MaxCaptures];
    private int _level;
    private int _depth;
    private readonly LuaMachine _machine;

    public LuaPattern(LuaMachine machine, string source, string pattern)
    {
        _machine = machine; _source = source; _pattern = pattern;
    }

    public int CaptureCount => _level;

    /// <summary>Attempts a match starting exactly at <paramref name="start"/>; returns the end index or -1.</summary>
    public int MatchAt(int start, int patternStart)
    {
        _level = 0; _depth = 0;
        return Match(start, patternStart);
    }

    public LuaValue Capture(int index, int start, int end)
    {
        if (index >= _level)
        {
            if (index == 0) return _source[start..end];
            throw new LuaRuntimeException("invalid capture index");
        }
        var length = _captureLength[index];
        if (length == CapUnfinished) throw new LuaRuntimeException("unfinished capture");
        if (length == CapPosition) return (double)(_captureStart[index] + 1);
        return _source.Substring(_captureStart[index], length);
    }

    /// <summary>All captures of the last match, or the whole match when the pattern has none.</summary>
    public LuaValue[] Captures(int start, int end, bool wholeIfNone)
    {
        var count = _level == 0 && wholeIfNone ? 1 : _level;
        var result = new LuaValue[count];
        for (var i = 0; i < count; i++) result[i] = Capture(i, start, end);
        return result;
    }

    private int ClassEnd(int p)
    {
        if (p >= _pattern.Length) throw new LuaRuntimeException("malformed pattern (ends with '%')");
        var c = _pattern[p++];
        if (c == '%')
        {
            if (p >= _pattern.Length) throw new LuaRuntimeException("malformed pattern (ends with '%')");
            return p + 1;
        }
        if (c == '[')
        {
            if (p < _pattern.Length && _pattern[p] == '^') p++;
            do
            {
                if (p >= _pattern.Length) throw new LuaRuntimeException("malformed pattern (missing ']')");
                var d = _pattern[p++];
                if (d == '%')
                {
                    if (p >= _pattern.Length) throw new LuaRuntimeException("malformed pattern (missing ']')");
                    p++;
                }
            } while (p >= _pattern.Length || _pattern[p] != ']');
            return p + 1;
        }
        return p;
    }

    private static bool ClassMatches(char c, char classChar)
    {
        bool result;
        switch (char.ToLowerInvariant(classChar))
        {
            case 'a': result = char.IsAsciiLetter(c); break;
            case 'c': result = c < 32 || c == 127; break;
            case 'd': result = char.IsAsciiDigit(c); break;
            case 'g': result = c > 32 && c < 127; break;
            case 'l': result = char.IsAsciiLetterLower(c); break;
            case 'p': result = c is >= (char)33 and <= (char)47 or >= (char)58 and <= (char)64 or >= (char)91 and <= (char)96 or >= (char)123 and <= (char)126; break;
            case 's': result = c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v'; break;
            case 'u': result = char.IsAsciiLetterUpper(c); break;
            case 'w': result = char.IsAsciiLetterOrDigit(c); break;
            case 'x': result = char.IsAsciiHexDigit(c); break;
            case 'z': result = c == 0; break;
            default: return classChar == c;
        }
        return char.IsAsciiLetterUpper(classChar) ? !result : result;
    }

    private bool SetMatches(char c, int p, int end)
    {
        var negate = false;
        p++;
        if (_pattern[p] == '^') { negate = true; p++; }
        for (; p < end; p++)
        {
            if (_pattern[p] == '%')
            {
                p++;
                if (ClassMatches(c, _pattern[p])) return !negate;
            }
            else if (p + 2 < end && _pattern[p + 1] == '-')
            {
                if (_pattern[p] <= c && c <= _pattern[p + 2]) return !negate;
                p += 2;
            }
            else if (_pattern[p] == c) return !negate;
        }
        return negate;
    }

    private bool SingleMatches(int s, int p, int classEnd)
    {
        if (s >= _source.Length) return false;
        var c = _source[s];
        return _pattern[p] switch
        {
            '.' => true,
            '%' => ClassMatches(c, _pattern[p + 1]),
            '[' => SetMatches(c, p, classEnd - 1),
            _ => _pattern[p] == c
        };
    }

    private int Match(int s, int p)
    {
        if (++_depth > MaxDepth) throw new LuaRuntimeException("pattern too complex");
        try
        {
            while (true)
            {
                _machine.Budget.Tick();
                if (p >= _pattern.Length) return s;
                switch (_pattern[p])
                {
                    case '(':
                        if (p + 1 < _pattern.Length && _pattern[p + 1] == ')') return StartCapture(s, p + 2, CapPosition);
                        return StartCapture(s, p + 1, CapUnfinished);
                    case ')': return EndCapture(s, p + 1);
                    case '$' when p + 1 == _pattern.Length: return s == _source.Length ? s : -1;
                    case '%' when p + 1 < _pattern.Length && _pattern[p + 1] == 'b': return MatchBalance(s, p + 2);
                    case '%' when p + 1 < _pattern.Length && _pattern[p + 1] == 'f':
                    {
                        p += 2;
                        if (p >= _pattern.Length || _pattern[p] != '[') throw new LuaRuntimeException("missing '[' after '%f' in pattern");
                        var setEnd = ClassEnd(p);
                        var previous = s == 0 ? '\0' : _source[s - 1];
                        var current = s < _source.Length ? _source[s] : '\0';
                        if (!SetMatches(previous, p, setEnd - 1) && SetMatches(current, p, setEnd - 1)) { p = setEnd; continue; }
                        return -1;
                    }
                    case '%' when p + 1 < _pattern.Length && char.IsAsciiDigit(_pattern[p + 1]):
                    {
                        s = MatchBackReference(s, _pattern[p + 1]);
                        if (s == -1) return -1;
                        p += 2;
                        continue;
                    }
                }
                var classEnd = ClassEnd(p);
                var matches = SingleMatches(s, p, classEnd);
                var suffix = classEnd < _pattern.Length ? _pattern[classEnd] : '\0';
                switch (suffix)
                {
                    case '?':
                    {
                        if (matches)
                        {
                            var result = Match(s + 1, classEnd + 1);
                            if (result != -1) return result;
                        }
                        p = classEnd + 1;
                        continue;
                    }
                    case '+': return matches ? MaxExpand(s + 1, p, classEnd) : -1;
                    case '*': return MaxExpand(s, p, classEnd);
                    case '-': return MinExpand(s, p, classEnd);
                    default:
                        if (!matches) return -1;
                        s++; p = classEnd;
                        continue;
                }
            }
        }
        finally { _depth--; }
    }

    private int MaxExpand(int s, int p, int classEnd)
    {
        var count = 0;
        while (SingleMatches(s + count, p, classEnd)) { _machine.Budget.Tick(); count++; }
        while (count >= 0)
        {
            var result = Match(s + count, classEnd + 1);
            if (result != -1) return result;
            count--;
        }
        return -1;
    }

    private int MinExpand(int s, int p, int classEnd)
    {
        while (true)
        {
            var result = Match(s, classEnd + 1);
            if (result != -1) return result;
            if (SingleMatches(s, p, classEnd)) s++;
            else return -1;
        }
    }

    private int StartCapture(int s, int p, int kind)
    {
        if (_level >= MaxCaptures) throw new LuaRuntimeException("too many captures");
        _captureStart[_level] = s;
        _captureLength[_level] = kind;
        _level++;
        var result = Match(s, p);
        if (result == -1) _level--;
        return result;
    }

    private int EndCapture(int s, int p)
    {
        var open = -1;
        for (var level = _level - 1; level >= 0; level--)
            if (_captureLength[level] == CapUnfinished) { open = level; break; }
        if (open < 0) throw new LuaRuntimeException("invalid pattern capture");
        _captureLength[open] = s - _captureStart[open];
        var result = Match(s, p);
        if (result == -1) _captureLength[open] = CapUnfinished;
        return result;
    }

    private int MatchBalance(int s, int p)
    {
        if (p + 1 >= _pattern.Length) throw new LuaRuntimeException("missing arguments to '%b'");
        if (s >= _source.Length || _source[s] != _pattern[p]) return -1;
        var open = _pattern[p];
        var close = _pattern[p + 1];
        var depth = 1;
        for (var i = s + 1; i < _source.Length; i++)
        {
            _machine.Budget.Tick();
            var c = _source[i];
            if (c == close)
            {
                if (--depth == 0) return Match(i + 1, p + 2);
            }
            else if (c == open) depth++;
        }
        return -1;
    }

    private int MatchBackReference(int s, char digit)
    {
        var index = digit - '1';
        if (index < 0 || index >= _level || _captureLength[index] == CapUnfinished) throw new LuaRuntimeException("invalid capture index");
        var length = _captureLength[index];
        if (_source.Length - s >= length && string.CompareOrdinal(_source, _captureStart[index], _source, s, length) == 0) return s + length;
        return -1;
    }
}
