using System.Runtime.CompilerServices;

namespace Fable.Luau.Runtime;

public enum ValueKind : byte { Nil, Boolean, Number, String, Table, Function, Buffer, Thread, Integer, Userdata, Unresolved, Vector, Symbolic }

/// <summary>A Lua value. Numbers are IEEE doubles; Luau 64-bit integers are a separate kind stored in the same bits.</summary>
public readonly struct LuaValue : IEquatable<LuaValue>
{
    public readonly object? Object;
    public readonly double Number;
    public readonly ValueKind Kind;

    private LuaValue(ValueKind kind, double number, object? obj)
    {
        Kind = kind;
        Number = number;
        Object = obj;
    }

    public static readonly LuaValue Nil = default;
    public static readonly LuaValue True = new(ValueKind.Boolean, 1, null);
    public static readonly LuaValue False = new(ValueKind.Boolean, 0, null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuaValue FromNumber(double value) => new(ValueKind.Number, value, null);
    public static LuaValue FromBool(bool value) => value ? True : False;
    public static LuaValue FromString(LuaString value) => new(ValueKind.String, 0, value);
    public static LuaValue FromString(string latin1) => new(ValueKind.String, 0, LuaString.FromLatin1(latin1));
    public static LuaValue FromTable(LuaTable value) => new(ValueKind.Table, 0, value);
    public static LuaValue FromFunction(LuaFunction value) => new(ValueKind.Function, 0, value);
    public static LuaValue FromBuffer(LuaBuffer value) => new(ValueKind.Buffer, 0, value);
    public static LuaValue FromThread(LuaThread value) => new(ValueKind.Thread, 0, value);
    public static LuaValue FromUserdata(LuaUserdata value) => new(ValueKind.Userdata, 0, value);
    public static LuaValue FromInteger(long value) => new(ValueKind.Integer, BitConverter.Int64BitsToDouble(value), null);
    public static LuaValue Unresolved(string dependency) => new(ValueKind.Unresolved, 0, new UnresolvedValue(dependency));
    /// <summary>A guest value the lifter only knows symbolically.</summary>
    public static LuaValue FromSymbol(X symbol) => new(ValueKind.Symbolic, 0, symbol);
    public bool IsSymbolic => Kind == ValueKind.Symbolic;
    public X AsSymbol => (X)Object!;
    public static LuaValue FromVector(System.Numerics.Vector3 vector) => new(ValueKind.Vector, 0, vector);
    public System.Numerics.Vector3 AsVector => (System.Numerics.Vector3)Object!;

    public void RequireResolved(string operation)
    {
        if (Kind == ValueKind.Symbolic) throw new AnalysisException("SYMBOLIC", $"{operation} depends on a guest value.");
        if (Kind == ValueKind.Unresolved && Object is UnresolvedValue unknown) throw new AnalysisException("ENV_DEPENDENCY", $"{operation} depends on unresolved {unknown.Dependency}.");
    }

    public static implicit operator LuaValue(double value) => FromNumber(value);
    public static implicit operator LuaValue(bool value) => FromBool(value);
    public static implicit operator LuaValue(LuaString value) => FromString(value);
    public static implicit operator LuaValue(string value) => FromString(value);
    public static implicit operator LuaValue(LuaTable value) => FromTable(value);
    public static implicit operator LuaValue(LuaFunction value) => FromFunction(value);

    public bool IsNil => Kind == ValueKind.Nil;
    public bool IsNumber => Kind == ValueKind.Number;
    public bool IsString => Kind == ValueKind.String;
    public bool IsTable => Kind == ValueKind.Table;
    public bool IsFunction => Kind == ValueKind.Function;
    /// <summary>Lua truthiness: only nil and false are false.</summary>
    public bool IsTruthy { get { RequireResolved("Truth test"); return Kind != ValueKind.Nil && !(Kind == ValueKind.Boolean && Number == 0); } }
    public bool AsBool => Number != 0;
    public LuaString AsString => (LuaString)Object!;
    public LuaTable AsTable => (LuaTable)Object!;
    public LuaFunction AsFunction => (LuaFunction)Object!;
    public LuaBuffer AsBuffer => (LuaBuffer)Object!;
    public LuaThread AsThread => (LuaThread)Object!;
    public long AsInteger => BitConverter.DoubleToInt64Bits(Number);

    public string TypeName => Kind switch
    {
        ValueKind.Nil => "nil", ValueKind.Boolean => "boolean", ValueKind.Number => "number", ValueKind.String => "string",
        ValueKind.Table => "table", ValueKind.Function => "function", ValueKind.Buffer => "buffer", ValueKind.Thread => "thread",
        ValueKind.Integer => "integer", ValueKind.Vector => "vector", ValueKind.Userdata => "userdata", _ => "unknown",
    };

    /// <summary>Raw equality (no metamethods).</summary>
    public bool Equals(LuaValue other)
    {
        if (Kind == ValueKind.Unresolved || other.Kind == ValueKind.Unresolved) { RequireResolved("Equality"); other.RequireResolved("Equality"); }
        if (Kind != other.Kind) return false;
        return Kind switch
        {
            ValueKind.Nil => true,
            ValueKind.Boolean => Number == other.Number,
            ValueKind.Number => Number == other.Number,
            ValueKind.Integer => AsInteger == other.AsInteger,
            ValueKind.String => ((LuaString)Object!).Equals((LuaString)other.Object!),
            ValueKind.Symbolic => Object!.Equals(other.Object),
            ValueKind.Vector => AsVector.X == other.AsVector.X && AsVector.Y == other.AsVector.Y && AsVector.Z == other.AsVector.Z,
            _ => ReferenceEquals(Object, other.Object),
        };
    }

    public override bool Equals(object? obj) => obj is LuaValue other && Equals(other);

    public override int GetHashCode() => Kind switch
    {
        ValueKind.Unresolved => throw new AnalysisException("ENV_DEPENDENCY", "A table key depends on an unresolved value."),
        ValueKind.Nil => 0,
        ValueKind.Boolean => Number.GetHashCode(),
        ValueKind.Number => Number == 0 ? 0 : Number.GetHashCode(),
        ValueKind.Integer => AsInteger.GetHashCode() ^ 0x5bd1e995,
        ValueKind.String => Object!.GetHashCode(),
        ValueKind.Vector => AsVector.GetHashCode(),
        ValueKind.Symbolic => Object!.GetHashCode(),
        _ => RuntimeHelpers.GetHashCode(Object!),
    };

    public override string ToString() => Kind switch
    {
        ValueKind.Nil => "nil",
        ValueKind.Boolean => AsBool ? "true" : "false",
        ValueKind.Number => LuaNumber.ToLuauString(Number),
        ValueKind.Integer => AsInteger.ToString(System.Globalization.CultureInfo.InvariantCulture) + "i",
        ValueKind.String => AsString.ToLatin1(),
        ValueKind.Symbolic => Object!.ToString()!,
        ValueKind.Unresolved => "unresolved: " + ((UnresolvedValue)Object!).Dependency,
        _ => $"{TypeName}: 0x{RuntimeHelpers.GetHashCode(Object!):x8}",
    };
}

public sealed record UnresolvedValue(string Dependency);

/// <summary>A mutable binding shared by a declaring frame and the closures that capture it.</summary>
public sealed class Cell(LuaValue value)
{
    private LuaValue _value = value;
    private readonly int _born = Journal.Stamp;
    public LuaValue Value
    {
        get => _value;
        set { if (Journal.Current is { } journal) journal.Touch(this, _born, LuaValue.Nil, _value, value); _value = value; }
    }
    internal void Restore(in LuaValue value) => _value = value;
}

/// <summary>
/// A Lua error. <see cref="PendingLevel"/> &gt; 0 means a position prefix is still owed at that call level; frames add it as
/// the exception passes through them, the way <c>error(msg, level)</c> positions messages.
/// </summary>
public sealed class LuaRuntimeException(LuaValue value) : Exception
{
    public LuaValue Value { get; private set; } = value;
    public int PendingLevel { get; set; }
    internal object? LastFrame { get; set; }
    public override string Message => Value.IsString ? Value.AsString.ToLatin1() : Value.IsNil ? "nil" : $"({Value.TypeName} error value)";

    /// <summary>Notes that the error leaves <paramref name="frame"/>, which may owe it a position. Always false.</summary>
    internal bool Passes(Frame frame)
    {
        if (ReferenceEquals(LastFrame, frame) || PendingLevel <= 0) return false;
        LastFrame = frame;
        if (--PendingLevel > 0) return false;
        if (Value.IsString) Value = LuaValue.FromString(LuaString.Concat(LuaString.FromLatin1($"{frame.Closure.Proto.Layer.ChunkName}:{frame.CurrentLine}: "), Value.AsString));
        return false;
    }
}

public abstract class LuaFunction
{
    public abstract string Name { get; }
}

public sealed class LuaBuffer(byte[] data)
{
    public byte[] Data { get; } = data;
    public int Length => Data.Length;
}

public sealed class LuaUserdata(object? payload, string description)
{
    public object? Payload { get; } = payload;
    public string Description { get; } = description;
    public LuaTable? Metatable { get; set; }
}
