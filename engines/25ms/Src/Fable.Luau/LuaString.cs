using System.Text;

namespace Fable.Luau;

/// <summary>An immutable Lua byte string. Source text is read as Latin-1, so one char is one byte throughout.</summary>
public sealed class LuaString : IEquatable<LuaString>, IComparable<LuaString>
{
    private readonly byte[] _bytes;
    private int _hash;

    public static readonly LuaString Empty = new([]);

    /// <summary>Takes ownership of <paramref name="bytes"/>; callers hand over fresh arrays.</summary>
    public LuaString(byte[] bytes) => _bytes = bytes;

    public static LuaString FromLatin1(string text) => new(Encoding.Latin1.GetBytes(text));

    public ReadOnlySpan<byte> Span => _bytes;
    public byte[] Bytes => (byte[])_bytes.Clone();
    public int Length => _bytes.Length;
    public byte this[int index] => _bytes[index];

    public string ToLatin1() => Encoding.Latin1.GetString(_bytes);

    public LuaString Substring(int start, int length) => length <= 0 ? Empty : new(_bytes.AsSpan(start, length).ToArray());

    public static LuaString Concat(LuaString a, LuaString b)
    {
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        var result = new byte[a.Length + b.Length];
        a._bytes.CopyTo(result, 0);
        b._bytes.CopyTo(result, a.Length);
        return new(result);
    }

    public bool Equals(LuaString? other) =>
        other is not null && (ReferenceEquals(this, other) || GetHashCode() == other.GetHashCode() && _bytes.AsSpan().SequenceEqual(other._bytes));

    public override bool Equals(object? obj) => obj is LuaString other && Equals(other);

    public override int GetHashCode()
    {
        if (_hash != 0) return _hash;
        var hash = new HashCode();
        hash.AddBytes(_bytes);
        var value = hash.ToHashCode();
        return _hash = value == 0 ? 1 : value;
    }

    /// <summary>Lua string ordering compares bytes as unsigned characters.</summary>
    public int CompareTo(LuaString? other) => other is null ? 1 : _bytes.AsSpan().SequenceCompareTo(other._bytes);

    public override string ToString() => ToLatin1();

    /// <summary>Lua source literal, escaping every byte that is not printable ASCII.</summary>
    public string ToLiteral()
    {
        var builder = new StringBuilder(_bytes.Length + 2);
        builder.Append('"');
        for (var i = 0; i < _bytes.Length; i++)
        {
            var b = _bytes[i];
            switch (b)
            {
                case (byte)'"': builder.Append("\\\""); break;
                case (byte)'\\': builder.Append("\\\\"); break;
                case (byte)'\n': builder.Append("\\n"); break;
                case (byte)'\r': builder.Append("\\r"); break;
                case (byte)'\t': builder.Append("\\t"); break;
                case 0: builder.Append(i + 1 < _bytes.Length && char.IsAsciiDigit((char)_bytes[i + 1]) ? "\\000" : "\\0"); break;
                default:
                    if (b is >= 32 and < 127) builder.Append((char)b);
                    else if (i + 1 < _bytes.Length && char.IsAsciiDigit((char)_bytes[i + 1])) builder.Append('\\').Append(b.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
                    else builder.Append('\\').Append(b.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    public static bool operator ==(LuaString? a, LuaString? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(LuaString? a, LuaString? b) => !(a == b);
}
