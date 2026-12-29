using System.Diagnostics;

namespace Fable.Luau;

/// <summary>A classified analysis failure. <see cref="Code"/> is a stable diagnostic identifier.</summary>
public class AnalysisException(string code, string message, int? offset = null, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
    /// <summary>Byte offset in the analysed source layer, when the failure has a location.</summary>
    public int? Offset { get; } = offset;
}

/// <summary>One budget for the whole pipeline: evaluation steps, a wall-clock deadline, managed memory and cancellation.</summary>
public sealed class WorkBudget(long maxSteps, TimeSpan timeout, CancellationToken cancellation = default, long maxMemory = 3L << 30)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _nextCheck;

    public long Steps { get; private set; }
    public TimeSpan Elapsed => _clock.Elapsed;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Tick(long count = 1)
    {
        Steps += count;
        if (Steps >= _nextCheck) Check();
    }

    public void Allocate(long bytes)
    {
        if (bytes > 512L << 20) throw new AnalysisException("BUDGET_ALLOCATION", $"A single allocation of {bytes:N0} bytes was refused.");
        Tick(bytes >> 6);
    }

    public void Check()
    {
        _nextCheck = Steps + (1 << 16);
        cancellation.ThrowIfCancellationRequested();
        if (Steps > maxSteps) throw new AnalysisException("BUDGET_STEPS", $"Analysis exceeded the step budget of {maxSteps:N0} steps.");
        if (_clock.Elapsed > timeout) throw new AnalysisException("TIMEOUT", $"Analysis exceeded its {timeout.TotalSeconds:0.#}s deadline.");
        if (GC.GetTotalMemory(false) > maxMemory) throw new AnalysisException("BUDGET_MEMORY", $"Analysis exceeded its {maxMemory >> 20} MiB memory limit.");
    }
}
