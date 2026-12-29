using System.Globalization;
using Fable.Luau;
using Fable.Luau.Runtime;
using static Fable.Luau.Runtime.StandardLibrary;

namespace Fable.Roblox;

/// <summary>Less common datatypes, Path2D and TweenService.</summary>
public sealed partial class RobloxHost
{
    private void InstallExtraDatatypes()
    {
        double Short(LuaValue[] a, int i) => Arg(a, i).IsNil ? 0 : (short)Number(_machine, a, i);
        Define(Type("Vector2int16"), "new", (_, a) => [Wrap(new Record("Vector2int16", ("X", Short(a, 0)), ("Y", Short(a, 1))))]);
        Define(Type("Vector3int16"), "new", (_, a) => [Wrap(new Record("Vector3int16", ("X", Short(a, 0)), ("Y", Short(a, 1)), ("Z", Short(a, 2))))]);
        Define(Type("Region3int16"), "new", (_, a) => [Wrap(new Record("Region3int16", ("Min", Wrap(Need<Record>(a, 0, "Vector3int16"))), ("Max", Wrap(Need<Record>(a, 1, "Vector3int16")))))]);
        Define(Type("PathWaypoint"), "new", (_, a) => [Wrap(new Record("PathWaypoint", ("Position", Vector(VecOr(a, 0, Vec3.Zero))), ("Action", Arg(a, 1).IsNil ? Item("PathWaypointAction", "Walk") : a[1]), ("Label", Arg(a, 2).IsNil ? "" : a[2])))]);
        Define(Type("FloatCurveKey"), "new", (_, a) => [Wrap(new Record("FloatCurveKey", ("Time", (double)F(a, 0)), ("Value", (double)F(a, 1)), ("Interpolation", Arg(a, 2).IsNil ? Item("KeyInterpolationMode", "Cubic") : a[2]), ("LeftTangent", 0), ("RightTangent", 0)))]);
        Define(Type("RotationCurveKey"), "new", (_, a) => [Wrap(new Record("RotationCurveKey", ("Time", (double)F(a, 0)), ("Value", Wrap(Need<CFrameHost>(a, 1, "CFrame"))), ("Interpolation", Arg(a, 2).IsNil ? Item("KeyInterpolationMode", "Cubic") : a[2])))]);

        LuaValue Flat() { var zero = Wrap(new Record("UDim", ("Scale", 0), ("Offset", 0))); return Wrap(new Record("UDim2", ("X", zero), ("Y", zero), ("Width", zero), ("Height", zero))); }
        Define(Type("Path2DControlPoint"), "new", (_, a) => [Wrap(new Record("Path2DControlPoint", ("Position", Arg(a, 0).IsNil ? Flat() : a[0]), ("LeftTangent", Arg(a, 1).IsNil ? Flat() : a[1]), ("RightTangent", Arg(a, 2).IsNil ? Flat() : a[2])))]);

        var font = Type("Font");
        LuaValue Font(string family, LuaValue weight, LuaValue style) => Wrap(new Record("Font", ("Family", LuaValue.FromString(family)), ("Weight", weight.IsNil ? Item("FontWeight", "Regular") : weight), ("Style", style.IsNil ? Item("FontStyle", "Normal") : style), ("Bold", Unwrap(weight) is EnumItem { Value: >= 600 })));
        Define(font, "new", (_, a) => [Font(Str(a, 0), Arg(a, 1), Arg(a, 2))]);
        Define(font, "fromName", (_, a) => [Font($"rbxasset://fonts/families/{Str(a, 0)}.json", Arg(a, 1), Arg(a, 2))]);
        Define(font, "fromId", (_, a) => [Font($"rbxassetid://{Str(a, 0)}", Arg(a, 1), Arg(a, 2))]);

        var date = Type("DateTime");
        LuaValue Moment(double millis) => Wrap(new Record("DateTime", ("UnixTimestamp", Math.Floor(millis / 1000)), ("UnixTimestampMillis", millis)));
        Define(date, "now", (_, _) => [Moment(_machine.Clock!.GetUtcNow().ToUnixTimeMilliseconds())]);
        Define(date, "fromUnixTimestamp", (_, a) => [Moment(Math.Floor(Number(_machine, a, 0) * 1000))]);
        Define(date, "fromUnixTimestampMillis", (_, a) => [Moment(Number(_machine, a, 0))]);
        Define(date, "fromUniversalTime", (_, a) =>
        {
            int Part(int i, int fallback) => Int(_machine, a, i, fallback);
            try { return [Moment(new DateTimeOffset(Part(0, 1970), Part(1, 1), Part(2, 1), Part(3, 0), Part(4, 0), Part(5, 0), Part(6, 0), TimeSpan.Zero).ToUnixTimeMilliseconds())]; }
            catch (ArgumentOutOfRangeException) { throw _machine.Error("DateTime.fromUniversalTime: argument out of range"); }
        });
        Define(date, "fromIsoDate", (_, a) => [DateTimeOffset.TryParse(Str(a, 0), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? Moment(time.ToUnixTimeMilliseconds()) : LuaValue.Nil]);
    }

    private LuaValue DateMember(Record date, string name) => Method("DateTime", name, name switch
    {
        "ToIsoDate" => (_, a) => [LuaValue.FromString(DateTimeOffset.FromUnixTimeMilliseconds((long)Need<Record>(a, 0, "DateTime").Number("UnixTimestampMillis")).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))],
        "ToUniversalTime" => (_, a) =>
        {
            var t = DateTimeOffset.FromUnixTimeMilliseconds((long)Need<Record>(a, 0, "DateTime").Number("UnixTimestampMillis")); var parts = new LuaTable();
            foreach (var (key, value) in new[] { ("Year", t.Year), ("Month", t.Month), ("Day", t.Day), ("Hour", t.Hour), ("Minute", t.Minute), ("Second", t.Second), ("Millisecond", t.Millisecond) }) parts.Set(key, value);
            return [parts];
        },
        _ => throw Unmodeled("DateTime:" + name),
    });

    private LuaValue[]? PathCall(Instance path, string name, LuaValue[] a)
    {
        LuaTable Points() => path.Properties.TryGetValue("$points", out var list) ? list.AsTable : (path.Properties["$points"] = new LuaTable()).AsTable;
        switch (name)
        {
            case "SetControlPoints":
                foreach (var point in Table(_machine, a, 1).Pairs()) if (Unwrap(point.Value) is not Record { TypeName: "Path2DControlPoint" }) throw _machine.Error("SetControlPoints expects a list of Path2DControlPoint");
                path.Properties["$points"] = a[1].AsTable.Clone();
                return [];
            case "GetControlPoints": return [Points().Clone()];
            case "GetControlPoint": return [Points().Get(Int(_machine, a, 1))];
            case "UpdateControlPoint": Points().Set(Int(_machine, a, 1), a[2]); return [];
        }
        return null;
    }

    private LuaValue[]? TweenCall(string name, LuaValue[] a)
    {
        if (name == "GetValue") return [(double)(float)Ease(Math.Clamp(Number(_machine, a, 1), 0, 1), Need<EnumItem>(a, 2, "EnumItem").Name, Need<EnumItem>(a, 3, "EnumItem").Name)];
        if (name != "SmoothDamp") return null;
        double time = Math.Max(1e-4, Number(_machine, a, 4)), speed = Arg(a, 5).IsNil ? double.PositiveInfinity : Number(_machine, a, 5), step = Arg(a, 6).IsNil ? 1.0 / 60 : Number(_machine, a, 6);
        if (a[1].IsNumber)
        {
            var (value, velocity) = Damp([a[1].Number], [Number(_machine, a, 2)], [Number(_machine, a, 3)], time, speed, step);
            return [value[0], velocity[0]];
        }
        if (a[1].Kind != ValueKind.Vector) throw Unmodeled("SmoothDamp of a " + TypeOf(a[1]));
        static double[] Parts(Vec3 v) => [v.X, v.Y, v.Z];
        var (at, rate) = Damp(Parts(VecArg(a, 1)), Parts(VecArg(a, 2)), Parts(VecArg(a, 3)), time, speed, step);
        return [Vector(new((float)at[0], (float)at[1], (float)at[2])), Vector(new((float)rate[0], (float)rate[1], (float)rate[2]))];
    }

    /// <summary>A critically damped spring with a speed limit, stepped with the usual rational approximation of the exponential.</summary>
    private static (double[] Value, double[] Velocity) Damp(double[] current, double[] target, double[] velocity, double time, double speed, double step)
    {
        var omega = 2 / time; var x = omega * step; var decay = 1 / (1 + x + 0.48 * x * x + 0.235 * x * x * x);
        var change = current.Zip(target, (c, t) => c - t).ToArray();
        var length = Math.Sqrt(change.Sum(c => c * c)); var limit = speed * time;
        if (length > limit) change = change.Select(c => c / length * limit).ToArray();
        var goal = current.Zip(change, (c, d) => c - d).ToArray();
        var value = new double[current.Length]; var next = new double[current.Length];
        for (var i = 0; i < current.Length; i++)
        {
            var temp = (velocity[i] + omega * change[i]) * step;
            next[i] = (velocity[i] - omega * temp) * decay;
            value[i] = goal[i] + (change[i] + temp) * decay;
        }
        // Never overshoot the original target.
        if (target.Select((t, i) => (t - current[i]) * (value[i] - t)).Sum() > 0) { next = target.Select((t, i) => (value[i] - t) * 0).ToArray(); value = (double[])target.Clone(); }
        return (value, next);
    }

    private static double Ease(double t, string style, string direction)
    {
        static double Bounce(double x) => x < 1 / 2.75 ? 7.5625 * x * x : x < 2 / 2.75 ? 7.5625 * (x -= 1.5 / 2.75) * x + 0.75 : x < 2.5 / 2.75 ? 7.5625 * (x -= 2.25 / 2.75) * x + 0.9375 : 7.5625 * (x -= 2.625 / 2.75) * x + 0.984375;
        double In(double x) => style switch
        {
            "Linear" => x, "Quad" => x * x, "Cubic" => x * x * x, "Quart" => Math.Pow(x, 4), "Quint" => Math.Pow(x, 5), "Sine" => 1 - Math.Cos(x * Math.PI / 2),
            "Exponential" => x == 0 ? 0 : Math.Pow(2, 10 * (x - 1)), "Circular" => 1 - Math.Sqrt(1 - x * x), "Back" => x * x * (2.70158 * x - 1.70158), "Bounce" => 1 - Bounce(1 - x),
            "Elastic" => x is 0 or 1 ? x : -Math.Pow(2, 10 * (x - 1)) * Math.Sin((x - 1.075) * (2 * Math.PI) / 0.3),
            _ => throw Unmodeled("the easing style " + style),
        };
        return direction switch { "In" => In(t), "Out" => 1 - In(1 - t), _ => t < 0.5 ? In(t * 2) / 2 : 1 - In(2 - t * 2) / 2 };
    }
}
