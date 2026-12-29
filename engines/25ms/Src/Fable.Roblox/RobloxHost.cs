using System.Numerics;
using Fable.Luau;
using Fable.Luau.Runtime;
using static Fable.Luau.Runtime.StandardLibrary;

namespace Fable.Roblox;

/// <summary>
/// A static model of the Roblox engine for loader probes: instances, datatypes, assemblies and spatial queries computed in C#.
/// Anything without a model raises an analysis error naming it, so a wrong guess never slips into a derived key.
/// </summary>
public sealed partial class RobloxHost
{
    private readonly LuaMachine _machine;
    private readonly LuaTable _meta = new();
    private readonly EnumRoot _enums = new();
    private readonly Instance _game, _workspace;
    private double _clock = 1000;

    private RobloxHost(LuaMachine machine)
    {
        _machine = machine;
        _game = new Instance(ApiData.Classes["DataModel"]) { Name = "Game" };
        _workspace = Service("Workspace")!;
        new Instance(ApiData.Classes["Terrain"]) { Name = "Terrain" }.SetParent(_workspace);
    }

    public static void Install(LuaMachine machine) => new RobloxHost(machine).Install();

    private static AnalysisException Unmodeled(string what) => new("ENV_ROBLOX", $"The engine model does not cover {what}.");

    // ---- wrapping -------------------------------------------------------------------------------------------------

    private LuaValue Wrap(HostValue? value) => value is null ? LuaValue.Nil : LuaValue.FromUserdata(value.Handle ??= new LuaUserdata(value, value.TypeName) { Metatable = _meta });
    private static HostValue? Unwrap(LuaValue value) => (value.Object as LuaUserdata)?.Payload as HostValue;
    private T Need<T>(LuaValue[] a, int i, string type) where T : HostValue => Unwrap(Arg(a, i)) as T ?? throw _machine.Error($"invalid argument #{i + 1} ({type} expected)");
    private static LuaValue Vector(Vec3 v) => LuaValue.FromVector(new Vector3(v.X, v.Y, v.Z));
    private static Vec3 ToVec(Vector3 v) => new(v.X, v.Y, v.Z);
    private Vec3 VecArg(LuaValue[] a, int i) => Arg(a, i).Kind == ValueKind.Vector ? ToVec(a[i].AsVector) : throw _machine.Error($"invalid argument #{i + 1} (Vector3 expected)");
    private Vec3 VecOr(LuaValue[] a, int i, Vec3 fallback) => Arg(a, i).IsNil ? fallback : VecArg(a, i);
    private float F(LuaValue[] a, int i) => Arg(a, i).IsNil ? 0 : (float)Number(_machine, a, i);
    private CFrameValue Frame(LuaValue[] a, int i) => Need<CFrameHost>(a, i, "CFrame").Value;
    private static LuaValue Fn(string name, BuiltinBody body) => new LuaBuiltin(name, body);
    private string Str(LuaValue[] a, int i) => Text(_machine, a, i).ToLatin1();
    private LuaTable ListOf(IEnumerable<Instance> items) { var table = new LuaTable(); var n = 0; foreach (var item in items) table.Set(++n, Wrap(item)); return table; }

    public static string TypeOf(LuaValue value) => value.Kind == ValueKind.Vector ? "Vector3" : Unwrap(value)?.TypeName ?? value.TypeName;

    // ---- globals --------------------------------------------------------------------------------------------------

    private void Install()
    {
        var g = _machine.Globals;
        Define(_meta, "__index", (_, a) => [Get(Unwrap(a[0])!, Arg(a, 1))]);
        Define(_meta, "__newindex", (_, a) => { Set(Unwrap(a[0])!, Str(a, 1), Arg(a, 2)); return []; });
        Define(_meta, "__eq", (_, a) => [Unwrap(a[0]) is { } x && Unwrap(a[1]) is { } y && x.SameAs(y)]);
        Define(_meta, "__tostring", (_, a) => [LuaValue.FromString(Display(Unwrap(a[0])!))]);
        foreach (var name in new[] { "add", "sub", "mul", "div", "unm" }) Define(_meta, "__" + name, (_, a) => [Operate(name, a[0], a[1])]);
        _meta.Set("__metatable", LuaValue.FromString("The metatable is locked"));
        _machine.VectorMember = VectorMember;

        Define(g, "typeof", (_, a) => { if (a.Length == 0) throw _machine.Error("missing argument #1"); a[0].RequireResolved("typeof"); return [LuaValue.FromString(TypeOf(a[0]))]; });
        Define(g, "newproxy", (_, a) => [LuaValue.FromUserdata(new LuaUserdata(null, "newproxy") { Metatable = Arg(a, 0).Equals(LuaValue.True) ? new LuaTable() : null })]);
        foreach (var name in new[] { "print", "warn" }) Define(g, name, (_, _) => []);
        Define(g, "collectgarbage", (_, a) => [Str(a, 0) == "count" ? 4096.0 : throw _machine.Error("collectgarbage must be called with 'count'")]);
        Define(g, "gcinfo", (_, _) => [4096.0]);
        g.Set("_G", new LuaTable()); g.Set("shared", new LuaTable());
        g.Set("game", Wrap(_game)); g.Set("Game", Wrap(_game)); g.Set("workspace", Wrap(_workspace)); g.Set("Workspace", Wrap(_workspace));
        g.Set("script", Wrap(new Instance(ApiData.Classes["LocalScript"])));
        g.Set("Enum", Wrap(_enums));

        // Time only moves when the program looks at it, so elapsed-time checks see a fast, monotonic clock.
        double Now() => _clock += 0.0001;
        foreach (var name in new[] { "tick", "time", "elapsedTime" }) Define(g, name, (_, _) => [Now()]);
        var os = g.Get("os").AsTable;
        Define(os, "clock", (_, _) => [Now()]);
        Define(os, "difftime", (_, a) => [Number(_machine, a, 0) - F(a, 1)]);
        _machine.Clock ??= TimeProvider.System;

        var task = Library(_machine, "task");
        LuaValue[] Spawn(LuaValue[] a) { if (Arg(a, 0).IsFunction) { try { _machine.Call(a[0], a[1..]); } catch (LuaRuntimeException) { /* a thread's error does not reach its creator */ } } return [LuaValue.Nil]; }
        Define(task, "spawn", (_, a) => Spawn(a));
        Define(task, "defer", (_, _) => [LuaValue.Nil]);
        Define(task, "delay", (_, _) => [LuaValue.Nil]);
        Define(task, "cancel", (_, _) => []);
        BuiltinBody wait = (_, a) => { var seconds = Math.Max(F(a, 0), 1.0 / 60); _clock += seconds; return [seconds]; };
        Define(task, "wait", wait);
        Define(task, "synchronize", (_, _) => []); Define(task, "desynchronize", (_, _) => []);
        Define(g, "wait", (_, a) => [.. wait(_machine, a), _clock]);
        Define(g, "spawn", (_, _) => []); Define(g, "delay", (_, _) => []);
        InstallDatatypes(g);
        InstallExtraDatatypes();
    }

    private LuaTable Type(string name)
    {
        var table = new LuaTable();
        _machine.Globals.Set(name, table);
        return table;
    }

    private void InstallDatatypes(LuaTable g)
    {
        var instance = Type("Instance");
        Define(instance, "new", (_, a) =>
        {
            var name = Str(a, 0);
            if (!ApiData.Classes.TryGetValue(name, out var type) || !type.IsCreatable) throw _machine.Error($"Unable to create an Instance of type \"{name}\"");
            var made = new Instance(type);
            if (!Arg(a, 1).IsNil) made.SetParent(Need<Instance>(a, 1, "Instance"));
            return [Wrap(made)];
        });
        Define(instance, "fromExisting", (_, a) => { var copy = Need<Instance>(a, 0, "Instance").Clone(_machine.Budget); foreach (var child in copy.Children.ToArray()) child.SetParent(null); return [Wrap(copy)]; });

        var vector3 = Type("Vector3");
        Define(vector3, "new", (_, a) => [Vector(new(F(a, 0), F(a, 1), F(a, 2)))]);
        foreach (var (name, v) in new[] { ("zero", Vec3.Zero), ("one", Vec3.One), ("xAxis", Vec3.UnitX), ("yAxis", Vec3.UnitY), ("zAxis", Vec3.UnitZ) }) vector3.Set(name, Vector(v));
        foreach (var name in new[] { "FromNormalId", "fromNormalId" }) Define(vector3, name, (_, a) => [Vector(NormalOf(Need<EnumItem>(a, 0, "EnumItem").Name))]);
        foreach (var name in new[] { "FromAxis", "fromAxis" }) Define(vector3, name, (_, a) => [Vector(Need<EnumItem>(a, 0, "EnumItem").Name switch { "X" => Vec3.UnitX, "Y" => Vec3.UnitY, _ => Vec3.UnitZ })]);

        var vector2 = Type("Vector2");
        Define(vector2, "new", (_, a) => [Wrap(new Vector2Host(new(F(a, 0), F(a, 1))))]);
        foreach (var (name, v) in new[] { ("zero", new Vec2(0, 0)), ("one", new Vec2(1, 1)), ("xAxis", new Vec2(1, 0)), ("yAxis", new Vec2(0, 1)) }) vector2.Set(name, Wrap(new Vector2Host(v)));

        var cframe = Type("CFrame");
        LuaValue C(CFrameValue v) => Wrap(new CFrameHost(v));
        cframe.Set("identity", C(CFrameValue.Identity));
        Define(cframe, "new", (_, a) =>
        {
            if (a.Length == 0) return [C(CFrameValue.Identity)];
            if (Arg(a, 0).Kind == ValueKind.Vector) return [C(a.Length > 1 && a[1].Kind == ValueKind.Vector ? CFrameValue.LegacyLookAt(VecArg(a, 0), VecArg(a, 1)) : CFrameValue.Identity.WithPosition(VecArg(a, 0)))];
            var at = new Vec3(F(a, 0), F(a, 1), F(a, 2));
            if (a.Length == 7) return [C(CFrameValue.FromQuaternion(at, RobloxMath.Normalize((F(a, 3), F(a, 4), F(a, 5), F(a, 6)))))];
            return [C(a.Length == 12 ? CFrameValue.FromComponents(Enumerable.Range(0, 12).Select(i => F(a, i)).ToArray()) : CFrameValue.Identity.WithPosition(at))];
        });
        foreach (var (name, order) in new[] { ("Angles", "XYZ"), ("fromEulerAnglesXYZ", "XYZ"), ("fromEulerAnglesYXZ", "YXZ"), ("fromOrientation", "YXZ") }) Define(cframe, name, (_, a) => [C(CFrameValue.FromEulerAngles(F(a, 0), F(a, 1), F(a, 2), order))]);
        Define(cframe, "fromEulerAngles", (_, a) => [C(CFrameValue.FromEulerAngles(F(a, 0), F(a, 1), F(a, 2), Unwrap(Arg(a, 3)) is EnumItem order ? order.Name : "XYZ"))]);
        Define(cframe, "fromAxisAngle", (_, a) => [C(CFrameValue.FromAxisAngle(VecArg(a, 0), F(a, 1)))]);
        Define(cframe, "fromMatrix", (_, a) => [C(CFrameValue.FromMatrix(VecArg(a, 0), VecArg(a, 1), VecArg(a, 2), Arg(a, 3).IsNil ? null : VecArg(a, 3)))]);
        Define(cframe, "lookAt", (_, a) => [C(CFrameValue.LookAlong(VecArg(a, 0), VecArg(a, 1) - VecArg(a, 0), VecOr(a, 2, Vec3.UnitY)))]);
        Define(cframe, "lookAlong", (_, a) => [C(CFrameValue.LookAlong(VecArg(a, 0), VecArg(a, 1), VecOr(a, 2, Vec3.UnitY)))]);
        Define(cframe, "fromRotationBetweenVectors", (_, a) => [C(CFrameValue.FromRotationBetweenVectors(VecArg(a, 0), VecArg(a, 1)))]);

        LuaValue UDim(double scale, double offset) => Wrap(new Record("UDim", ("Scale", (double)(float)scale), ("Offset", Math.Truncate(offset))));
        LuaValue UDim2(LuaValue x, LuaValue y) => Wrap(new Record("UDim2", ("X", x), ("Y", y), ("Width", x), ("Height", y)));
        Define(Type("UDim"), "new", (_, a) => [UDim(F(a, 0), F(a, 1))]);
        var udim2 = Type("UDim2");
        Define(udim2, "new", (_, a) => [Unwrap(Arg(a, 0)) is Record ? UDim2(a[0], a[1]) : UDim2(UDim(F(a, 0), F(a, 1)), UDim(F(a, 2), F(a, 3)))]);
        Define(udim2, "fromScale", (_, a) => [UDim2(UDim(F(a, 0), 0), UDim(F(a, 1), 0))]);
        Define(udim2, "fromOffset", (_, a) => [UDim2(UDim(0, F(a, 0)), UDim(0, F(a, 1)))]);

        Define(Type("Rect"), "new", (_, a) =>
        {
            var (min, max) = a.Length >= 4 ? (new Vec2(F(a, 0), F(a, 1)), new Vec2(F(a, 2), F(a, 3))) : (Need<Vector2Host>(a, 0, "Vector2").Value, Need<Vector2Host>(a, 1, "Vector2").Value);
            return [Wrap(new Record("Rect", ("Min", Wrap(new Vector2Host(min))), ("Max", Wrap(new Vector2Host(max))), ("Width", (double)(max.X - min.X)), ("Height", (double)(max.Y - min.Y))))];
        });
        Define(Type("NumberRange"), "new", (_, a) => { var min = F(a, 0); var max = a.Length > 1 ? F(a, 1) : min; if (max < min) throw _machine.Error("NumberRange: invalid range"); return [Wrap(new Record("NumberRange", ("Min", (double)min), ("Max", (double)max)))]; });
        Define(Type("Ray"), "new", (_, a) => [Wrap(new Record("Ray", ("Origin", Vector(VecArg(a, 0))), ("Direction", Vector(VecArg(a, 1)))))]);
        Define(Type("Region3"), "new", (_, a) => [Region(VecArg(a, 0), VecArg(a, 1))]);
        Define(Type("TweenInfo"), "new", (_, a) => [Wrap(new Record("TweenInfo",
            ("Time", a.Length > 0 ? (double)F(a, 0) : 1.0), ("EasingStyle", Arg(a, 1).IsNil ? Item("EasingStyle", "Quad") : a[1]), ("EasingDirection", Arg(a, 2).IsNil ? Item("EasingDirection", "Out") : a[2]),
            ("RepeatCount", (double)Int(_machine, a, 3, 0)), ("Reverses", LuaValue.FromBool(!Arg(a, 4).IsNil && a[4].IsTruthy)), ("DelayTime", (double)F(a, 5))))]);
        Define(Type("PhysicalProperties"), "new", (_, a) =>
        {
            if (Unwrap(Arg(a, 0)) is EnumItem) throw Unmodeled("PhysicalProperties of a material");
            double At(int i, double fallback) => Arg(a, i).IsNil ? fallback : F(a, i);
            return [Wrap(new Record("PhysicalProperties", ("Density", At(0, 0.7)), ("Friction", At(1, 0.3)), ("Elasticity", At(2, 0.5)), ("FrictionWeight", At(3, 1)), ("ElasticityWeight", At(4, 1)), ("AcousticAbsorption", At(5, 1))))];
        });
        string[] faces = ["Right", "Top", "Back", "Left", "Bottom", "Front"];
        Define(Type("Faces"), "new", (_, a) => { var set = a.Select(Unwrap).OfType<EnumItem>().Where(e => e.Type == "NormalId").Select(e => e.Name).ToHashSet(); return [Wrap(new Record("Faces", faces.Select(f => (f, LuaValue.FromBool(set.Contains(f)))).ToArray()))]; });
        Define(Type("Axes"), "new", (_, a) =>
        {
            var set = a.Select(Unwrap).OfType<EnumItem>().Select(e => e.Name switch { "X" or "Right" or "Left" => "X", "Y" or "Top" or "Bottom" => "Y", "Z" or "Back" or "Front" => "Z", _ => "" }).ToHashSet();
            LuaValue Has(string axis) => LuaValue.FromBool(set.Contains(axis));
            return [Wrap(new Record("Axes", ("X", Has("X")), ("Y", Has("Y")), ("Z", Has("Z")), ("Right", Has("X")), ("Left", Has("X")), ("Top", Has("Y")), ("Bottom", Has("Y")), ("Back", Has("Z")), ("Front", Has("Z"))))];
        });

        var color3 = Type("Color3");
        LuaValue Color(double r, double gr, double b) => Wrap(new Record("Color3", ("R", (double)(float)r), ("G", (double)(float)gr), ("B", (double)(float)b)));
        Define(color3, "new", (_, a) => [Color(F(a, 0), F(a, 1), F(a, 2))]);
        Define(color3, "fromRGB", (_, a) => [Color(F(a, 0) / 255f, F(a, 1) / 255f, F(a, 2) / 255f)]);
        Define(color3, "fromHex", (_, a) => { var hex = Str(a, 0).TrimStart('#'); if (hex.Length == 3) hex = string.Concat(hex.Select(c => $"{c}{c}")); if (hex.Length != 6 || !int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var n)) throw _machine.Error("Unable to convert characters to hex value"); return [Color((n >> 16) / 255f, (n >> 8 & 255) / 255f, (n & 255) / 255f)]; });
        Define(color3, "fromHSV", (_, a) =>
        {
            float h = F(a, 0) * 6, s = F(a, 1), v = F(a, 2); var i = (int)MathF.Floor(h) % 6; var f = h - MathF.Floor(h); float p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
            return [i switch { 0 => Color(v, t, p), 1 => Color(q, v, p), 2 => Color(p, v, t), 3 => Color(p, q, v), 4 => Color(t, p, v), _ => Color(v, p, q) }];
        });

        LuaValue Brick((int Number, string Name, int Rgb) c)
        {
            var color = Color((c.Rgb >> 16) / 255f, (c.Rgb >> 8 & 255) / 255f, (c.Rgb & 255) / 255f); var parts = (Record)Unwrap(color)!;
            return Wrap(new Record("BrickColor", ("Name", LuaValue.FromString(c.Name)), ("Number", c.Number), ("Color", color), ("r", parts.Fields["R"]), ("g", parts.Fields["G"]), ("b", parts.Fields["B"])));
        }
        var brick = Type("BrickColor");
        Define(brick, "new", (_, a) =>
        {
            var found = Arg(a, 0).IsString ? Palette.Colors.FirstOrDefault(c => c.Name == Str(a, 0)) : a.Length == 1 && a[0].IsNumber ? Palette.Colors.FirstOrDefault(c => c.Number == (int)a[0].Number) : throw Unmodeled("BrickColor.new from components");
            return [Brick(found.Name is null ? Palette.Colors.First(c => c.Number == 194) : found)];
        });
        foreach (var (name, color) in new[] { ("White", "White"), ("Gray", "Medium stone grey"), ("DarkGray", "Dark stone grey"), ("Black", "Black"), ("Red", "Bright red"), ("Yellow", "Bright yellow"), ("Green", "Dark green"), ("Blue", "Bright blue") }) Define(brick, name, (_, _) => [Brick(Palette.Colors.First(c => c.Name == color))]);

        LuaTable Empty() => new();
        Define(Type("RaycastParams"), "new", (_, _) => [Wrap(new QueryParams("RaycastParams", new() { ["FilterDescendantsInstances"] = Empty(), ["FilterType"] = Item("RaycastFilterType", "Exclude"), ["IncludeInstances"] = LuaValue.Nil, ["ExcludeInstances"] = LuaValue.Nil, ["IgnoreWater"] = false, ["CollisionGroup"] = "Default", ["RespectCanCollide"] = false, ["BruteForceAllSlow"] = false }))]);
        Define(Type("OverlapParams"), "new", (_, _) => [Wrap(new QueryParams("OverlapParams", new() { ["FilterDescendantsInstances"] = Empty(), ["FilterType"] = Item("RaycastFilterType", "Exclude"), ["IncludeInstances"] = LuaValue.Nil, ["ExcludeInstances"] = LuaValue.Nil, ["MaxParts"] = 0, ["CollisionGroup"] = "Default", ["RespectCanCollide"] = false, ["Tolerance"] = 0, ["BruteForceAllSlow"] = false }))]);
        Define(Type("Random"), "new", (_, a) => [Wrap(new RandomHost(new RobloxRandom(Arg(a, 0).IsNil ? 0 : Number(_machine, a, 0))))]);

        LuaValue Keypoint(string type, params (string, LuaValue)[] fields) => Wrap(new Record(type, fields));
        Define(Type("NumberSequenceKeypoint"), "new", (_, a) => [Keypoint("NumberSequenceKeypoint", ("Time", (double)F(a, 0)), ("Value", (double)F(a, 1)), ("Envelope", (double)F(a, 2)))]);
        Define(Type("ColorSequenceKeypoint"), "new", (_, a) => [Keypoint("ColorSequenceKeypoint", ("Time", (double)F(a, 0)), ("Value", Arg(a, 1)))]);
        LuaValue Sequence(string type, LuaValue[] a)
        {
            if (Arg(a, 0).IsTable) return Wrap(new Record(type, ("Keypoints", a[0].AsTable.Clone())));
            var points = new LuaTable(); var last = a.Length > 1 ? a[1] : a[0];
            LuaValue Point(double t, LuaValue v) => type == "NumberSequence" ? Keypoint(type + "Keypoint", ("Time", t), ("Value", v), ("Envelope", 0)) : Keypoint(type + "Keypoint", ("Time", t), ("Value", v));
            points.Set(1, Point(0, a[0])); points.Set(2, Point(1, last));
            return Wrap(new Record(type, ("Keypoints", points)));
        }
        foreach (var name in new[] { "NumberSequence", "ColorSequence" }) Define(Type(name), "new", (_, a) => [Sequence(name, a)]);

        var vector = g.Get("vector").AsTable;
        vector.Set("zero", Vector(Vec3.Zero)); vector.Set("one", Vector(Vec3.One));
        Define(vector, "magnitude", (_, a) => [(double)VecArg(a, 0).Magnitude]);
        Define(vector, "normalize", (_, a) => [Vector(VecArg(a, 0).Unit)]);
        Define(vector, "dot", (_, a) => [(double)VecArg(a, 0).Dot(VecArg(a, 1))]);
        Define(vector, "cross", (_, a) => [Vector(VecArg(a, 0).Cross(VecArg(a, 1)))]);
        Define(vector, "angle", (_, a) => [RobloxMath.LibraryAngle(VecArg(a, 0), VecArg(a, 1), Arg(a, 2).IsNil ? null : VecArg(a, 2))]);
        foreach (var (name, map) in new (string, Func<float, float>)[] { ("floor", MathF.Floor), ("ceil", MathF.Ceiling), ("abs", MathF.Abs), ("sign", v => v > 0 ? 1 : v < 0 ? -1 : 0) }) Define(vector, name, (_, a) => [Vector(VecArg(a, 0).Map(map))]);
        Define(vector, "max", (_, a) => [Vector(Enumerable.Range(1, a.Length - 1).Aggregate(VecArg(a, 0), (v, i) => v.Max(VecArg(a, i))))]);
        Define(vector, "min", (_, a) => [Vector(Enumerable.Range(1, a.Length - 1).Aggregate(VecArg(a, 0), (v, i) => v.Min(VecArg(a, i))))]);
        Define(vector, "clamp", (_, a) => [Vector(VecArg(a, 0).Max(VecArg(a, 1)).Min(VecArg(a, 2)))]);
        Define(vector, "lerp", (_, a) => [Vector(VecArg(a, 0).Lerp(VecArg(a, 1), F(a, 2)))]);
    }

    private LuaValue Item(string type, string name) => Wrap(_enums.Get(type)!.Items.First(i => i.Name == name));
    private static Vec3 NormalOf(string face) => face switch { "Right" => Vec3.UnitX, "Left" => -Vec3.UnitX, "Top" => Vec3.UnitY, "Bottom" => -Vec3.UnitY, "Back" => Vec3.UnitZ, _ => -Vec3.UnitZ };

    private Instance? Service(string name)
    {
        if (_game.Children.FirstOrDefault(c => c.Class.Name == name) is { } found) return found;
        if (!ApiData.Classes.TryGetValue(name, out var type) || !type.IsService) return null;
        var service = new Instance(type);
        service.SetParent(_game);
        return service;
    }

    private static string Display(HostValue value) => value switch
    {
        Instance i => i.Name,
        EnumItem e => e.ToString(),
        EnumType e => e.Name,
        EnumRoot => "Enums",
        Vector2Host v => $"{LuaNumber.ToLuauString(v.Value.X)}, {LuaNumber.ToLuauString(v.Value.Y)}",
        CFrameHost c => string.Join(", ", c.Value.Components.Select(n => LuaNumber.ToLuauString(n))),
        Signal s => "Signal " + s.Name,
        Connection => "Connection",
        Record { TypeName: "BrickColor" } r => r.Fields["Name"].AsString.ToLatin1(),
        Record { TypeName: "UDim2" } r => $"{{{string.Join(", ", ((Record)Unwrap(r.Fields["X"])!).Fields.Values)}}}, {{{string.Join(", ", ((Record)Unwrap(r.Fields["Y"])!).Fields.Values)}}}",
        Record { TypeName: "Color3" or "UDim" or "NumberRange" } r => string.Join(r.TypeName == "NumberRange" ? " " : ", ", r.Fields.Values),
        _ => throw Unmodeled("the text of a " + value.TypeName),
    };
}
