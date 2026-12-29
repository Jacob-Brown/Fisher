using Fable.Luau;

namespace Fable.Engines;

public sealed record EngineOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(3);
    public long MaxMemory { get; init; } = 3L << 30;
    public long MaxSteps { get; init; } = 200_000_000_000;
    public Action<string>? Log { get; init; }
    public CancellationToken Cancellation { get; init; }
    /// <summary>Recover the loader's own key-deriving program instead of the user's script; shows which engine probes a build uses.</summary>
    public bool InspectBootstrap { get; init; }
    /// <summary>Also return the engine's intermediate listing.</summary>
    public bool Listing { get; init; }
}

/// <param name="Source">Recovered Luau, without a header.</param>
/// <param name="Warnings">Places the engine could not recover with certainty.</param>
public sealed record EngineResult(string Source, IReadOnlyList<string> Warnings, int Functions, int Instructions, string? Listing = null);

/// <summary>One obfuscator's deobfuscator. Engines never execute their input outside the host-free evaluator.</summary>
public interface IDeobfuscationEngine
{
    /// <summary>Name shown to users.</summary>
    string Name { get; }
    /// <summary>A cheap structural check for whether this engine should try the script.</summary>
    bool Recognizes(string source);
    EngineResult Run(string source, WorkBudget budget, EngineOptions options);
}

public sealed class UnrecognizedScriptException() : AnalysisException("UNRECOGNIZED", "This script does not look like the output of a supported obfuscator.");

/// <summary>Picks an engine for a script and runs it with bounded time, memory and stack.</summary>
public sealed class EngineRunner(params IDeobfuscationEngine[] engines)
{
    private const int StackBytes = 1 << 29;
    /// <summary>The only comment a recovered script coentains.</summary>
    public const string Header = "-- Deobfuscated by Fischer Deobfuscator  https://discord.gg/RHnxt66aUh";

    public sealed record Outcome(string Engine, string Text, EngineResult Result, TimeSpan Elapsed);

    public Outcome Run(string source, EngineOptions options)
    {
        var engine = engines.FirstOrDefault(e => e.Recognizes(source)) ?? throw new UnrecognizedScriptException();
        var budget = new WorkBudget(options.MaxSteps, options.Timeout, options.Cancellation, options.MaxMemory);
        EngineResult? result = null; Exception? failure = null;
        // Interpreters nest deeply; the analysis needs far more stack than a pool thread has.
        var thread = new Thread(() => { try { result = engine.Run(source, budget, options); } catch (Exception error) { failure = error; } }, StackBytes) { IsBackground = true, Name = engine.Name };
        thread.Start(); thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return new(engine.Name, Header + "\n\n" + result!.Source.TrimEnd() + "\n", result, budget.Elapsed);
    }
}
