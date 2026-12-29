using System.Buffers.Binary;
using System.Numerics;

namespace Fable.Luau.Runtime;

public static partial class StandardLibrary
{
    private readonly record struct PackField(char Kind, int Size, int Alignment, bool LittleEndian);

    private static IEnumerable<PackField> PackFields(LuaMachine m, string format)
    {
        var little = true; var alignment = 1;
        for (var i = 0; i < format.Length; i++)
        {
            m.Budget.Tick(); var c = format[i];
            if (char.IsWhiteSpace(c)) continue;
            if (c is '<' or '>' or '=') { little = c != '>'; continue; }
            var size = c switch { 'b' or 'B' or 'x' => 1, 'h' or 'H' => 2, 'l' or 'L' or 'd' or 'n' => 8, 'i' or 'I' or 'j' or 'J' or 'T' or 'f' => 4, 's' => 4, 'c' or 'z' => 0, '!' => 8, _ => -1 };
            if (size < 0) throw m.Error($"unsupported pack format '{c}'");
            if (c is 'i' or 'I' or 's' or 'c' or '!')
            {
                var first = i + 1;
                while (i + 1 < format.Length && char.IsAsciiDigit(format[i + 1])) i++;
                if (i >= first && !int.TryParse(format.AsSpan(first, i - first + 1), out size)) throw m.Error("pack size out of range");
                if (c == 'c' && i < first) throw m.Error("missing size for format 'c'");
            }
            if (c == '!') { if (size < 1 || size > 16 || !BitOperations.IsPow2(size)) throw m.Error("invalid alignment"); alignment = size; continue; }
            if (c is 'i' or 'I' or 's' && (size < 1 || size > 16)) throw m.Error("integral size out of limits");
            var align = c is 'c' or 'z' ? 1 : Math.Min(size, alignment);
            if (align < 1 || !BitOperations.IsPow2(align)) throw m.Error("format alignment is not a power of two");
            yield return new(c, size, align, little);
        }
    }

    private static int Padding(int position, int alignment) => (alignment - position % alignment) % alignment;

    private static LuaValue[] Pack(LuaMachine m, LuaValue[] a)
    {
        var result = new List<byte>(); var argument = 1;
        void Append(ReadOnlySpan<byte> bytes) { m.Budget.Allocate(bytes.Length); foreach (var b in bytes) result.Add(b); }
        foreach (var field in PackFields(m, Text(m, a, 0).ToLatin1()))
        {
            var pad = Padding(result.Count, field.Alignment);
            Append(new byte[pad]);
            if (field.Kind == 'x') { Append([0]); continue; }
            if (field.Kind is 'c' or 'z' or 's')
            {
                var value = Text(m, a, argument++);
                if (field.Kind == 'c')
                {
                    if (value.Length > field.Size) throw m.Error("string longer than given size");
                    Append(value.Span); Append(new byte[field.Size - value.Length]);
                }
                else if (field.Kind == 'z') { if (value.Span.Contains((byte)0)) throw m.Error("string contains zeros"); Append(value.Span); Append([0]); }
                else { Append(EncodeInteger(value.Length, field.Size, field.LittleEndian)); Append(value.Span); }
                continue;
            }
            var number = Number(m, a, argument++);
            if (field.Kind is 'f' or 'd' or 'n')
            {
                var bytes = new byte[field.Size];
                if (field.Kind == 'f') { if (field.LittleEndian) BinaryPrimitives.WriteSingleLittleEndian(bytes, (float)number); else BinaryPrimitives.WriteSingleBigEndian(bytes, (float)number); }
                else { if (field.LittleEndian) BinaryPrimitives.WriteDoubleLittleEndian(bytes, number); else BinaryPrimitives.WriteDoubleBigEndian(bytes, number); }
                Append(bytes);
            }
            else
            {
                if (!double.IsFinite(number) || number != Math.Truncate(number)) throw m.Error("number has no integer representation");
                var integer = new BigInteger(number);
                var signed = char.IsLower(field.Kind);
                var max = BigInteger.One << (field.Size * 8 - (signed ? 1 : 0));
                if (integer < (signed ? -max : 0) || integer >= max) throw m.Error("integer overflow");
                Append(EncodeInteger(integer, field.Size, field.LittleEndian));
            }
        }
        return [new LuaString(result.ToArray())];
    }

    private static byte[] EncodeInteger(BigInteger value, int size, bool little)
    {
        var result = new byte[size];
        if (value.Sign < 0) value += BigInteger.One << (size * 8);
        for (var i = 0; i < size; i++) { result[little ? i : size - 1 - i] = (byte)(value & 255); value >>= 8; }
        return result;
    }

    private static LuaValue[] Unpack(LuaMachine m, LuaValue[] a)
    {
        var bytes = Text(m, a, 1); var start = Position(Int(m, a, 2, 1), bytes.Length) - 1;
        if (start < 0 || start > bytes.Length) throw m.Error("initial position out of string");
        var position = start; var result = new List<LuaValue>();
        foreach (var field in PackFields(m, Text(m, a, 0).ToLatin1()))
        {
            position += Padding(position - start, field.Alignment);
            var size = field.Size;
            if (position > bytes.Length - size) throw m.Error("data string too short");
            if (field.Kind == 'z')
            {
                var end = position;
                while (end < bytes.Length && bytes[end] != 0) { end++; m.Budget.Tick(); }
                if (end == bytes.Length) throw m.Error("unfinished zero-terminated string");
                result.Add(bytes.Substring(position, end - position)); position = end + 1; continue;
            }
            var span = bytes.Span.Slice(position, size); position += size;
            if (field.Kind == 'x') continue;
            if (field.Kind == 'c') { result.Add(new LuaString(span.ToArray())); continue; }
            if (field.Kind is 'f' or 'd' or 'n')
            {
                result.Add(field.Kind == 'f' ? field.LittleEndian ? BinaryPrimitives.ReadSingleLittleEndian(span) : BinaryPrimitives.ReadSingleBigEndian(span) : field.LittleEndian ? BinaryPrimitives.ReadDoubleLittleEndian(span) : BinaryPrimitives.ReadDoubleBigEndian(span));
                continue;
            }
            var value = new BigInteger(span, isUnsigned: !char.IsLower(field.Kind) || field.Kind == 's', isBigEndian: !field.LittleEndian);
            if (field.Kind == 's')
            {
                if (value > bytes.Length - position || value < 0) throw m.Error("data string too short");
                result.Add(bytes.Substring(position, (int)value)); position += (int)value;
            }
            else result.Add((double)value);
        }
        result.Add(position + 1);
        return result.ToArray();
    }

    private static LuaValue[] PackSize(LuaMachine m, LuaValue[] a)
    {
        var size = 0;
        foreach (var field in PackFields(m, Text(m, a, 0).ToLatin1()))
        {
            if (field.Kind is 's' or 'z') throw m.Error("variable-length format");
            size = checked(size + Padding(size, field.Alignment) + field.Size);
        }
        return [size];
    }
}
