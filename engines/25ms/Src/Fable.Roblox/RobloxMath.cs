namespace Fable.Roblox;

// Single-precision vector and CFrame arithmetic. Operation order is checked against
// recorded engine results in Tests/TestData/Oracle/cframe-vectors.txt.gz.

/// <summary>A Vector3 as the engine holds it: three single-precision components.</summary>
public readonly record struct Vec3(float X, float Y, float Z)
{
    public static readonly Vec3 Zero = new(0, 0, 0);
    public static readonly Vec3 One = new(1, 1, 1);
    public static readonly Vec3 UnitX = new(1, 0, 0);
    public static readonly Vec3 UnitY = new(0, 1, 0);
    public static readonly Vec3 UnitZ = new(0, 0, 1);

    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(Vec3 a, Vec3 b) => new(a.X * b.X, a.Y * b.Y, a.Z * b.Z);
    public static Vec3 operator /(Vec3 a, Vec3 b) => new(a.X / b.X, a.Y / b.Y, a.Z / b.Z);
    public static Vec3 operator *(Vec3 a, float s) => new(a.X * s, a.Y * s, a.Z * s);
    public static Vec3 operator /(Vec3 a, float s) => new(a.X / s, a.Y / s, a.Z / s);
    public static Vec3 operator -(Vec3 a) => new(-a.X, -a.Y, -a.Z);

    public float Dot(Vec3 b) => X * b.X + Y * b.Y + Z * b.Z;

    public Vec3 Cross(Vec3 b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);

    public float SquaredMagnitude => X * X + Y * Y + Z * Z;

    public float Magnitude => MathF.Sqrt(SquaredMagnitude);

    /// <summary>Multiplied by the reciprocal of the length rather than divided by it; the two round differently.</summary>
    public Vec3 Unit => this * (1f / Magnitude);

    public Vec3 Lerp(Vec3 goal, float alpha) => this + (goal - this) * alpha;

    public Vec3 Map(Func<float, float> f) => new(f(X), f(Y), f(Z));

    public Vec3 Max(Vec3 b) => new(MathF.Max(X, b.X), MathF.Max(Y, b.Y), MathF.Max(Z, b.Z));

    public Vec3 Min(Vec3 b) => new(MathF.Min(X, b.X), MathF.Min(Y, b.Y), MathF.Min(Z, b.Z));

    /// <summary>The angle between two vectors, signed by an optional axis. A float, widened only when returned.</summary>
    public float Angle(Vec3 b, Vec3? axis = null)
    {
        var cross = Cross(b);
        var radians = MathF.Atan2(cross.Magnitude, Dot(b));
        return axis is { } around && cross.Dot(around) < 0 ? -radians : radians;
    }

    public bool FuzzyEq(Vec3 b, double epsilon = 1e-5) =>
        RobloxMath.FuzzyEq(X, b.X, epsilon) && RobloxMath.FuzzyEq(Y, b.Y, epsilon) && RobloxMath.FuzzyEq(Z, b.Z, epsilon);
}

public static class RobloxMath
{
    public static bool FuzzyEq(float a, float b, double epsilon) => a == b || Math.Abs(a - b) <= (Math.Abs(a) + 1) * epsilon;

    /// <summary>
    /// A four-component dot product. The products are summed in pairs, (x·x' + y·y') + (z·z' + w·w'), which is
    /// what a four-lane horizontal add does and not what the three-component dot product does.
    /// </summary>
    public static float Dot((float X, float Y, float Z, float W) a, (float X, float Y, float Z, float W) b) =>
        (a.X * b.X + a.Y * b.Y) + (a.Z * b.Z + a.W * b.W);

    /// <summary>A UDim between two others: the scale interpolated as a float, the offset to the nearest whole pixel.</summary>
    public static (float Scale, int Offset) LerpDim(float scale, int offset, float goalScale, int goalOffset, float alpha) =>
        (scale + (goalScale - scale) * alpha, (int)MathF.Round(offset + (goalOffset - offset) * alpha, MidpointRounding.AwayFromZero));

    /// <summary>Luau's <c>vector.angle</c>, which unlike <c>Vector3:Angle</c> works in double precision.</summary>
    public static double LibraryAngle(Vec3 a, Vec3 b, Vec3? axis)
    {
        var cross = a.Cross(b);
        var radians = Math.Atan2(Math.Sqrt(cross.SquaredMagnitude), a.Dot(b));
        return axis is { } around && cross.Dot(around) < 0 ? -radians : radians;
    }

    public static (float X, float Y, float Z, float W) Normalize((float X, float Y, float Z, float W) q)
    {
        var scale = 1f / MathF.Sqrt(Dot(q, q));
        return (q.X * scale, q.Y * scale, q.Z * scale, q.W * scale);
    }
}

/// <summary>A CFrame as the engine holds it: a position and a row-major 3x3 rotation, all single precision.</summary>
public readonly record struct CFrameValue(
    Vec3 P,
    float R00, float R01, float R02,
    float R10, float R11, float R12,
    float R20, float R21, float R22)
{
    public static readonly CFrameValue Identity = new(Vec3.Zero, 1, 0, 0, 0, 1, 0, 0, 0, 1);

    public float[] Components => [P.X, P.Y, P.Z, R00, R01, R02, R10, R11, R12, R20, R21, R22];

    public static CFrameValue FromComponents(IReadOnlyList<float> c) =>
        new(new Vec3(c[0], c[1], c[2]), c[3], c[4], c[5], c[6], c[7], c[8], c[9], c[10], c[11]);

    public CFrameValue WithPosition(Vec3 position) => this with { P = position };

    public CFrameValue Rotation => this with { P = Vec3.Zero };

    public Vec3 XVector => new(R00, R10, R20);

    public Vec3 YVector => new(R01, R11, R21);

    public Vec3 ZVector => new(R02, R12, R22);

    public Vec3 LookVector => new(-R02, -R12, -R22);

    public static CFrameValue FromColumns(Vec3 position, Vec3 x, Vec3 y, Vec3 z) =>
        new(position, x.X, y.X, z.X, x.Y, y.Y, z.Y, x.Z, y.Z, z.Z);

    /// <summary>Rotates a vector: one row of the matrix against it at a time.</summary>
    public Vec3 Rotate(Vec3 v) => new(
        R00 * v.X + R01 * v.Y + R02 * v.Z,
        R10 * v.X + R11 * v.Y + R12 * v.Z,
        R20 * v.X + R21 * v.Y + R22 * v.Z);

    /// <summary>Rotates by the transpose, which for a rotation is its inverse.</summary>
    public Vec3 RotateInverse(Vec3 v) => new(
        R00 * v.X + R10 * v.Y + R20 * v.Z,
        R01 * v.X + R11 * v.Y + R21 * v.Z,
        R02 * v.X + R12 * v.Y + R22 * v.Z);

    public Vec3 PointToWorld(Vec3 v) => Rotate(v) + P;

    public Vec3 PointToObject(Vec3 v) => RotateInverse(v - P);

    public static CFrameValue operator *(CFrameValue a, CFrameValue b) => new(
        a.PointToWorld(b.P),
        a.R00 * b.R00 + a.R01 * b.R10 + a.R02 * b.R20,
        a.R00 * b.R01 + a.R01 * b.R11 + a.R02 * b.R21,
        a.R00 * b.R02 + a.R01 * b.R12 + a.R02 * b.R22,
        a.R10 * b.R00 + a.R11 * b.R10 + a.R12 * b.R20,
        a.R10 * b.R01 + a.R11 * b.R11 + a.R12 * b.R21,
        a.R10 * b.R02 + a.R11 * b.R12 + a.R12 * b.R22,
        a.R20 * b.R00 + a.R21 * b.R10 + a.R22 * b.R20,
        a.R20 * b.R01 + a.R21 * b.R11 + a.R22 * b.R21,
        a.R20 * b.R02 + a.R21 * b.R12 + a.R22 * b.R22);

    public CFrameValue Inverse()
    {
        // Subtracted from zero rather than negated: a client's CFrame.new():Inverse() and every pure rotation's
        // inverse have a +0 position, where negating the rotated zero gives -0 (probe_2lua_fp_math.luau).
        var transposed = new CFrameValue(Vec3.Zero, R00, R10, R20, R01, R11, R21, R02, R12, R22);
        return transposed with { P = Vec3.Zero - RotateInverse(P) };
    }

    public CFrameValue ToObjectSpace(CFrameValue other) => Inverse() * other;

    private static CFrameValue AboutAxis(char axis, float angle)
    {
        var (s, c) = (MathF.Sin(angle), MathF.Cos(angle));
        return axis switch
        {
            'X' => new CFrameValue(Vec3.Zero, 1, 0, 0, 0, c, -s, 0, s, c),
            'Y' => new CFrameValue(Vec3.Zero, c, 0, s, 0, 1, 0, -s, 0, c),
            _ => new CFrameValue(Vec3.Zero, c, -s, 0, s, c, 0, 0, 0, 1),
        };
    }

    /// <summary>
    /// The product of the three axis rotations in the order the name spells, associated from the left:
    /// "XYZ" is (X * Y) * Z. Associated from the right it is one unit off in half the cases.
    /// </summary>
    public static CFrameValue FromEulerAngles(float rx, float ry, float rz, string order)
    {
        float Angle(char axis) => axis switch { 'X' => rx, 'Y' => ry, _ => rz };
        return AboutAxis(order[0], Angle(order[0])) * AboutAxis(order[1], Angle(order[1])) * AboutAxis(order[2], Angle(order[2]));
    }

    /// <summary>The axis is normalised first, so any length gives the same rotation.</summary>
    public static CFrameValue FromAxisAngle(Vec3 axis, float angle)
    {
        axis = axis.Unit;
        var (sin, cos) = (MathF.Sin(angle), MathF.Cos(angle));
        var oneMinusCos = 1f - cos;
        float x2 = axis.X * axis.X, y2 = axis.Y * axis.Y, z2 = axis.Z * axis.Z;
        float xym = axis.X * axis.Y * oneMinusCos, xzm = axis.X * axis.Z * oneMinusCos, yzm = axis.Y * axis.Z * oneMinusCos;
        float xSin = axis.X * sin, ySin = axis.Y * sin, zSin = axis.Z * sin;
        return new CFrameValue(Vec3.Zero,
            x2 * oneMinusCos + cos, xym - zSin, xzm + ySin,
            xym + zSin, y2 * oneMinusCos + cos, yzm - xSin,
            xzm - ySin, yzm + xSin, z2 * oneMinusCos + cos);
    }

    /// <summary>The rotation of a quaternion, which is normalised first.</summary>
    public static CFrameValue FromQuaternion(Vec3 position, (float X, float Y, float Z, float W) q)
    {
        var (x, y, z, w) = RobloxMath.Normalize(q);
        float xx = 2f * x * x, xy = 2f * x * y, xz = 2f * x * z, xw = 2f * x * w;
        float yy = 2f * y * y, yz = 2f * y * z, yw = 2f * y * w;
        float zz = 2f * z * z, zw = 2f * z * w;
        return new CFrameValue(position,
            1f - (yy + zz), xy - zw, xz + yw,
            xy + zw, 1f - (xx + zz), yz - xw,
            xz - yw, yz + xw, 1f - (xx + yy));
    }

    /// <summary>The quaternion of the rotation, by the largest of the trace and the diagonal.</summary>
    public (float X, float Y, float Z, float W) ToQuaternion()
    {
        var trace = R00 + R11 + R22;
        if (trace > 0)
        {
            var s = MathF.Sqrt(trace + 1f);
            var w = s * 0.5f;
            s = 0.5f / s;
            return ((R21 - R12) * s, (R02 - R20) * s, (R10 - R01) * s, w);
        }

        if (R00 > R11 && R00 > R22)
        {
            var s = MathF.Sqrt(1f + R00 - R11 - R22);
            var x = s * 0.5f;
            s = 0.5f / s;
            return (x, (R01 + R10) * s, (R02 + R20) * s, (R21 - R12) * s);
        }

        if (R11 > R22)
        {
            var s = MathF.Sqrt(1f + R11 - R00 - R22);
            var y = s * 0.5f;
            s = 0.5f / s;
            return ((R01 + R10) * s, y, (R12 + R21) * s, (R02 - R20) * s);
        }
        else
        {
            var s = MathF.Sqrt(1f + R22 - R00 - R11);
            var z = s * 0.5f;
            s = 0.5f / s;
            return ((R02 + R20) * s, (R12 + R21) * s, z, (R10 - R01) * s);
        }
    }

    /// <summary>
    /// <c>CFrame.lookAt</c> and <c>CFrame.lookAlong</c>: the frame at a point facing along a direction. The up
    /// vector is normalised before the cross product; left as given, a custom up is one unit off almost always.
    /// </summary>
    public static CFrameValue LookAlong(Vec3 at, Vec3 direction, Vec3 up)
    {
        var look = direction.Unit;
        var across = look.Cross(up.Unit);
        if (across.SquaredMagnitude == 0f)
        {
            // Looking straight along the up vector leaves no sideways direction; the engine takes the X axis.
            across = look.Cross(Vec3.UnitX);
        }

        var right = across.Unit;
        var above = right.Cross(look);
        return FromColumns(at, right, above, -look);
    }

    /// <summary>The two-vector <c>CFrame.new(position, lookAt)</c>: the older construction, which rounds differently.</summary>
    public static CFrameValue LegacyLookAt(Vec3 position, Vec3 target)
    {
        var up = Vec3.UnitY;
        var look = (target - position).Unit;
        if (MathF.Abs(look.Dot(up)) > 0.99f)
        {
            up = Vec3.UnitX;
        }

        up = (up - look * look.Dot(up)).Unit;
        var z = -look;
        var x = (-z.Cross(up)).Unit;
        var y = z.Cross(x);
        return FromColumns(position, x, y, z);
    }

    /// <summary>Columns as given, unnormalised; a missing third column is the unit cross product of the first two.</summary>
    public static CFrameValue FromMatrix(Vec3 position, Vec3 x, Vec3 y, Vec3? z) =>
        FromColumns(position, x, y, z ?? x.Cross(y).Unit);

    /// <summary>
    /// The quaternion (a × b, |a||b| + a · b) with the length product taken as one square root, normalised,
    /// and then normalised again by the quaternion constructor. One normalisation matches three cases in four.
    /// </summary>
    public static CFrameValue FromRotationBetweenVectors(Vec3 from, Vec3 to)
    {
        var cross = from.Cross(to);
        var w = MathF.Sqrt(from.SquaredMagnitude * to.SquaredMagnitude) + from.Dot(to);
        if (w == 0f && cross.SquaredMagnitude == 0f)
        {
            // Opposite vectors: a half turn about an axis across them, the one the X axis gives or else the Y.
            cross = from.Cross(Vec3.UnitX);
            if (cross.SquaredMagnitude == 0f)
            {
                cross = from.Cross(Vec3.UnitY);
            }
        }

        return FromQuaternion(Vec3.Zero, RobloxMath.Normalize((cross.X, cross.Y, cross.Z, w)));
    }

    /// <summary>Gram-Schmidt over the columns, each normalised by its reciprocal length; the third is not a cross product.</summary>
    public CFrameValue Orthonormalize()
    {
        var x = XVector.Unit;
        var y = YVector;
        y = (y - x * x.Dot(y)).Unit;
        var z = ZVector;
        var (alongY, alongX) = (y.Dot(z), x.Dot(z));
        z = new Vec3(z.X - (alongX * x.X + alongY * y.X), z.Y - (alongX * x.Y + alongY * y.Y), z.Z - (alongX * x.Z + alongY * y.Z)).Unit;
        return FromColumns(P, x, y, z);
    }

    /// <summary>
    /// The angles (always as x, y, z) whose rotations multiply to this one in the given order. Each order
    /// reads one sine off a matrix entry and two tangents off the entries around it.
    /// </summary>
    public (float X, float Y, float Z) ToEulerAngles(string order)
    {
        const float half = MathF.PI / 2;
        switch (order)
        {
            case "XYZ":
                if (R02 >= 1f) return (MathF.Atan2(R10, R11), half, 0);
                if (R02 <= -1f) return (-MathF.Atan2(R10, R11), -half, 0);
                return (MathF.Atan2(-R12, R22), MathF.Asin(R02), MathF.Atan2(-R01, R00));
            case "XZY":
                if (R01 >= 1f) return (MathF.Atan2(-R20, R22), 0, -half);
                if (R01 <= -1f) return (MathF.Atan2(R20, R22), 0, half);
                return (MathF.Atan2(R21, R11), MathF.Atan2(R02, R00), MathF.Asin(-R01));
            case "YXZ":
                if (R12 >= 1f) return (-half, MathF.Atan2(-R01, R00), 0);
                if (R12 <= -1f) return (half, MathF.Atan2(R01, R00), 0);
                return (MathF.Asin(-R12), MathF.Atan2(R02, R22), MathF.Atan2(R10, R11));
            case "YZX":
                if (R10 >= 1f) return (0, MathF.Atan2(R02, R22), half);
                if (R10 <= -1f) return (0, MathF.Atan2(-R02, R22), -half);
                return (MathF.Atan2(-R12, R11), MathF.Atan2(-R20, R00), MathF.Asin(R10));
            case "ZXY":
                if (R21 >= 1f) return (half, 0, MathF.Atan2(R02, R00));
                if (R21 <= -1f) return (-half, 0, MathF.Atan2(-R02, R00));
                return (MathF.Asin(R21), MathF.Atan2(-R20, R22), MathF.Atan2(-R01, R11));
            default:
                if (R20 >= 1f) return (0, -half, MathF.Atan2(-R01, R11));
                if (R20 <= -1f) return (0, half, MathF.Atan2(-R01, R11));
                return (MathF.Atan2(R21, R22), MathF.Asin(-R20), MathF.Atan2(R10, R00));
        }
    }

    public (Vec3 Axis, float Angle) ToAxisAngle()
    {
        var trace = R00 + R11 + R22;
        var angle = MathF.Acos(Math.Clamp(0.5f * (trace - 1f), -1f, 1f));
        var axis = new Vec3(R21 - R12, R02 - R20, R10 - R01);
        return (axis.SquaredMagnitude == 0f ? Vec3.UnitX : axis.Unit, angle);
    }

    /// <summary>
    /// A spherical interpolation of the two rotations as quaternions, with the positions interpolated linearly.
    /// The sine of the angle between them is taken as sqrt(1 - d²) rather than computed from the angle, and
    /// each weight is multiplied by its reciprocal; both show in the last bit.
    /// </summary>
    public CFrameValue Lerp(CFrameValue goal, float alpha)
    {
        // The ends are returned as they are, not recomputed through a quaternion.
        if (alpha == 0f)
        {
            return this;
        }

        if (alpha == 1f)
        {
            return goal;
        }

        var from = ToQuaternion();
        var to = goal.ToQuaternion();
        var cosine = RobloxMath.Dot(from, to);
        if (cosine < 0)
        {
            to = (-to.X, -to.Y, -to.Z, -to.W);
            cosine = -cosine;
        }

        // Above this cosine (about 0.0195 rad between the quaternions) the engine interpolates linearly and
        // normalises by the reciprocal length; the constant and the strict comparison are Studio's
        // (RobloxStudioBeta 0x143192f16: comiss against 0.99981f at 0x14908bdc8, probe_cframe_lerp.luau).
        cosine = MathF.Min(1f, cosine);
        if (cosine > 0.99981f)
        {
            var rest = 1f - alpha;
            var linear = (from.X * rest + to.X * alpha, from.Y * rest + to.Y * alpha, from.Z * rest + to.Z * alpha, from.W * rest + to.W * alpha);
            return FromQuaternion(P.Lerp(goal.P, alpha), RobloxMath.Normalize(linear));
        }

        float keep, take;
        var sine = MathF.Sqrt(1f - cosine * cosine);
        if (sine == 0f || float.IsNaN(sine))
        {
            (keep, take) = (1f - alpha, alpha);
        }
        else
        {
            var angle = MathF.Acos(cosine);
            var reciprocal = 1f / sine;
            keep = MathF.Sin((1f - alpha) * angle) * reciprocal;
            take = MathF.Sin(alpha * angle) * reciprocal;
        }

        var blended = (from.X * keep + to.X * take, from.Y * keep + to.Y * take, from.Z * keep + to.Z * take, from.W * keep + to.W * take);
        return FromQuaternion(P.Lerp(goal.P, alpha), blended);
    }

    /// <summary>
    /// The angle between two rotations, in double precision throughout: the trace of the relative rotation
    /// summed column by column, and the angle taken as an arctangent rather than an arccosine.
    /// </summary>
    public double AngleBetween(CFrameValue other)
    {
        static double Column(float a0, float a1, float a2, float b0, float b1, float b2) => (double)a0 * b0 + (double)a1 * b1 + (double)a2 * b2;
        var trace = Column(R00, R10, R20, other.R00, other.R10, other.R20)
                    + Column(R01, R11, R21, other.R01, other.R11, other.R21)
                    + Column(R02, R12, R22, other.R02, other.R12, other.R22);
        var cosine = Math.Clamp((trace - 1) * 0.5, -1, 1);
        return Math.Atan2(Math.Sqrt(1 - cosine * cosine), cosine);
    }

    public bool FuzzyEq(CFrameValue other, double epsilon = 1e-5)
    {
        var a = Components;
        var b = other.Components;
        for (var i = 0; i < 12; i++)
        {
            if (!RobloxMath.FuzzyEq(a[i], b[i], epsilon))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>A Vector2 as the engine holds it: two single-precision components.</summary>
public readonly record struct Vec2(float X, float Y)
{
    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.X + b.X, a.Y + b.Y);
    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.X - b.X, a.Y - b.Y);
    public static Vec2 operator *(Vec2 a, float s) => new(a.X * s, a.Y * s);

    /// <summary>A Vector2 is divided by a number by multiplying with its reciprocal, where a Vector3 divides.</summary>
    public static Vec2 operator /(Vec2 a, float s) => a * (1f / s);

    public float Dot(Vec2 b) => X * b.X + Y * b.Y;

    /// <summary>The z component of the three-dimensional cross product: a number, not a vector.</summary>
    public float Cross(Vec2 b) => X * b.Y - Y * b.X;

    public float Magnitude => MathF.Sqrt(X * X + Y * Y);

    public Vec2 Unit => this * (1f / Magnitude);

    public Vec2 Lerp(Vec2 goal, float alpha) => this + (goal - this) * alpha;

    public Vec2 Map(Func<float, float> f) => new(f(X), f(Y));

    public Vec2 Max(Vec2 b) => new(MathF.Max(X, b.X), MathF.Max(Y, b.Y));

    public Vec2 Min(Vec2 b) => new(MathF.Min(X, b.X), MathF.Min(Y, b.Y));

    /// <summary>The angle to another vector: signed by the turn direction when asked, otherwise its magnitude.</summary>
    public float Angle(Vec2 b, bool signed = false)
    {
        var radians = MathF.Atan2(Cross(b), Dot(b));
        return signed ? radians : MathF.Abs(radians);
    }

    public bool FuzzyEq(Vec2 b, double epsilon = 1e-5) => RobloxMath.FuzzyEq(X, b.X, epsilon) && RobloxMath.FuzzyEq(Y, b.Y, epsilon);
}
