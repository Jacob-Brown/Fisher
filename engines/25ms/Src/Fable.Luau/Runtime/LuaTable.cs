namespace Fable.Luau.Runtime;

/// <summary>
/// Lua table with an array part for keys 1..n and an insertion-ordered hash part. Assigning nil keeps a tombstone in the
/// hash part so traversal with <c>next</c> stays valid while fields are cleared, as Lua permits.
/// </summary>
public sealed class LuaTable
{
    private LuaValue[] _array = [];
    private int _count;
    private Dictionary<LuaValue, int>? _index;
    private List<KeyValuePair<LuaValue, LuaValue>>? _entries;
    private int _live;
    private readonly int _born = Journal.Stamp;

    private LuaTable? _metatable;
    public LuaTable? Metatable
    {
        get => _metatable;
        set
        {
            Journal.Current?.Touch(this, _born, Journal.MetatableKey, _metatable is null ? LuaValue.Nil : _metatable, value is null ? LuaValue.Nil : value);
            _metatable = value;
        }
    }
    /// <summary>The table constructor that created this table, when it came from source.</summary>
    public Fable.Luau.Syntax.TableExpr? Site { get; init; }
    /// <summary>The guest-level identity this table received when it escaped into guest code during lifting.</summary>
    public X? Symbol { get; set; }
    public bool Frozen { get; set; }
    public string? LibraryName { get; set; }
    public bool IsGlobalEnvironment { get; set; }
    /// <summary>Monotonic identity for deterministic artifacts.</summary>
    public int Id { get; } = Interlocked.Increment(ref _ids);
    private static int _ids;

    public LuaTable() { }

    public LuaTable(int arrayCapacity, int hashCapacity)
    {
        if (arrayCapacity > 0) _array = new LuaValue[arrayCapacity];
        if (hashCapacity > 0)
        {
            _index = new(hashCapacity);
            _entries = new(hashCapacity);
        }
    }

    public int ArrayCount => _count;
    public int HashCount => _live;

    public static bool TryArrayIndex(in LuaValue key, out int index)
    {
        if (key.Kind == ValueKind.Number)
        {
            var n = key.Number;
            index = (int)n;
            if (index >= 1 && index == n) return true;
        }
        index = 0;
        return false;
    }

    private static LuaValue Normalize(in LuaValue key) => key.Kind == ValueKind.Number && key.Number == 0 ? LuaValue.FromNumber(0) : key;

    public LuaValue Get(in LuaValue key)
    {
        if (TryArrayIndex(key, out var i) && i <= _count) return _array[i - 1];
        if (_index is null) return LuaValue.Nil;
        return _index.TryGetValue(Normalize(key), out var slot) ? _entries![slot].Value : LuaValue.Nil;
    }

    public LuaValue Get(int key) => key >= 1 && key <= _count ? _array[key - 1] : _index is null ? LuaValue.Nil : Get(LuaValue.FromNumber(key));

    public LuaValue Get(string key) => Get(LuaValue.FromString(key));

    public void Set(in LuaValue key, in LuaValue value)
    {
        if (key.Kind == ValueKind.Nil) throw new LuaRuntimeException(LuaValue.FromString("table index is nil"));
        if (key.Kind == ValueKind.Number && double.IsNaN(key.Number)) throw new LuaRuntimeException(LuaValue.FromString("table index is NaN"));
        if (Frozen) throw new LuaRuntimeException(LuaValue.FromString("attempt to modify a readonly table"));
        if (Journal.Current is { } journal) journal.Touch(this, _born, Normalize(key), Get(key), value);
        SetRaw(key, value);
    }

    internal void Restore(in LuaValue key, in LuaValue value)
    {
        if (key.Equals(Journal.MetatableKey)) _metatable = value.IsNil ? null : value.AsTable;
        else SetRaw(key, value);
    }

    private void SetRaw(in LuaValue key, in LuaValue value)
    {
        if (TryArrayIndex(key, out var i))
        {
            if (i <= _count)
            {
                _array[i - 1] = value;
                if (i == _count && value.IsNil) Shrink();
                return;
            }
            if (i == _count + 1 && !value.IsNil)
            {
                RemoveHash(key);
                Append(value);
                Migrate();
                return;
            }
        }
        SetHash(Normalize(key), value);
    }

    public void Set(string key, LuaValue value) => Set(LuaValue.FromString(key), value);
    public void Set(int key, LuaValue value) => Set(LuaValue.FromNumber(key), value);

    private void Append(in LuaValue value)
    {
        if (_count == _array.Length) Array.Resize(ref _array, Math.Max(4, _array.Length * 2));
        _array[_count++] = value;
    }

    private void Shrink()
    {
        while (_count > 0 && _array[_count - 1].IsNil) _count--;
    }

    private void Migrate()
    {
        if (_index is null || _live == 0) return;
        while (true)
        {
            var next = LuaValue.FromNumber(_count + 1);
            if (!_index.TryGetValue(next, out var slot) || _entries![slot].Value.IsNil) return;
            var value = _entries[slot].Value;
            RemoveHash(next);
            Append(value);
        }
    }

    private void RemoveHash(in LuaValue key)
    {
        if (_index is null) return;
        if (_index.TryGetValue(key, out var slot) && !_entries![slot].Value.IsNil)
        {
            _entries[slot] = new(key, LuaValue.Nil);
            _live--;
        }
    }

    private void SetHash(in LuaValue key, in LuaValue value)
    {
        _index ??= new();
        _entries ??= new();
        if (_index.TryGetValue(key, out var slot))
        {
            var wasNil = _entries[slot].Value.IsNil;
            _entries[slot] = new(key, value);
            if (wasNil && !value.IsNil) _live++;
            else if (!wasNil && value.IsNil) _live--;
            return;
        }
        if (value.IsNil) return;
        _index[key] = _entries.Count;
        _entries.Add(new(key, value));
        _live++;
    }

    /// <summary>Border for the length operator.</summary>
    public int Length()
    {
        if (_count > 0) return _count;
        if (_index is null) return 0;
        var n = 0;
        while (!Get(n + 1).IsNil) n++;
        return n;
    }

    /// <summary>Lua <c>next</c>: array part in order, then the hash part in insertion order.</summary>
    public bool Next(in LuaValue key, out LuaValue nextKey, out LuaValue nextValue)
    {
        var start = 0;
        if (!key.IsNil)
        {
            if (TryArrayIndex(key, out var i) && i <= _count) start = i;
            else
            {
                if (_index is null || !_index.TryGetValue(Normalize(key), out var slot)) throw new LuaRuntimeException(LuaValue.FromString("invalid key to 'next'"));
                return NextHash(slot + 1, out nextKey, out nextValue);
            }
        }
        for (var i = start; i < _count; i++)
        {
            if (_array[i].IsNil) continue;
            nextKey = LuaValue.FromNumber(i + 1);
            nextValue = _array[i];
            return true;
        }
        return NextHash(0, out nextKey, out nextValue);
    }

    private bool NextHash(int from, out LuaValue nextKey, out LuaValue nextValue)
    {
        if (_entries is not null)
            for (var i = from; i < _entries.Count; i++)
            {
                if (_entries[i].Value.IsNil) continue;
                nextKey = _entries[i].Key;
                nextValue = _entries[i].Value;
                return true;
            }
        nextKey = LuaValue.Nil;
        nextValue = LuaValue.Nil;
        return false;
    }

    public IEnumerable<KeyValuePair<LuaValue, LuaValue>> Pairs()
    {
        var key = LuaValue.Nil;
        while (Next(key, out var k, out var v))
        {
            yield return new(k, v);
            key = k;
        }
    }

    public void Clear()
    {
        if (Journal.Current is not null) foreach (var pair in Pairs().ToArray()) Set(pair.Key, LuaValue.Nil);
        _count = 0;
        _array = [];
        _index = null;
        _entries = null;
        _live = 0;
    }

    public LuaTable Clone()
    {
        var copy = new LuaTable(_count, _live);
        foreach (var pair in Pairs()) copy.Set(pair.Key, pair.Value);
        copy.Metatable = Metatable;
        return copy;
    }

    /// <summary>Copies storage, including array holes and next-key tombstones, for analysis snapshots.</summary>
    public LuaTable StorageSnapshot() => new()
    {
        _array = (LuaValue[])_array.Clone(), _count = _count,
        _index = _index is null ? null : new(_index),
        _entries = _entries is null ? null : new(_entries), _live = _live,
        Metatable = Metatable, LibraryName = LibraryName,
    };
}
