using Fable.Luau.Runtime;

namespace Fable.Luau.Runtime;

/// <summary>
/// Records heap writes as a tree of undo logs, one log per captured state. Jumping between two states undoes and replays only
/// the writes on the path between them.
/// </summary>
public sealed class Journal
{
    [ThreadStatic] private static Journal? _current;
    /// <summary>Threads that have a journal. Almost always 0, and far cheaper to read than a thread's own field.</summary>
    private static volatile int _active;
    public static Journal? Current
    {
        get => _active == 0 ? null : _current;
        set
        {
            if (value is null != _current is null) Interlocked.Add(ref _active, value is null ? -1 : 1);
            _current = value;
        }
    }
    public static readonly LuaValue MetatableKey = LuaValue.FromTable(new LuaTable());

    /// <summary>Marks objects created since the last state change; nothing older refers to them, so their writes need no undo record.</summary>
    internal static int Stamp => Current?._generation ?? 0;
    private int _generation = 1;

    public readonly record struct Write(object Target, LuaValue Key, LuaValue Old, LuaValue New);

    private JournalPoint _at = new(null, []);
    private readonly List<Write> _open = [];

    /// <summary>Locations written since the last <see cref="BeginStep"/>.</summary>
    public HashSet<(object, LuaValue)> Touched { get; } = [];

    public void Touch(object target, int born, in LuaValue key, in LuaValue old, in LuaValue value)
    {
        if (born != _generation) _open.Add(new(target, key, old, value));
        Touched.Add((target, key));
    }

    public void BeginStep() => Touched.Clear();

    public JournalPoint Snapshot()
    {
        _generation++;
        if (_open.Count == 0) return _at;
        _at = new(_at, _open.ToArray());
        _open.Clear();
        return _at;
    }

    public void Restore(JournalPoint target)
    {
        _generation++;
        for (var i = _open.Count - 1; i >= 0; i--) Apply(_open[i], undo: true);
        _open.Clear();
        var forward = new Stack<JournalPoint>();
        var goal = target;
        while (_at != goal)
        {
            if (_at.Depth >= goal.Depth)
            {
                for (var i = _at.Writes.Length - 1; i >= 0; i--) Apply(_at.Writes[i], undo: true);
                _at = _at.Parent!;
            }
            else { forward.Push(goal); goal = goal.Parent!; }
        }
        while (forward.TryPop(out var next))
        {
            foreach (var write in next.Writes) Apply(write, undo: false);
            _at = next;
        }
    }

    private static void Apply(in Write write, bool undo)
    {
        if (write.Target is Cell cell) cell.Restore(undo ? write.Old : write.New);
        else ((LuaTable)write.Target).Restore(write.Key, undo ? write.Old : write.New);
    }
}

/// <summary>A heap state: its parent's state plus the writes that led from there to here.</summary>
public sealed class JournalPoint(JournalPoint? parent, Journal.Write[] writes)
{
    internal readonly JournalPoint? Parent = parent;
    internal readonly Journal.Write[] Writes = writes;
    internal readonly int Depth = parent is null ? 0 : parent.Depth + 1;
}
