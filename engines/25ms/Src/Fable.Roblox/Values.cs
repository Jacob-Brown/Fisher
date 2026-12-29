using Fable.Luau;
using System.Globalization;
using Fable.Luau.Runtime;

namespace Fable.Roblox;

/// <summary>Anything the engine hands to Lua as userdata.</summary>
public abstract class HostValue
{
    public abstract string TypeName { get; }
    internal LuaUserdata? Handle;
    public virtual bool SameAs(HostValue other) => ReferenceEquals(this, other);
}

/// <summary>An immutable datatype that is nothing more than its named members.</summary>
public sealed class Record(string type, params (string Name, LuaValue Value)[] fields) : HostValue
{
    public override string TypeName => type;
    public Dictionary<string, LuaValue> Fields { get; } = fields.ToDictionary(f => f.Name, f => f.Value);
    public double Number(string name) => Fields[name].Number;
    public override bool SameAs(HostValue other) => other is Record r && r.TypeName == type && r.Fields.Count == Fields.Count && Fields.All(f => r.Fields.TryGetValue(f.Key, out var v) && Equal(f.Value, v));
    internal static bool Equal(LuaValue a, LuaValue b) => a.Equals(b) || a.Object is LuaUserdata { Payload: HostValue x } && b.Object is LuaUserdata { Payload: HostValue y } && x.SameAs(y);
}

public sealed class CFrameHost(CFrameValue value) : HostValue
{
    public CFrameValue Value { get; } = value;
    public override string TypeName => "CFrame";
    public override bool SameAs(HostValue other) => other is CFrameHost c && c.Value.Equals(Value);
}

public sealed class Vector2Host(Vec2 value) : HostValue
{
    public Vec2 Value { get; } = value;
    public override string TypeName => "Vector2";
    public override bool SameAs(HostValue other) => other is Vector2Host v && v.Value.Equals(Value);
}

public sealed class EnumItem(string type, string name, int value) : HostValue
{
    public string Type { get; } = type; public string Name { get; } = name; public int Value { get; } = value;
    public override string TypeName => "EnumItem";
    public override string ToString() => $"Enum.{Type}.{Name}";
}

public sealed class EnumType(string name) : HostValue
{
    public string Name { get; } = name;
    public EnumItem[] Items { get; } = ApiData.Enums[name].Select(i => new EnumItem(name, i.Name, i.Value)).ToArray();
    public override string TypeName => "Enum";
}

public sealed class EnumRoot : HostValue
{
    private readonly Dictionary<string, EnumType> _types = [];
    public override string TypeName => "Enums";
    public EnumType? Get(string name) => _types.TryGetValue(name, out var type) ? type : ApiData.Enums.ContainsKey(name) ? _types[name] = new EnumType(name) : null;
}

/// <summary>RaycastParams and OverlapParams: mutable property bags with fixed members.</summary>
public sealed class QueryParams(string type, Dictionary<string, LuaValue> members) : HostValue
{
    public override string TypeName => type;
    public Dictionary<string, LuaValue> Members { get; } = members;
}

public sealed class RandomHost(RobloxRandom generator) : HostValue
{
    public RobloxRandom Generator { get; } = generator;
    public override string TypeName => "Random";
}

public sealed class Signal(string name) : HostValue
{
    public string Name { get; } = name;
    public override string TypeName => "RBXScriptSignal";
}

public sealed class Connection : HostValue
{
    public bool Connected { get; set; } = true;
    public override string TypeName => "RBXScriptConnection";
}

/// <summary>A node of the data model.</summary>
public sealed class Instance(ApiData.Class type) : HostValue
{
    public ApiData.Class Class { get; } = type;
    public override string TypeName => "Instance";
    public string Name { get; set; } = type.Name;
    public Instance? Parent { get; private set; }
    public List<Instance> Children { get; } = [];
    public Dictionary<string, LuaValue> Properties { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, LuaValue> Attributes { get; } = new(StringComparer.Ordinal);
    public List<string> Tags { get; } = [];
    public Dictionary<string, Signal> Signals { get; } = [];
    public bool Locked { get; private set; }

    public void SetParent(Instance? parent)
    {
        Parent?.Children.Remove(this);
        Parent = parent;
        parent?.Children.Add(this);
    }

    public void Destroy(WorkBudget budget)
    {
        SetParent(null);
        // Trees come from the script and can be deeper than any stack, so nothing here recurses.
        var open = new Stack<Instance>([this]);
        while (open.TryPop(out var next))
        {
            budget.Tick();
            next.Locked = true; next.Parent = null;
            foreach (var child in next.Children) open.Push(child);
            next.Children.Clear();
        }
    }

    /// <summary>Every instance below this one, parents before their children.</summary>
    public IEnumerable<Instance> Descendants()
    {
        var open = new Stack<Instance>(Enumerable.Reverse(Children));
        while (open.TryPop(out var next))
        {
            yield return next;
            for (var i = next.Children.Count - 1; i >= 0; i--) open.Push(next.Children[i]);
        }
    }

    public bool IsInside(Instance ancestor) { for (var at = Parent; at is not null; at = at.Parent) if (at == ancestor) return true; return false; }
    public string FullName(WorkBudget budget)
    {
        var names = new List<string> { Name }; var length = (long)Name.Length;
        for (var at = Parent; at is not null && at.Class.Name != "DataModel"; at = at.Parent) { budget.Tick(); names.Add(at.Name); length += at.Name.Length + 1; }
        budget.Allocate(length);
        names.Reverse();
        return string.Join('.', names);
    }

    /// <param name="budget">Charged per instance: cloning a tree into itself doubles it every time.</param>
    public Instance Clone(WorkBudget budget)
    {
        var root = Copy(budget);
        var open = new Stack<(Instance From, Instance To)>([(this, root)]);
        while (open.TryPop(out var next))
            foreach (var child in next.From.Children.ToArray())
            {
                var copy = child.Copy(budget); copy.SetParent(next.To); open.Push((child, copy));
            }
        return root;
    }

    private Instance Copy(WorkBudget budget)
    {
        budget.Allocate(1024 + 128L * (Properties.Count + Attributes.Count + Tags.Count));
        var copy = new Instance(Class) { Name = Name };
        foreach (var (key, value) in Properties) copy.Properties[key] = value;
        foreach (var (key, value) in Attributes) copy.Attributes[key] = value;
        copy.Tags.AddRange(Tags);
        return copy;
    }
}

internal static class Palette
{
    /// <summary>BrickColor names by number, for the colours scripts name.</summary>
    public static readonly (int Number, string Name, int Rgb)[] Colors =
    [
        (1, "White", 0xF2F3F3), (2, "Grey", 0xA1A5A2), (3, "Light yellow", 0xF9E999), (5, "Brick yellow", 0xD7C59A), (6, "Light green (Mint)", 0xC2DAB8), (9, "Light reddish violet", 0xE8BAC8),
        (11, "Pastel Blue", 0x80BBDB), (12, "Light orange brown", 0xCB8442), (18, "Nougat", 0xCC8E69), (21, "Bright red", 0xC4281C), (22, "Med. reddish violet", 0xC470A0), (23, "Bright blue", 0x0D69AC),
        (24, "Bright yellow", 0xF5CD30), (25, "Earth orange", 0x624732), (26, "Black", 0x1B2A35), (27, "Dark grey", 0x6D6E6C), (28, "Dark green", 0x287F47), (29, "Medium green", 0xA1C48C),
        (36, "Lig. Yellowich orange", 0xF3CF9B), (37, "Bright green", 0x4B974B), (38, "Dark orange", 0xA05F35), (39, "Light bluish violet", 0xC1CADE), (40, "Transparent", 0xECECEC), (41, "Tr. Red", 0xCD544B),
        (42, "Tr. Lg blue", 0xC1DFF0), (43, "Tr. Blue", 0x7BB6E8), (44, "Tr. Yellow", 0xF7F18D), (45, "Light blue", 0xB4D2E4), (47, "Tr. Flu. Reddish orange", 0xD9856C), (48, "Tr. Green", 0x84B68D),
        (49, "Tr. Flu. Green", 0xF8F184), (50, "Phosph. White", 0xECE8DE), (100, "Light red", 0xEEC4B6), (101, "Medium red", 0xDA867A), (102, "Medium blue", 0x6E99CA), (103, "Light grey", 0xC7C1B7),
        (104, "Bright violet", 0x6B327C), (105, "Br. yellowish orange", 0xE29B40), (106, "Bright orange", 0xDA8541), (107, "Bright bluish green", 0x008F9C), (108, "Earth yellow", 0x685C43), (110, "Bright bluish violet", 0x435493),
        (111, "Tr. Brown", 0xBFB7B1), (112, "Medium bluish violet", 0x6874AC), (113, "Tr. Medi. reddish violet", 0xE5ADC8), (115, "Med. yellowish green", 0xC7D23C), (116, "Med. bluish green", 0x55A5AF), (118, "Light bluish green", 0xB7D7D5),
        (119, "Br. yellowish green", 0xA4BD47), (120, "Lig. yellowish green", 0xD9E4A7), (121, "Med. yellowish orange", 0xE7AC58), (123, "Br. reddish orange", 0xD36F4C), (124, "Bright reddish violet", 0x923978), (125, "Light orange", 0xEAB892),
        (126, "Tr. Bright bluish violet", 0xA5A5CB), (127, "Gold", 0xDCBC81), (128, "Dark nougat", 0xAE7A59), (131, "Silver", 0x9CA3A8), (133, "Neon orange", 0xD5733D), (134, "Neon green", 0xD8DD56), (135, "Sand blue", 0x74869D),
        (136, "Sand violet", 0x877C90), (137, "Medium orange", 0xE09864), (138, "Sand yellow", 0x958A73), (140, "Earth blue", 0x203A56), (141, "Earth green", 0x27462D), (143, "Tr. Flu. Blue", 0xCFE2F7), (145, "Sand blue metallic", 0x7988A1),
        (146, "Sand violet metallic", 0x958EA3), (147, "Sand yellow metallic", 0x938767), (148, "Dark grey metallic", 0x575857), (149, "Black metallic", 0x161D32), (150, "Light grey metallic", 0xABADAC), (151, "Sand green", 0x789082),
        (153, "Sand red", 0x957977), (154, "Dark red", 0x7B2E2F), (157, "Tr. Flu. Yellow", 0xFFF67B), (158, "Tr. Flu. Red", 0xE1A4C2), (168, "Gun metallic", 0x756C62), (176, "Red flip/flop", 0x97695B), (178, "Yellow flip/flop", 0xB48455),
        (179, "Silver flip/flop", 0x898788), (180, "Curry", 0xD7A94B), (190, "Fire Yellow", 0xF9D62E), (191, "Flame yellowish orange", 0xE8AB2D), (192, "Reddish brown", 0x694028), (193, "Flame reddish orange", 0xCF6024),
        (194, "Medium stone grey", 0xA3A2A5), (195, "Royal blue", 0x4667A4), (196, "Dark Royal blue", 0x23478B), (198, "Bright reddish lilac", 0x8E4285), (199, "Dark stone grey", 0x635F62), (200, "Lemon metalic", 0x828A5D),
        (208, "Light stone grey", 0xE5E4DF), (209, "Dark Curry", 0xB08E44), (210, "Faded green", 0x709578), (211, "Turquoise", 0x79B5B5), (212, "Light Royal blue", 0x9FC3E9), (213, "Medium Royal blue", 0x6C81B7),
        (216, "Rust", 0x904C2A), (217, "Brown", 0x7C5C46), (218, "Reddish lilac", 0x96709F), (219, "Lilac", 0x6B629B), (220, "Light lilac", 0xA7A9CE), (221, "Bright purple", 0xCD6298), (222, "Light purple", 0xE4ADC8),
        (223, "Light pink", 0xDC9095), (224, "Light brick yellow", 0xF0D5A0), (225, "Warm yellowish orange", 0xEBB87F), (226, "Cool yellow", 0xFDEA8D), (232, "Dove blue", 0x7DBBDD), (268, "Medium lilac", 0x342B75),
        (301, "Slime green", 0x506D54), (302, "Smoky grey", 0x5B5D69), (303, "Dark blue", 0x0010B0), (304, "Parsley green", 0x2C651D), (305, "Steel blue", 0x527CAE), (306, "Storm blue", 0x335882), (307, "Lapis", 0x102ADC),
        (308, "Dark indigo", 0x3D1585), (309, "Sea green", 0x348E40), (310, "Shamrock", 0x5B9A4C), (311, "Fossil", 0x9FA1AC), (312, "Mulberry", 0x592259), (313, "Forest green", 0x1F801D), (314, "Cadet blue", 0x9FADC0),
        (315, "Electric blue", 0x0989CF), (316, "Eggplant", 0x7B007B), (317, "Moss", 0x7C9C6B), (318, "Artichoke", 0x8AAB85), (319, "Sage green", 0xB9C4B1), (320, "Ghost grey", 0xCACBD1), (321, "Lilac", 0xA75E9B), (322, "Plum", 0x7B2F7B),
        (323, "Olivine", 0x94BE81), (324, "Laurel green", 0xA8BD99), (325, "Quill grey", 0xDFDFDE), (327, "Crimson", 0x970000), (328, "Mint", 0xB1E5A6), (329, "Baby blue", 0x98C2DB), (330, "Carnation pink", 0xFF98DC),
        (331, "Persimmon", 0xFF5959), (332, "Maroon", 0x750000), (333, "Gold", 0xEFB838), (334, "Daisy orange", 0xF8D96D), (335, "Pearl", 0xE7E7EC), (336, "Fog", 0xC7D4E4), (337, "Salmon", 0xFF9494), (338, "Terra Cotta", 0xBE6862),
        (339, "Cocoa", 0x562424), (340, "Wheat", 0xF1E7C7), (341, "Buttermilk", 0xFEF3BB), (342, "Mauve", 0xE0B2D0), (343, "Sunrise", 0xD490BD), (344, "Tawny", 0x965555), (345, "Rust", 0x8F4C2A), (346, "Cashmere", 0xD3BE96),
        (347, "Khaki", 0xE2DCBC), (348, "Lily white", 0xEDEAEA), (349, "Seashell", 0xE9DADA), (350, "Burgundy", 0x883E3E), (351, "Cork", 0xBC9B5D), (352, "Burlap", 0xC7AC78), (353, "Beige", 0xCABFA3), (354, "Oyster", 0xBBB3B2),
        (355, "Pine Cone", 0x6C584B), (356, "Fawn brown", 0xA0844F), (357, "Hurricane grey", 0x958988), (358, "Cloudy grey", 0xABA89E), (359, "Linen", 0xAF9483), (360, "Copper", 0x966766), (361, "Dirt brown", 0x564236),
        (362, "Bronze", 0x7E683F), (363, "Flint", 0x69665C), (364, "Dark taupe", 0x5A4C42), (365, "Burnt Sienna", 0x6A3909), (1001, "Institutional white", 0xF8F8F8), (1002, "Mid gray", 0xCDCDCD), (1003, "Really black", 0x111111),
        (1004, "Really red", 0xFF0000), (1005, "Deep orange", 0xFFB000), (1006, "Alder", 0xB480FF), (1007, "Dusty Rose", 0xA34B4B), (1008, "Olive", 0xC1BE42), (1009, "New Yeller", 0xFFFF00), (1010, "Really blue", 0x0000FF),
        (1011, "Navy blue", 0x002060), (1012, "Deep blue", 0x2154B9), (1013, "Cyan", 0x04AFEC), (1014, "CGA brown", 0xAA5500), (1015, "Magenta", 0xAA00AA), (1016, "Pink", 0xFF66CC), (1017, "Deep orange", 0xFFAF00),
        (1018, "Teal", 0x12EED4), (1019, "Toothpaste", 0x00FFFF), (1020, "Lime green", 0x00FF00), (1021, "Camo", 0x3A7D15), (1022, "Grime", 0x7F8E64), (1023, "Lavender", 0x8C5B9F), (1024, "Pastel light blue", 0xAFDDFF),
        (1025, "Pastel orange", 0xFFC9C9), (1026, "Pastel violet", 0xB1A7FF), (1027, "Pastel blue-green", 0x9FF3E9), (1028, "Pastel green", 0xCCFFCC), (1029, "Pastel yellow", 0xFFFFCC), (1030, "Pastel brown", 0xFFCC99),
        (1031, "Royal purple", 0x6225D1), (1032, "Hot pink", 0xFF00BF),
    ];
}

/// <summary>The selector language of <c>QueryDescendants</c>.</summary>
internal sealed class Selector
{
    private readonly string _text; private int _at; private readonly Func<Instance, string, LuaValue> _property;
    private readonly Func<Instance, Instance, bool> _match;
    private Selector(string text, Func<Instance, string, LuaValue> property) { _text = text; _property = property; _match = List(); if (_at != text.Length) throw new FormatException("unexpected selector text"); }

    public static IEnumerable<Instance> Query(Instance root, string text, Func<Instance, string, LuaValue> property)
    {
        var selector = new Selector(text, property);
        return root.Descendants().Where(d => selector._match(d, root)).ToArray();
    }

    private void Space() { while (_at < _text.Length && char.IsWhiteSpace(_text[_at])) _at++; }
    private bool Take(char c) { if (_at < _text.Length && _text[_at] == c) { _at++; return true; } return false; }
    private string Word() { var start = _at; while (_at < _text.Length && (char.IsLetterOrDigit(_text[_at]) || _text[_at] is '_' or '-')) _at++; return _text[start.._at]; }

    private Func<Instance, Instance, bool> List()
    {
        var options = new List<Func<Instance, Instance, bool>> { Complex() };
        while (Take(',')) options.Add(Complex());
        return (item, scope) => options.Any(o => o(item, scope));
    }

    private Func<Instance, Instance, bool> Complex()
    {
        Space();
        Func<Instance, Instance, bool>? left = null;
        if (Take('>')) { if (Take('>')) { Space(); left = null; } else { Space(); var only = Compound(); left = (item, scope) => item.Parent == scope && only(item); } }
        if (left is null) { var first = Compound(); left = (item, _) => first(item); }
        while (true)
        {
            var before = _at; Space();
            if (_at >= _text.Length || _text[_at] is ')' or ',') return left;
            var child = Take('>'); if (child && Take('>')) child = false; else if (!child && before == _at) throw new FormatException("bad selector");
            Space();
            var right = Compound(); var previous = left;
            left = child ? (item, scope) => right(item) && item.Parent is { } p && p != scope && previous(p, scope)
                : (item, scope) => { if (!right(item)) return false; for (var at = item.Parent; at is not null && at != scope; at = at.Parent) if (previous(at, scope)) return true; return false; };
        }
    }

    private Func<Instance, bool> Compound()
    {
        var tests = new List<Func<Instance, bool>>();
        if (_at < _text.Length && char.IsLetter(_text[_at])) { var name = Word(); tests.Add(i => i.Class.Is(name)); }
        else if (Take('*')) tests.Add(_ => true);
        while (_at < _text.Length)
        {
            if (Take('.')) { var tag = Word(); tests.Add(i => i.Tags.Contains(tag)); }
            else if (Take('#')) { var name = Word(); tests.Add(i => i.Name == name); }
            else if (Take('['))
            {
                Space(); var attribute = Take('$'); var name = Word(); Space();
                if (Take(']')) { tests.Add(i => attribute ? i.Attributes.ContainsKey(name) : !_property(i, name).IsNil); continue; }
                if (!Take('=')) throw new FormatException("bad selector"); Space();
                var end = _text.IndexOf(']', _at); var text = _text[_at..end].Trim(); _at = end + 1;
                var wanted = text is "true" or "false" ? LuaValue.FromBool(text == "true") : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : LuaValue.FromString(text.Trim('"', '\''));
                tests.Add(i => attribute ? i.Attributes.TryGetValue(name, out var v) && v.Equals(wanted) : _property(i, name).Equals(wanted));
            }
            else if (Take(':'))
            {
                var function = Word(); if (!Take('(')) throw new FormatException("bad selector");
                var inner = List(); Space(); if (!Take(')')) throw new FormatException("bad selector");
                tests.Add(function switch { "not" => i => !inner(i, i), "has" => i => i.Descendants().Any(d => inner(d, i)), _ => throw new FormatException("bad selector") });
            }
            else break;
        }
        if (tests.Count == 0) throw new FormatException("bad selector");
        return i => tests.All(t => t(i));
    }
}
