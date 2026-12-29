using System.Numerics;
using Fable.Luau;
using Fable.Luau.Runtime;
using static Fable.Luau.Runtime.StandardLibrary;

namespace Fable.Roblox;

/// <summary>Members of engine values: properties, methods and operators.</summary>
public sealed partial class RobloxHost
{
    private readonly Dictionary<(string, string), LuaValue> _methods = [];

    private LuaValue Method(string type, string name, BuiltinBody body)
    {
        if (!_methods.TryGetValue((type, name), out var method)) _methods[(type, name)] = method = Fn(name, body);
        return method;
    }

    private LuaValue Get(HostValue target, LuaValue key)
    {
        if (!key.IsString) throw _machine.Error($"invalid argument #2 (string expected, got {key.TypeName})");
        var name = key.AsString.ToLatin1();
        switch (target)
        {
            case Record r:
                if (r.Fields.TryGetValue(name, out var field)) return field;
                if (r.TypeName == "DateTime") return DateMember(r, name);
                if (r.TypeName == "Color3") return Method("Color3", name, name switch { "Lerp" => (_, a) => { var x = Need<Record>(a, 0, "Color3"); var y = Need<Record>(a, 1, "Color3"); var t = F(a, 2); return [Wrap(new Record("Color3", new[] { "R", "G", "B" }.Select(c => (c, (LuaValue)(double)(float)(x.Number(c) + (y.Number(c) - x.Number(c)) * t))).ToArray()))]; }, "ToHex" => (_, a) => { var x = Need<Record>(a, 0, "Color3"); return [LuaValue.FromString(string.Concat(new[] { "R", "G", "B" }.Select(c => ((int)Math.Round(x.Number(c) * 255)).ToString("x2"))))]; }, _ => throw Invalid(name, r.TypeName) });
                if (r.TypeName == "Region3" && name == "ExpandToGrid") return Method("Region3", name, (_, a) =>
                {
                    var (low, high) = Corners(Need<Record>(a, 0, "Region3")); var step = F(a, 1);
                    if (!(step > 0)) throw _machine.Error("Resolution must be a positive number");
                    return [Region(low.Map(x => MathF.Floor(x / step) * step), high.Map(x => MathF.Ceiling(x / step) * step))];
                });
                if (r.TypeName == "UDim2" && name == "Lerp") return Method("UDim2", name, (_, a) =>
                {
                    Record from = Need<Record>(a, 0, "UDim2"), to = Need<Record>(a, 1, "UDim2"); var t = F(a, 2);
                    LuaValue Axis(string axis)
                    {
                        Record x = (Record)Unwrap(from.Fields[axis])!, y = (Record)Unwrap(to.Fields[axis])!;
                        var (scale, offset) = RobloxMath.LerpDim((float)x.Number("Scale"), (int)x.Number("Offset"), (float)y.Number("Scale"), (int)y.Number("Offset"), t);
                        return Wrap(new Record("UDim", ("Scale", (double)scale), ("Offset", offset)));
                    }
                    LuaValue ax = Axis("X"), ay = Axis("Y");
                    return [Wrap(new Record("UDim2", ("X", ax), ("Y", ay), ("Width", ax), ("Height", ay)))];
                });
                throw Invalid(name, r.TypeName);
            case EnumRoot root: return name == "GetEnums" ? throw Unmodeled("Enum:GetEnums") : root.Get(name) is { } found ? Wrap(found) : throw _machine.Error($"{name} is not a valid member of \"Enum\"");
            case EnumType type:
                return name switch
                {
                    "GetEnumItems" => Method("Enum", name, (_, a) => { var list = new LuaTable(); var n = 0; foreach (var i in Need<EnumType>(a, 0, "Enum").Items) list.Set(++n, Wrap(i)); return [list]; }),
                    "FromName" => Method("Enum", name, (_, a) => [Wrap(Need<EnumType>(a, 0, "Enum").Items.FirstOrDefault(i => i.Name == Str(a, 1)))]),
                    "FromValue" => Method("Enum", name, (_, a) => [Wrap(Need<EnumType>(a, 0, "Enum").Items.FirstOrDefault(i => i.Value == Number(_machine, a, 1)))]),
                    _ => type.Items.FirstOrDefault(i => i.Name == name) is { } item ? Wrap(item) : throw _machine.Error($"{name} is not a valid member of \"Enum.{type.Name}\""),
                };
            case EnumItem item:
                return name switch { "Name" => LuaValue.FromString(item.Name), "Value" => item.Value, "EnumType" => Wrap(_enums.Get(item.Type)), "IsA" => Method("EnumItem", name, (_, a) => [Need<EnumItem>(a, 0, "EnumItem").Type == Str(a, 1)]), _ => throw Invalid(name, "EnumItem") };
            case QueryParams p:
                if (p.Members.TryGetValue(name, out var member)) return member;
                if (name == "AddToFilter") return Method("Params", name, (_, a) => { var filter = Need<QueryParams>(a, 0, "RaycastParams").Members["FilterDescendantsInstances"].AsTable; foreach (var i in a[1].IsTable ? a[1].AsTable.Pairs().Select(x => x.Value) : [a[1]]) filter.Set(filter.Length() + 1, i); return []; });
                throw Invalid(name, p.TypeName);
            case RandomHost:
                return Method("Random", name, name switch
                {
                    "NextInteger" => (_, a) => [(double)Need<RandomHost>(a, 0, "Random").Generator.NextInteger((long)Number(_machine, a, 1), (long)Number(_machine, a, 2))],
                    "NextNumber" => (_, a) => [a.Length > 1 ? Need<RandomHost>(a, 0, "Random").Generator.NextNumber(Number(_machine, a, 1), Number(_machine, a, 2)) : Need<RandomHost>(a, 0, "Random").Generator.NextNumber()],
                    "NextUnitVector" => (_, a) => { var (x, y, z) = Need<RandomHost>(a, 0, "Random").Generator.NextUnitVector(); return [Vector(new((float)x, (float)y, (float)z))]; },
                    "Clone" => (_, a) => [Wrap(new RandomHost(Need<RandomHost>(a, 0, "Random").Generator.Clone()))],
                    "Shuffle" => (_, a) => { var t = Table(_machine, a, 1); var items = Enumerable.Range(1, t.Length()).Select(i => t.Get(i)).ToArray(); Need<RandomHost>(a, 0, "Random").Generator.Shuffle(items); for (var i = 0; i < items.Length; i++) t.Set(i + 1, items[i]); return []; },
                    _ => throw Invalid(name, "Random"),
                });
            case Signal:
                return Method("Signal", name, name switch
                {
                    "Connect" or "Once" or "ConnectParallel" => (_, _) => [Wrap(new Connection())],
                    "Wait" => (_, _) => throw Unmodeled("waiting for an engine event"),
                    _ => throw Invalid(name, "RBXScriptSignal"),
                });
            case Connection c: return name switch { "Connected" => c.Connected, "Disconnect" => Method("Connection", name, (_, a) => { Need<Connection>(a, 0, "Connection").Connected = false; return []; }), _ => throw Invalid(name, "RBXScriptConnection") };
            case CFrameHost c: return CFrameMember(c.Value, name);
            case Vector2Host v:
                return name switch
                {
                    "X" => (double)v.Value.X, "Y" => (double)v.Value.Y, "Magnitude" => (double)v.Value.Magnitude, "Unit" => Wrap(new Vector2Host(v.Value.Unit)),
                    _ => Method("Vector2", name, name switch
                    {
                        "Dot" => (_, a) => [(double)V2(a, 0).Dot(V2(a, 1))], "Cross" => (_, a) => [(double)V2(a, 0).Cross(V2(a, 1))], "Lerp" => (_, a) => [Wrap(new Vector2Host(V2(a, 0).Lerp(V2(a, 1), F(a, 2))))],
                        "Max" => (_, a) => [Wrap(new Vector2Host(V2(a, 0).Max(V2(a, 1))))], "Min" => (_, a) => [Wrap(new Vector2Host(V2(a, 0).Min(V2(a, 1))))],
                        "Abs" => (_, a) => [Wrap(new Vector2Host(V2(a, 0).Map(MathF.Abs)))], "Floor" => (_, a) => [Wrap(new Vector2Host(V2(a, 0).Map(MathF.Floor)))], "Ceil" => (_, a) => [Wrap(new Vector2Host(V2(a, 0).Map(MathF.Ceiling)))],
                        "Angle" => (_, a) => [(double)V2(a, 0).Angle(V2(a, 1), !Arg(a, 2).IsNil && a[2].IsTruthy)], "FuzzyEq" => (_, a) => [V2(a, 0).FuzzyEq(V2(a, 1), Arg(a, 2).IsNil ? 1e-5 : Number(_machine, a, 2))],
                        _ => throw Invalid(name, "Vector2"),
                    }),
                };
            case Instance i: return InstanceMember(i, name);
            default: throw Unmodeled(target.TypeName);
        }
    }

    private Vec2 V2(LuaValue[] a, int i) => Need<Vector2Host>(a, i, "Vector2").Value;
    private LuaRuntimeException Invalid(string name, string type) => _machine.Error($"{name} is not a valid member of {type}");

    private LuaValue? VectorMember(Vector3 vector, string name)
    {
        var v = ToVec(vector);
        BuiltinBody? body = name switch
        {
            "Dot" => (_, a) => [(double)VecArg(a, 0).Dot(VecArg(a, 1))], "Cross" => (_, a) => [Vector(VecArg(a, 0).Cross(VecArg(a, 1)))], "Lerp" => (_, a) => [Vector(VecArg(a, 0).Lerp(VecArg(a, 1), F(a, 2)))],
            "Max" => (_, a) => [Vector(VecArg(a, 0).Max(VecArg(a, 1)))], "Min" => (_, a) => [Vector(VecArg(a, 0).Min(VecArg(a, 1)))],
            "Abs" => (_, a) => [Vector(VecArg(a, 0).Map(MathF.Abs))], "Floor" => (_, a) => [Vector(VecArg(a, 0).Map(MathF.Floor))], "Ceil" => (_, a) => [Vector(VecArg(a, 0).Map(MathF.Ceiling))], "Sign" => (_, a) => [Vector(VecArg(a, 0).Map(x => x > 0 ? 1 : x < 0 ? -1 : 0))],
            "Angle" => (_, a) => [(double)VecArg(a, 0).Angle(VecArg(a, 1), Arg(a, 2).IsNil ? null : VecArg(a, 2))], "FuzzyEq" => (_, a) => [VecArg(a, 0).FuzzyEq(VecArg(a, 1), Arg(a, 2).IsNil ? 1e-5 : Number(_machine, a, 2))],
            _ => null,
        };
        if (body is not null) return Method("Vector3", name, body);
        return name == "Magnitude" ? (LuaValue)(double)v.Magnitude : name == "Unit" ? Vector(v.Unit) : (LuaValue?)null;
    }

    private LuaValue CFrameMember(CFrameValue c, string name)
    {
        switch (name)
        {
            case "Position" or "p": return Vector(c.P);
            case "X": return (double)c.P.X; case "Y": return (double)c.P.Y; case "Z": return (double)c.P.Z;
            case "Rotation": return Wrap(new CFrameHost(c.Rotation));
            case "LookVector": return Vector(c.LookVector);
            case "RightVector" or "XVector": return Vector(c.XVector);
            case "UpVector" or "YVector": return Vector(c.YVector);
            case "ZVector": return Vector(c.ZVector);
        }
        CFrameValue Self(LuaValue[] a) => Frame(a, 0);
        LuaValue[] Angles(LuaValue[] a, string order) { var (x, y, z) = Self(a).ToEulerAngles(order); return [(double)x, (double)y, (double)z]; }
        LuaValue[] Vectors(LuaValue[] a, Func<Vec3, Vec3> map) => Enumerable.Range(1, a.Length - 1).Select(i => Vector(map(VecArg(a, i)))).ToArray();
        LuaValue[] Frames(LuaValue[] a, Func<CFrameValue, CFrameValue> map) => Enumerable.Range(1, a.Length - 1).Select(i => Wrap(new CFrameHost(map(Frame(a, i))))).ToArray();
        return Method("CFrame", name, name switch
        {
            "Inverse" => (_, a) => [Wrap(new CFrameHost(Self(a).Inverse()))],
            "Lerp" => (_, a) => [Wrap(new CFrameHost(Self(a).Lerp(Frame(a, 1), F(a, 2))))],
            "ToWorldSpace" => (_, a) => Frames(a, f => Self(a) * f), "ToObjectSpace" => (_, a) => Frames(a, f => Self(a).ToObjectSpace(f)),
            "PointToWorldSpace" => (_, a) => Vectors(a, Self(a).PointToWorld), "PointToObjectSpace" => (_, a) => Vectors(a, Self(a).PointToObject),
            "VectorToWorldSpace" => (_, a) => Vectors(a, Self(a).Rotate), "VectorToObjectSpace" => (_, a) => Vectors(a, Self(a).RotateInverse),
            "GetComponents" or "components" => (_, a) => Self(a).Components.Select(x => (LuaValue)(double)x).ToArray(),
            "ToEulerAnglesXYZ" => (_, a) => Angles(a, "XYZ"), "ToEulerAnglesYXZ" or "ToOrientation" => (_, a) => Angles(a, "YXZ"),
            _ => throw Invalid(name, "CFrame"),
        });
    }

    private LuaValue Operate(string op, LuaValue a, LuaValue b)
    {
        var x = Unwrap(a); var y = Unwrap(b);
        if (x is CFrameHost f)
        {
            if (op == "mul" && y is CFrameHost g) return Wrap(new CFrameHost(f.Value * g.Value));
            if (op == "mul" && b.Kind == ValueKind.Vector) return Vector(f.Value.PointToWorld(ToVec(b.AsVector)));
            if (op is "add" or "sub" && b.Kind == ValueKind.Vector) return Wrap(new CFrameHost(f.Value.WithPosition(op == "add" ? f.Value.P + ToVec(b.AsVector) : f.Value.P - ToVec(b.AsVector))));
        }
        if (x is Vector2Host || y is Vector2Host)
        {
            Vec2 Side(HostValue? h, LuaValue v) => h is Vector2Host t ? t.Value : v.IsNumber ? new((float)v.Number, (float)v.Number) : throw _machine.Error("invalid Vector2 operand");
            if (op == "unm") return Wrap(new Vector2Host(((Vector2Host)x!).Value * -1f));
            if (op == "div" && b.IsNumber && x is Vector2Host d) return Wrap(new Vector2Host(d.Value / (float)b.Number));
            Vec2 l = Side(x, a), r = Side(y, b);
            return Wrap(new Vector2Host(op switch { "add" => l + r, "sub" => l - r, "mul" => new(l.X * r.X, l.Y * r.Y), _ => new(l.X / r.X, l.Y / r.Y) }));
        }
        if (x is Record { TypeName: "UDim2" or "UDim" } p && y is Record q && q.TypeName == p.TypeName && op is "add" or "sub")
        {
            LuaValue Dim(Record l, Record r) => Wrap(new Record("UDim", ("Scale", (double)(float)(l.Number("Scale") + (op == "add" ? 1 : -1) * r.Number("Scale"))), ("Offset", l.Number("Offset") + (op == "add" ? 1 : -1) * r.Number("Offset"))));
            var l0 = (Record)x; var r0 = (Record)y!;
            if (l0.TypeName == "UDim") return Dim(l0, r0);
            LuaValue Axis(string axis) => Dim((Record)Unwrap(l0.Fields[axis])!, (Record)Unwrap(r0.Fields[axis])!);
            LuaValue ax = Axis("X"), ay = Axis("Y");
            return Wrap(new Record("UDim2", ("X", ax), ("Y", ay), ("Width", ax), ("Height", ay)));
        }
        throw _machine.Error($"attempt to perform arithmetic ({op}) on {TypeOf(a)} and {TypeOf(b)}");
    }

    // ---- instances ------------------------------------------------------------------------------------------------

    private LuaValue InstanceMember(Instance i, string name)
    {
        switch (name)
        {
            case "Name": return LuaValue.FromString(i.Name);
            case "ClassName": return LuaValue.FromString(i.Class.Name);
            case "Parent": return Wrap(i.Parent);
        }
        if (i.Class.Find(name) is { } property) return Read(i, property);
        if (i.Class.HasEvent(name)) return Wrap(i.Signals.TryGetValue(name, out var signal) ? signal : i.Signals[name] = new Signal(name));
        if (i.Class.HasFunction(name)) return Method("Instance", name, (_, a) => Invoke(Need<Instance>(a, 0, "Instance"), name, a));
        if (i.Children.FirstOrDefault(c => c.Name == name) is { } child) return Wrap(child);
        throw _machine.Error($"{name} is not a valid member of {i.Class.Name} \"{i.FullName(_machine.Budget)}\"");
    }

    private static bool IsPart(Instance i) => i.Class.Is("BasePart");
    private static CFrameValue Placement(Instance i) => i.Properties.TryGetValue("CFrame", out var c) ? ((CFrameHost)Unwrap(c)!).Value : CFrameValue.Identity;
    private Vec3 Size(Instance i) => ToVec(Read(i, i.Class.Find("Size")!).AsVector);
    private bool Flag(Instance i, string name) => Read(i, i.Class.Find(name)!).AsBool;
    private bool InWorld(Instance i) => i.IsInside(_workspace);

    private double Mass(Instance part)
    {
        if (part.Class.Name != "Part" && part.Class.Name != "SpawnLocation" && part.Class.Name != "Seat") throw Unmodeled("the mass of a " + part.Class.Name);
        if (Unwrap(Read(part, part.Class.Find("CustomPhysicalProperties")!)) is not Record physical) return 0.7 * Volume(part);
        return physical.Number("Density") * Volume(part);
    }
    private double Volume(Instance part)
    {
        var size = Size(part);
        return ShapeOf(part) switch
        {
            "Block" => (double)size.X * size.Y * size.Z,
            "Ball" => Math.PI / 6 * Math.Pow(Math.Min(size.X, Math.Min(size.Y, size.Z)), 3),
            _ => throw Unmodeled("the mass of a non-block part"),
        };
    }
    private string ShapeOf(Instance part) => part.Class.Find("Shape") is { } shape ? ((EnumItem)Unwrap(Read(part, shape))!).Name : "Block";

    private LuaValue Default(Instance i, ApiData.Property property)
    {
        if (IsPart(i))
            switch (property.Name)
            {
                case "CanCollide" or "CanTouch" or "CanQuery" or "CastShadow" or "EnableFluidForces": return true;
                case "Size": return Vector(new(4, 1.2f, 2));
                case "CFrame" or "PivotOffset": return Wrap(new CFrameHost(CFrameValue.Identity));
                case "Shape": return Item("PartType", "Block");
                case "Material": return Item("Material", "Plastic");
                case "CustomPhysicalProperties": return LuaValue.Nil;
                case "AssemblyLinearVelocity" or "AssemblyAngularVelocity" or "Velocity" or "RotVelocity": return Vector(Vec3.Zero);
            }
        if (property.Name is "Archivable" or "Enabled" or "Visible" or "ResetOnSpawn") return true;
        switch (property.Category)
        {
            case 'P': return property.Type switch { "bool" => LuaValue.False, "string" or "ProtectedString" or "BinaryString" => "", _ => 0 };
            case 'C': return LuaValue.Nil;
            case 'D' when property.Type == "Vector3": return Vector(Vec3.Zero);
            case 'D' when property.Type is "Content" or "ContentId": return "";
        }
        throw Unmodeled($"the default of {i.Class.Name}.{property.Name}");
    }

    private LuaValue Read(Instance i, ApiData.Property property)
    {
        if (IsPart(i))
            switch (property.Name)
            {
                case "Position": return Vector(Placement(i).P);
                case "Orientation" or "Rotation": { var (x, y, z) = Placement(i).ToEulerAngles("YXZ"); const float d = 180 / MathF.PI; return Vector(new(x * d, y * d, z * d)); }
                case "Mass": return (double)(float)Mass(i);
                case "AssemblyMass": return Flag(i, "Anchored") ? double.PositiveInfinity : (double)(float)Mass(i);
                case "AssemblyRootPart": return InWorld(i) ? Wrap(i) : LuaValue.Nil;
                case "AssemblyCenterOfMass": return Vector(Placement(i).P);
                case "CenterOfMass": return Vector(Vec3.Zero);
                case "ExtentsCFrame": return Read(i, i.Class.Find("CFrame")!);
                case "ExtentsSize": return Read(i, i.Class.Find("Size")!);
            }
        if (i == _game && property.Name is "PlaceId" or "GameId" or "PlaceVersion" or "CreatorId") return 0;
        if (i == _workspace && property.Name == "Terrain") return Wrap(i.Children.FirstOrDefault(c => c.Class.Name == "Terrain"));
        if (i.Class.Name == "Players" && property.Name == "LocalPlayer") throw Unmodeled("Players.LocalPlayer");
        return i.Properties.TryGetValue(property.Name, out var value) ? value : Default(i, property);
    }

    private void Set(HostValue target, string name, LuaValue value)
    {
        if (target is QueryParams bag)
        {
            if (!bag.Members.ContainsKey(name)) throw Invalid(name, bag.TypeName);
            if (value.IsTable) value = value.AsTable.Clone();
            bag.Members[name] = value;
            return;
        }
        if (target is not Instance i) throw _machine.Error($"{name} cannot be assigned to");
        switch (name)
        {
            case "Name": i.Name = value.IsString ? value.AsString.ToLatin1() : throw _machine.Error("Name must be a string"); return;
            case "Parent":
            {
                var parent = value.IsNil ? null : Unwrap(value) as Instance ?? throw _machine.Error("invalid argument #3 (Instance expected)");
                if (i.Locked) { if (parent is null) return; throw _machine.Error($"The Parent property of {i.Name} is locked, current parent: NULL, new parent {parent.Name}"); }
                if (parent == i || parent?.IsInside(i) == true) throw _machine.Error($"Attempt to set parent of {i.FullName(_machine.Budget)} to {parent.FullName(_machine.Budget)} would result in circular reference");
                i.SetParent(parent);
                return;
            }
        }
        if (i.Class.Find(name) is not { } property) throw _machine.Error($"{name} is not a valid member of {i.Class.Name} \"{i.FullName(_machine.Budget)}\"");
        if (IsPart(i))
        {
            if (name == "Position") { i.Properties["CFrame"] = Wrap(new CFrameHost(Placement(i).WithPosition(ToVec(value.AsVector)))); return; }
            if (name is "Orientation" or "Rotation") { var v = ToVec(value.AsVector) * (MathF.PI / 180); i.Properties["CFrame"] = Wrap(new CFrameHost(CFrameValue.FromEulerAngles(v.X, v.Y, v.Z, "YXZ").WithPosition(Placement(i).P))); return; }
        }
        if (property.Category == 'E' && value.IsString) value = Item(property.Type, value.AsString.ToLatin1());
        else if (property.Category == 'E' && value.IsNumber) value = Wrap(_enums.Get(property.Type)!.Items.First(x => x.Value == value.Number));
        else if (property.Type == "float" && value.IsNumber) value = (double)(float)value.Number;
        i.Properties[name] = value;
    }

    private LuaValue[] Invoke(Instance i, string name, LuaValue[] a)
    {
        switch (name)
        {
            case "IsA": return [i.Class.Is(Str(a, 1))];
            case "GetChildren" or "children": return [ListOf(i.Children)];
            case "GetDescendants": return [ListOf(Walk(i))];
            case "FindFirstChild": return [Wrap((!Arg(a, 2).IsNil && a[2].IsTruthy ? Walk(i) : i.Children).FirstOrDefault(c => c.Name == Str(a, 1)))];
            case "FindFirstChildOfClass": return [Wrap(i.Children.FirstOrDefault(c => c.Class.Name == Str(a, 1)))];
            case "FindFirstChildWhichIsA": return [Wrap((!Arg(a, 2).IsNil && a[2].IsTruthy ? Walk(i) : i.Children).FirstOrDefault(c => c.Class.Is(Str(a, 1))))];
            case "FindFirstDescendant": return [Wrap(Walk(i).FirstOrDefault(c => c.Name == Str(a, 1)))];
            case "FindFirstAncestor" or "FindFirstAncestorOfClass" or "FindFirstAncestorWhichIsA":
                for (var at = i.Parent; at is not null; at = at.Parent) if (name.EndsWith("OfClass") ? at.Class.Name == Str(a, 1) : name.EndsWith("IsA") ? at.Class.Is(Str(a, 1)) : at.Name == Str(a, 1)) return [Wrap(at)];
                return [LuaValue.Nil];
            case "WaitForChild": return [Wrap(i.Children.FirstOrDefault(c => c.Name == Str(a, 1)) ?? throw Unmodeled("waiting for a child that does not exist"))];
            case "IsDescendantOf": return [Unwrap(Arg(a, 1)) is Instance outer && i.IsInside(outer)];
            case "IsAncestorOf": return [Need<Instance>(a, 1, "Instance").IsInside(i)];
            case "Clone" or "clone": return [Wrap(i.Clone(_machine.Budget))];
            case "Destroy" or "destroy": i.Destroy(_machine.Budget); return [];
            case "Remove" or "remove": i.SetParent(null); return [];
            case "ClearAllChildren": foreach (var child in i.Children.ToArray()) child.Destroy(_machine.Budget); return [];
            case "GetFullName": return [LuaValue.FromString(i.FullName(_machine.Budget))];
            case "SetAttribute": if (Arg(a, 2).IsNil) i.Attributes.Remove(Str(a, 1)); else i.Attributes[Str(a, 1)] = a[2]; return [];
            case "GetAttribute": return [i.Attributes.GetValueOrDefault(Str(a, 1))];
            case "GetAttributes": { var all = new LuaTable(); foreach (var (k, v) in i.Attributes) all.Set(k, v); return [all]; }
            case "AddTag" when i.Class.Name != "CollectionService": if (!i.Tags.Contains(Str(a, 1))) i.Tags.Add(Str(a, 1)); return [];
            case "HasTag" when i.Class.Name != "CollectionService": return [i.Tags.Contains(Str(a, 1))];
            case "RemoveTag" when i.Class.Name != "CollectionService": i.Tags.Remove(Str(a, 1)); return [];
            case "GetTags" when i.Class.Name != "CollectionService": return [Strings(i.Tags)];
            case "GetPropertyChangedSignal" or "GetAttributeChangedSignal": return [Wrap(new Signal(Str(a, 1)))];
            case "IsPropertyModified": return [i.Properties.TryGetValue(Str(a, 1), out var now) && !Record.Equal(now, Default(i, i.Class.Find(Str(a, 1))!))];
            case "ResetPropertyToDefault": i.Properties.Remove(Str(a, 1)); return [];
            case "QueryDescendants":
                try { return [ListOf(Selector.Query(i, Str(a, 1), (item, member) => member == "Name" ? LuaValue.FromString(item.Name) : item.Class.Find(member) is { } p ? Read(item, p) : LuaValue.Nil))]; }
                catch (FormatException error) { throw _machine.Error("Invalid selector: " + error.Message); }
            case "GetPivot" when IsPart(i): return [Wrap(new CFrameHost(Placement(i)))];
            case "PivotTo" when IsPart(i): i.Properties["CFrame"] = a[1]; return [];
            case "GetMass" when IsPart(i): return [(double)(float)Mass(i)];
            case "GetVelocityAtPosition" when IsPart(i): return [Vector(Vec3.Zero)];
            case "IsGrounded" when IsPart(i): return [Flag(i, "Anchored")];
            case "GetConnectedParts" when IsPart(i): return [ListOf([i])];
            case "GetRootPart" when IsPart(i): return [InWorld(i) ? Wrap(i) : LuaValue.Nil];
            case "AngularAccelerationToTorque" or "TorqueToAngularAcceleration" when IsPart(i): return [Rotate(i, VecArg(a, 1), VecOr(a, 2, Vec3.Zero), name[0] == 'A')];
        }
        switch (i.Class.Name)
        {
            case "DataModel":
                if (name is "GetService" or "getService" or "service") return [Wrap(Service(Str(a, 1)) ?? throw _machine.Error($"'{Str(a, 1)}' is not a valid Service name"))];
                if (name == "FindService") return [Wrap(ApiData.Classes.ContainsKey(Str(a, 1)) ? Service(Str(a, 1)) : throw _machine.Error($"'{Str(a, 1)}' is not a valid Service name"))];
                if (name == "IsLoaded") return [true];
                break;
            case "RunService":
                if (name is "IsClient" or "IsRunning") return [true];
                if (name is "IsServer" or "IsStudio" or "IsEdit" or "IsRunMode") return [false];
                break;
            case "CollectionService":
                switch (name)
                {
                    case "AddTag" or "HasTag" or "RemoveTag": return Invoke(Need<Instance>(a, 1, "Instance"), name, [a[1], a[2]]);
                    case "GetTags": return [Strings(Need<Instance>(a, 1, "Instance").Tags)];
                    case "GetTagged": return [ListOf(Walk(_game).Where(d => d.Tags.Contains(Str(a, 1))))];
                    case "GetInstanceAddedSignal" or "GetInstanceRemovedSignal": return [Wrap(new Signal(Str(a, 1)))];
                }
                break;
            case "HttpService":
                if (name == "GenerateGUID") { const string guid = "01234567-89AB-4CDE-8F01-23456789ABCD"; return [LuaValue.FromString(Arg(a, 1).IsNil || a[1].IsTruthy ? "{" + guid + "}" : guid)]; }
                if (name == "UrlEncode") return [LuaValue.FromString(string.Concat(Text(_machine, a, 1).Bytes.Select(b => char.IsAsciiLetterOrDigit((char)b) ? ((char)b).ToString() : "%" + b.ToString("X2"))))];
                break;
            case "Path2D": if (PathCall(i, name, a) is { } path) return path; break;
            case "Terrain": if (TerrainCall(name, a) is { } ground) return ground; break;
            case "TweenService": if (TweenCall(name, a) is { } tween) return tween; break;
            case "Workspace": if (Query(name, a) is { } hits) return hits; break;
        }
        throw Unmodeled($"{i.Class.Name}:{name}");
    }

    private static LuaValue Strings(IEnumerable<string> items) { var table = new LuaTable(); var n = 0; foreach (var item in items) table.Set(++n, LuaValue.FromString(item)); return table; }

    /// <summary>Euler's equation for a solid box: torque = I·a + w × I·w, in world space.</summary>
    private LuaValue Rotate(Instance part, Vec3 input, Vec3 velocity, bool toTorque)
    {
        // Only a simulated assembly has a finite moment of inertia.
        if (Flag(part, "Anchored") || !InWorld(part)) return Vector(toTorque ? new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity) : Vec3.Zero);
        var size = Size(part); var frame = Placement(part); var k = (float)(Mass(part) / 12);
        var inertia = new Vec3(size.Y * size.Y + size.Z * size.Z, size.X * size.X + size.Z * size.Z, size.X * size.X + size.Y * size.Y) * k;
        var gyroscopic = velocity.Cross(frame.Rotate(frame.RotateInverse(velocity) * inertia));
        return Vector(toTorque ? frame.Rotate(frame.RotateInverse(input) * inertia) + gyroscopic : frame.Rotate(frame.RotateInverse(input - gyroscopic) / inertia));
    }

    // ---- terrain --------------------------------------------------------------------------------------------------

    private const float Cell = 4;
    private LuaValue Region(Vec3 low, Vec3 high) => Wrap(new Record("Region3", ("CFrame", Wrap(new CFrameHost(CFrameValue.Identity.WithPosition((low + high) * 0.5f)))), ("Size", Vector(high - low))));

    private static (Vec3 Low, Vec3 High) Corners(Record region) { var centre = ((CFrameHost)Unwrap(region.Fields["CFrame"])!).Value.P; var half = ToVec(region.Fields["Size"].AsVector) * 0.5f; return (centre - half, centre + half); }

    /// <summary>A place without terrain: every cell is air.</summary>
    private LuaValue[]? TerrainCall(string name, LuaValue[] a)
    {
        Vec3 At() => new(F(a, 1), F(a, 2), F(a, 3));
        switch (name)
        {
            case "WorldToCell": return [Vector((VecArg(a, 1) * (1 / Cell)).Map(MathF.Floor))];
            case "CellCenterToWorld": return [Vector((At() + new Vec3(0.5f, 0.5f, 0.5f)) * Cell)];
            case "CellCornerToWorld": return [Vector(At() * Cell)];
            case "CountCells": return [0];
            case "ReadVoxels":
            {
                var (low, high) = Corners(Need<Record>(a, 1, "Region3"));
                if (Number(_machine, a, 2) != Cell) throw _machine.Error("Resolution has to be equal to 4");
                if (low.Map(x => x % Cell) != Vec3.Zero || high.Map(x => x % Cell) != Vec3.Zero) throw _machine.Error("Region has to be aligned to the grid (use Region3:ExpandToGrid)");
                var size = (high - low) * (1 / Cell);
                if ((double)size.X * size.Y * size.Z > 4194304) throw _machine.Error("Region is too large");
                LuaValue Cells(LuaValue value)
                {
                    LuaTable Axis(float length, Func<LuaValue> item) { var table = new LuaTable(); for (var i = 1; i <= length; i++) { _machine.Budget.Tick(); table.Set(i, item()); } return table; }
                    var cells = Axis(size.X, () => Axis(size.Y, () => Axis(size.Z, () => value)));
                    cells.Set("Size", Vector(size));
                    return cells;
                }
                return [Cells(Item("Material", "Air")), Cells(0)];
            }
        }
        return null;
    }

    // ---- spatial queries ------------------------------------------------------------------------------------------

    private Box BoundsOf(Instance part) => new(Placement(part), Size(part) * 0.5f);
    private Box BoxOf(Instance part) => ShapeOf(part) is "Block" ? BoundsOf(part) : throw Unmodeled("queries against a non-block part");

    private (Vec3 Centre, double Radius)? BallOf(Instance part) { if (ShapeOf(part) != "Ball") return null; var size = Size(part); return (Placement(part).P, Math.Min(size.X, Math.Min(size.Y, size.Z)) / 2); }

    private bool Touching(Instance a, Instance b) => (BallOf(a), BallOf(b)) switch
    {
        ({ } x, { } y) => (x.Centre - y.Centre).Magnitude < x.Radius + y.Radius,
        ({ } x, null) => Space.Overlaps(x.Centre, x.Radius, BoxOf(b)),
        (null, { } y) => Space.Overlaps(y.Centre, y.Radius, BoxOf(a)),
        _ => Space.Overlaps(BoxOf(a), BoxOf(b)),
    };

    private IEnumerable<Instance> Candidates(QueryParams? filter)
    {
        HashSet<Instance> Set(string name) => filter!.Members[name].IsNil ? [] : filter.Members[name].AsTable.Pairs().Select(p => Unwrap(p.Value)).OfType<Instance>().ToHashSet();
        bool Under(Instance part, HashSet<Instance> roots) { for (var at = part; at is not null; at = at.Parent) if (roots.Contains(at)) return true; return false; }
        var parts = Walk(_workspace).Where(p => IsPart(p) && p.Class.Name != "Terrain"); // the ground is empty
        if (filter is null) return parts.Where(p => Flag(p, "CanQuery"));
        HashSet<Instance> listed = Set("FilterDescendantsInstances"), include = Set("IncludeInstances"), exclude = Set("ExcludeInstances");
        if (Unwrap(filter.Members["FilterType"]) is EnumItem { Name: "Include" or "Whitelist" }) include.UnionWith(listed); else exclude.UnionWith(listed);
        // An assigned IncludeInstances is a whitelist even when it is empty.
        var only = !filter.Members["IncludeInstances"].IsNil || Unwrap(filter.Members["FilterType"]) is EnumItem { Name: "Include" or "Whitelist" };
        var collide = filter.Members["RespectCanCollide"].AsBool;
        return parts.Where(p => (collide ? Flag(p, "CanCollide") : Flag(p, "CanQuery")) && (!only || Under(p, include)) && !Under(p, exclude));
    }

    private LuaValue[]? Query(string name, LuaValue[] a)
    {
        LuaValue[] Nearest(QueryParams? filter, Func<Box, Hit?> test, Instance? self = null, Func<(Vec3 Centre, double Radius), Hit?>? ball = null)
        {
            Instance? best = null; Hit found = default;
            foreach (var part in Candidates(filter)) if (part != self && (ball is not null && BallOf(part) is { } round ? ball(round) : test(BoxOf(part))) is { } hit && (best is null || hit.Distance < found.Distance)) (best, found) = (part, hit);
            if (best is null) return [LuaValue.Nil];
            return [Wrap(new Record("RaycastResult", ("Instance", Wrap(best)), ("Distance", (double)(float)found.Distance), ("Position", Vector(found.Position)), ("Normal", Vector(found.Normal)), ("Material", Read(best, best.Class.Find("Material")!))))];
        }
        QueryParams? Filter(int i) => Unwrap(Arg(a, i)) as QueryParams;
        LuaValue[] Overlap(QueryParams? filter, Func<Instance, bool> test, Instance? self = null)
        {
            var found = Candidates(filter).Where(p => p != self && test(p));
            if (filter is not null && filter.Members["MaxParts"].Number is > 0 and var limit) found = found.Take((int)limit);
            return [ListOf(found)];
        }
        switch (name)
        {
            case "Raycast": { Vec3 from = VecArg(a, 1), along = VecArg(a, 2); return Nearest(Filter(3), b => Space.Ray(from, along, b), ball: b => Space.Ray(from, along, b.Centre, b.Radius)); }
            case "Blockcast": { var moving = new Box(Frame(a, 1), VecArg(a, 2) * 0.5f); var along = VecArg(a, 3); return Nearest(Filter(4), b => Space.Block(moving, along, b)); }
            case "Spherecast": { var from = VecArg(a, 1); var radius = Number(_machine, a, 2); var along = VecArg(a, 3); return Nearest(Filter(4), b => Space.Sphere(from, radius, along, b)); }
            case "Shapecast":
            {
                var part = Need<Instance>(a, 1, "BasePart"); var along = VecArg(a, 2);
                if (BallOf(part) is { } round) return Nearest(Filter(3), b => Space.Sphere(round.Centre, round.Radius, along, b), part);
                var moving = BoxOf(part);
                return Nearest(Filter(3), b => Space.Block(moving, along, b), part);
            }
            case "GetPartBoundsInBox" or "GetPartBoundsInRadius" or "GetPartsInPart":
            {
                if (name == "GetPartBoundsInRadius") { var from = VecArg(a, 1); var radius = Number(_machine, a, 2); return Overlap(Filter(3), p => Space.Overlaps(from, radius, BoundsOf(p))); }
                // The two "bounds" queries see every part as its bounding box; only this one looks at the shapes.
                if (name == "GetPartsInPart") { var self = Need<Instance>(a, 1, "BasePart"); return Overlap(Filter(2), p => Touching(self, p), self); }
                var area = new Box(Frame(a, 1), VecArg(a, 2) * 0.5f);
                return Overlap(Filter(3), p => Space.Overlaps(area, BoundsOf(p)));
            }
        }
        return null;
    }

    private IEnumerable<Instance> Walk(Instance from) { foreach (var one in from.Descendants()) { _machine.Budget.Tick(); yield return one; } }
}
