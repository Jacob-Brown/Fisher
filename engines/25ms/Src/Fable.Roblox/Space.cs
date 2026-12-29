namespace Fable.Roblox;

/// <summary>An oriented box, the collision shape of every block part.</summary>
public readonly record struct Box(CFrameValue Frame, Vec3 Half);

public readonly record struct Hit(double Distance, Vec3 Position, Vec3 Normal);

/// <summary>Exact translation sweeps of convex shapes against oriented boxes.</summary>
public static class Space
{
    /// <summary>A ray against a box grown by <paramref name="radius"/> only at contact distance zero; null when it misses or starts inside.</summary>
    public static Hit? Ray(Vec3 origin, Vec3 direction, Box box)
    {
        var o = box.Frame.PointToObject(origin); var d = box.Frame.RotateInverse(direction);
        double enter = double.NegativeInfinity, leave = double.PositiveInfinity; var axis = 0; var sign = 1f;
        for (var i = 0; i < 3; i++)
        {
            double p = At(o, i), v = At(d, i), h = At(box.Half, i);
            if (v == 0) { if (Math.Abs(p) > h) return null; continue; }
            double a = (-h - p) / v, b = (h - p) / v; var side = -1f;
            if (a > b) { (a, b) = (b, a); side = 1f; }
            if (a > enter) { enter = a; axis = i; sign = side; }
            leave = Math.Min(leave, b);
        }
        if (enter > leave || enter < 0 || enter > 1) return null;
        var normal = axis switch { 0 => box.Frame.XVector, 1 => box.Frame.YVector, _ => box.Frame.ZVector } * sign;
        return new(enter * direction.Magnitude, origin + direction * (float)enter, normal);
    }

    /// <summary>A ray against a ball; null when it misses or starts inside.</summary>
    public static Hit? Ray(Vec3 origin, Vec3 direction, Vec3 centre, double radius)
    {
        var from = origin - centre; double length = direction.Magnitude;
        if (length == 0) return null;
        double b = from.Dot(direction) / length, c = from.SquaredMagnitude - radius * radius, d = b * b - c;
        if (c < 0 || d < 0 || -b - Math.Sqrt(d) is var distance && (distance < 0 || distance > length)) return null;
        var at = origin + direction * (float)(distance / length);
        return new(distance, at, (at - centre).Unit);
    }

    /// <summary>Box against box: the separating axes give the first time of contact directly.</summary>
    public static Hit? Block(Box moving, Vec3 direction, Box target)
    {
        double enter = double.NegativeInfinity, leave = double.PositiveInfinity; var normal = Vec3.Zero;
        foreach (var axis in Axes(moving, target))
        {
            double gap = axis.Dot(target.Frame.P - moving.Frame.P), reach = Extent(moving, axis) + Extent(target, axis), speed = axis.Dot(direction);
            if (Math.Abs(speed) < 1e-9) { if (Math.Abs(gap) >= reach) return null; continue; }
            double a = (gap - reach) / speed, b = (gap + reach) / speed; var side = -1f;
            if (a > b) { (a, b) = (b, a); side = 1f; }
            if (a > enter) { enter = a; normal = axis * side; }
            leave = Math.Min(leave, b);
        }
        if (enter >= leave || enter < 0 || enter > 1) return null;
        return new(enter * direction.Magnitude, moving.Frame.P + direction * (float)enter, normal);
    }

    /// <summary>Sphere against box, by advancing the centre by its remaining clearance until they touch.</summary>
    public static Hit? Sphere(Vec3 centre, double radius, Vec3 direction, Box box)
    {
        double length = direction.Magnitude, travelled = 0;
        if (length == 0 || Clearance(centre, box, out _) <= radius) return null;
        var unit = direction * (float)(1 / length);
        for (var i = 0; i < 256; i++)
        {
            var at = centre + unit * (float)travelled;
            var gap = Clearance(at, box, out var nearest) - radius;
            if (gap < 1e-5) return new(travelled, nearest, (at - nearest).Unit);
            travelled += gap;
            if (travelled > length) return null;
        }
        return null;
    }

    public static bool Overlaps(Box a, Box b) => Axes(a, b).All(axis => Math.Abs(axis.Dot(b.Frame.P - a.Frame.P)) < Extent(a, axis) + Extent(b, axis));
    public static bool Overlaps(Vec3 centre, double radius, Box box) => Clearance(centre, box, out _) < radius;

    private static double Clearance(Vec3 point, Box box, out Vec3 nearest)
    {
        var local = box.Frame.PointToObject(point);
        nearest = box.Frame.PointToWorld(local.Max(-box.Half).Min(box.Half));
        return (point - nearest).Magnitude;
    }

    private static float At(Vec3 v, int i) => i switch { 0 => v.X, 1 => v.Y, _ => v.Z };
    private static double Extent(Box box, Vec3 axis) => box.Half.X * Math.Abs(axis.Dot(box.Frame.XVector)) + box.Half.Y * Math.Abs(axis.Dot(box.Frame.YVector)) + box.Half.Z * Math.Abs(axis.Dot(box.Frame.ZVector));

    private static IEnumerable<Vec3> Axes(Box a, Box b)
    {
        Vec3[] x = [a.Frame.XVector, a.Frame.YVector, a.Frame.ZVector], y = [b.Frame.XVector, b.Frame.YVector, b.Frame.ZVector];
        foreach (var axis in x) yield return axis;
        foreach (var axis in y) yield return axis;
        foreach (var p in x) foreach (var q in y) if (p.Cross(q) is var cross && cross.Magnitude > 1e-4f) yield return cross.Unit;
    }
}
