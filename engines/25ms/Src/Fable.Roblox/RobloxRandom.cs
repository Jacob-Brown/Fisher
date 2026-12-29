namespace Fable.Roblox;

/// <summary>
/// A native re-implementation of Roblox's <c>Random</c> datatype (<c>Random.new(seed)</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Transcribed from the engine.</b> Recovered from <c>RobloxStudioBeta.exe</c> (method in
/// <c>Docs/RobloxEngineReversing.md</c>): the Random datatype's member table binds <c>NextNumber</c> to the
/// wrapper at <c>0x14381bc00</c>, whose worker is <c>0x1476ae590</c>. The generator is <b>PCG32 XSH-RR</b> with
/// the standard multiplier <c>0x5851f42d4c957f2d</c> and a <i>non-standard</i> increment of <c>0x69</c>:
/// <code>
/// xorshifted = (state >> 45) ^ (state >> 27)     // low 32 bits
/// rot        = state >> 59
/// output     = rotr32(xorshifted, rot)
/// state      = state * 0x5851f42d4c957f2d + 0x69
/// </code>
/// <c>NextNumber()</c> advances <b>twice</b> and packs the draws as <c>(second &lt;&lt; 32) | first</c>, then
/// converts that 64-bit value to a double and divides by 2^64. Seeding is the canonical
/// <c>pcg32_srandom_r</c>: state 0, step, add the seed, step.
/// </para>
/// <para>
/// Checked against recorded client answers: <c>Random.new(1623212963):NextNumber()</c> gives
/// 0.57494707007992729 and then 0.64273023893968095, both reproduced bit-exactly. The previous implementation
/// guessed xoshiro128**, which matched the documented contract but none of the actual numbers.
/// </para>
/// <para>
/// Re-read from <c>RobloxStudioBeta.exe</c> (Bloxstrap version-93202a13414c4131) while chasing a build whose
/// anti-tamper hashes these draws. The Lua bindings are <c>0x143882560</c> (<c>new</c>), <c>0x143882630</c>
/// (<c>NextNumber</c>), <c>0x143882710</c> (<c>NextInteger</c>), <c>0x143882820</c> (<c>Clone</c>) and
/// <c>0x143882890</c> (<c>Shuffle</c>); <c>Clone</c> allocates eight bytes and copies the state word, nothing
/// more. The seed is not reduced modulo 2^32: <c>0x1438a54d0</c> truncates it toward zero to a full 64-bit
/// integer, and clamps to 0 (with a warning) only outside +-(2^53-1). That still explains the recorded client
/// probes - <c>Random.new(2^53)</c> reproduces <c>Random.new(0)</c> because it is out of range, not because
/// 2^53 is a multiple of 2^32 - while giving different sequences for a negative seed and for one above 2^32.
/// </para>
/// </remarks>
public sealed class RobloxRandom
{
    private const ulong Multiplier = 0x5851f42d4c957f2dUL;
    private const ulong Increment = 0x69UL;

    private ulong _state;

    /// <summary>Creates a generator seeded the way <c>Random.new(seed)</c> would be (seed defaults to 0 when omitted/nil).</summary>
    public RobloxRandom(double seed = 0)
    {
        // pcg32_srandom_r: start from zero, step, add the seed, step again.
        _state = 0;
        Step();
        _state = unchecked(_state + (ulong)TruncateSeed(seed));
        Step();
    }

    private RobloxRandom(ulong state) => _state = state;

    /// <summary>
    /// The seed the engine derives from the Lua argument (<c>0x1438a54d0</c>): outside +-(2^53-1) it logs
    /// "Seed '{}', passed to Random.new(), clamped to 0" and returns 0; inside, a bare <c>cvttsd2si</c>
    /// truncates toward zero to a full 64-bit integer. NaN passes both range comparisons and reaches the
    /// conversion, whose x64 result is the integer indefinite.
    /// </summary>
    private static long TruncateSeed(double seed)
    {
        if (double.IsNaN(seed))
        {
            return unchecked((long)0x8000000000000000UL);
        }

        return seed < -9007199254740991.0 || seed > 9007199254740991.0 ? 0 : (long)seed;
    }

    private static uint RotateRight(uint x, int k) => (x >> k) | (x << ((-k) & 31));

    /// <summary>The XSH-RR output of the current state, before it is advanced.</summary>
    private uint Output() => RotateRight((uint)((_state >> 45) ^ (_state >> 27)), (int)(_state >> 59));

    private void Step() => _state = unchecked(_state * Multiplier + Increment);

    /// <summary>One 32-bit draw: the output of the current state, then advance.</summary>
    private uint NextWord()
    {
        var result = Output();
        Step();
        return result;
    }

    /// <summary>
    /// The engine's 64-bit draw: two 32-bit outputs, the second forming the high half. Converted to a double
    /// the way the engine does (a signed 64-bit conversion, with the unsigned fixup for the top bit).
    /// </summary>
    private double NextUnitDouble()
    {
        var low = NextWord();
        var high = NextWord();
        var combined = ((ulong)high << 32) | low;
        return combined / 18446744073709551616.0; // 2^64
    }

    /// <summary>The engine's 64-bit draw: two 32-bit outputs, the second forming the high half.</summary>
    private ulong NextDoubleWord()
    {
        var low = NextWord();
        var high = NextWord();
        return ((ulong)high << 32) | low;
    }

    /// <summary>Random.new():NextNumber() - a double uniformly distributed over [0, 1).</summary>
    public double NextNumber() => NextUnitDouble();

    /// <summary>
    /// Random.new():NextNumber(min, max) - transcribed from <c>0x14775d3b0</c>. The engine orders the bounds,
    /// interpolates as <c>(1 - t)*lo + t*hi</c> and clamps the result back into the span; the algebraically
    /// equal <c>lo + (hi - lo)*t</c> rounds differently and the anti-tamper hashes the difference.
    /// </summary>
    public double NextNumber(double min, double max)
    {
        var swap = min > max;
        var lo = swap ? max : min;
        var hi = swap ? min : max;
        var t = NextUnitDouble();
        var value = (1.0 - t) * lo + t * hi;
        return lo > value ? lo : hi < value ? hi : value;
    }

    /// <summary>
    /// Random.new():NextInteger(min, max) - inclusive on both ends. Transcribed from <c>0x1476ae420</c>: the
    /// engine takes a <b>single</b> 32-bit draw and maps it with Lemire's multiply-shift,
    /// <c>((x * (range + 1)) >> 32) + min</c>, rather than scaling a double.
    /// </summary>
    public long NextInteger(long min, long max)
    {
        var lo = Math.Min(min, max);
        var hi = Math.Max(min, max);
        var range = (ulong)(hi - lo);
        if (range >= 0xFFFFFFFEUL)
        {
            // Wide spans take a 64-bit draw and the engine's own high-half multiply (0x14775d364), which sums
            // only three of the four partial products - the low*low carry is dropped, so this is not the exact
            // 128-bit high half and Math.BigMul would disagree. A span of the whole range returns the draw.
            var wide = NextDoubleWord();
            var span = range + 1UL;
            if (span == 0)
            {
                return unchecked((long)wide);
            }

            var drawLow = (ulong)(uint)wide;
            var drawHigh = wide >> 32;
            var spanLow = (ulong)(uint)span;
            var spanHigh = span >> 32;
            var accumulated = unchecked((drawLow * spanHigh >> 32) + (ulong)lo + (spanLow * drawHigh >> 32));
            return unchecked((long)(spanHigh * drawHigh + accumulated));
        }

        var x = NextWord();
        return lo + (long)((x * (range + 1UL)) >> 32);
    }

    /// <summary>
    /// A single float32 draw, as the engine's helper at <c>0x1476ae310</c> does it: one 32-bit output scaled by
    /// 2^-32 in double, then narrowed to float.
    /// </summary>
    private float NextFloat() => (float)(NextWord() * (1.0 / 4294967296.0));

    /// <summary>
    /// Random.new():NextUnitVector() - transcribed from <c>0x1470dc3d0</c>. The engine uses the trig method in
    /// float32 and consumes exactly <b>two</b> draws; the previous Marsaglia rejection sampling consumed four or
    /// more, which desynchronised every later draw even when each value looked plausible.
    /// </summary>
    public (double X, double Y, double Z) NextUnitVector()
    {
        var theta = NextFloat() * 6.2831854820251465f; // 2*pi, as the float32 constant the engine holds
        var z = NextFloat() * 2f - 1f;
        var r = MathF.Sqrt(1f - z * z);
        return (MathF.Cos(theta) * r, MathF.Sin(theta) * r, z);
    }

    /// <summary>Random.new():Clone() - an independent generator continuing from the same state.</summary>
    public RobloxRandom Clone() => new(_state);

    /// <summary>Random.new():Shuffle(t) - an in-place Fisher-Yates shuffle over a 1-based Lua array.</summary>
    public void Shuffle<T>(IList<T> array)
    {
        for (var i = array.Count - 1; i > 0; i--)
        {
            var j = (int)NextInteger(0, i);
            (array[i], array[j]) = (array[j], array[i]);
        }
    }
}
