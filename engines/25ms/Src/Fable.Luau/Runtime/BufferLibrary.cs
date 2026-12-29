using System.Buffers.Binary;

namespace Fable.Luau.Runtime;

public static partial class StandardLibrary
{
    private static LuaBuffer Buffer(LuaMachine m, LuaValue[] a, int i)
    {
        var value = Arg(a, i);
        value.RequireResolved("Buffer argument");
        return value.Kind == ValueKind.Buffer ? value.AsBuffer : throw m.Error("buffer expected");
    }

    private static Span<byte> BufferRange(LuaMachine m, LuaValue[] a, int length)
    {
        var buffer = Buffer(m, a, 0);
        var offset = Int(m, a, 1);
        if (offset < 0 || length < 0 || offset > buffer.Length - length) throw m.Error("buffer access out of bounds");
        return buffer.Data.AsSpan(offset, length);
    }

    private static void InstallBuffer(LuaMachine m)
    {
        var buffer = Library(m, "buffer");
        Define(buffer, "create", (machine, a) =>
        {
            var size = Int(machine, a, 0);
            if (size < 0) throw machine.Error("invalid buffer size");
            machine.Budget.Allocate(size);
            return [LuaValue.FromBuffer(new(new byte[size]))];
        });
        Define(buffer, "fromstring", (machine, a) => { var text = Text(machine, a, 0); machine.Budget.Allocate(text.Length); return [LuaValue.FromBuffer(new(text.Span.ToArray()))]; });
        Define(buffer, "tostring", (machine, a) => { var b = Buffer(machine, a, 0); machine.Budget.Allocate(b.Length); return [new LuaString(b.Data.ToArray())]; });
        Define(buffer, "len", (machine, a) => [Buffer(machine, a, 0).Length]);
        foreach (var (name, size) in new[] { ("u8", 1), ("i8", 1), ("u16", 2), ("i16", 2), ("u32", 4), ("i32", 4), ("f32", 4), ("f64", 8) })
        {
            Define(buffer, "read" + name, (machine, a) =>
            {
                var span = BufferRange(machine, a, size);
                return [name switch
                {
                    "u8" => span[0], "i8" => unchecked((sbyte)span[0]),
                    "u16" => BinaryPrimitives.ReadUInt16LittleEndian(span), "i16" => BinaryPrimitives.ReadInt16LittleEndian(span),
                    "u32" => BinaryPrimitives.ReadUInt32LittleEndian(span), "i32" => BinaryPrimitives.ReadInt32LittleEndian(span),
                    "f32" => BinaryPrimitives.ReadSingleLittleEndian(span), "f64" => BinaryPrimitives.ReadDoubleLittleEndian(span),
                    _ => throw new InvalidOperationException(),
                }];
            });
            Define(buffer, "write" + name, (machine, a) =>
            {
                var span = BufferRange(machine, a, size);
                var value = Number(machine, a, 2);
                var bits = UInt(machine, a, 2);
                switch (name)
                {
                    case "u8": case "i8": span[0] = unchecked((byte)bits); break;
                    case "u16": case "i16": BinaryPrimitives.WriteUInt16LittleEndian(span, unchecked((ushort)bits)); break;
                    case "u32": case "i32": BinaryPrimitives.WriteUInt32LittleEndian(span, bits); break;
                    case "f32": BinaryPrimitives.WriteSingleLittleEndian(span, (float)value); break;
                    case "f64": BinaryPrimitives.WriteDoubleLittleEndian(span, value); break;
                }
                return [];
            });
        }
        Define(buffer, "readstring", (machine, a) => { var size = Int(machine, a, 2); var span = BufferRange(machine, a, size); machine.Budget.Allocate(size); return [new LuaString(span.ToArray())]; });
        Define(buffer, "writestring", (machine, a) => { var text = Text(machine, a, 2); var size = Int(machine, a, 3, text.Length); if (size > text.Length || size < 0) throw machine.Error("string access out of bounds"); text.Span[..size].CopyTo(BufferRange(machine, a, size)); return []; });
        Define(buffer, "copy", (machine, a) =>
        {
            var source = Buffer(machine, a, 2); var sourceOffset = Int(machine, a, 3, 0); var count = Int(machine, a, 4, source.Length - sourceOffset);
            if (sourceOffset < 0 || count < 0 || sourceOffset > source.Length - count) throw machine.Error("buffer access out of bounds");
            source.Data.AsSpan(sourceOffset, count).CopyTo(BufferRange(machine, a, count));
            machine.Budget.Tick(count);
            return [];
        });
        Define(buffer, "fill", (machine, a) =>
        {
            var count = Int(machine, a, 3, Buffer(machine, a, 0).Length - Int(machine, a, 1));
            BufferRange(machine, a, count).Fill(unchecked((byte)UInt(machine, a, 2)));
            machine.Budget.Tick(count);
            return [];
        });
    }
}
