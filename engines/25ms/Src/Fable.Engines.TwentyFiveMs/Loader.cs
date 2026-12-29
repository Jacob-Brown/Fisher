using Fable.Luau;
using Fable.Luau.Runtime;
using Fable.Luau.Syntax;

using Fable.Decompiler;

namespace Fable.Engines.TwentyFiveMs;

/// <summary>
/// Unwraps loader layers inside the host-free evaluator until the virtual machine starts the user's program, which is lifted and
/// never executed.
/// </summary>
public sealed class Loader(WorkBudget budget, Action<string>? log = null, bool inspectBootstrap = false)
{
    private const int MaxLayers = 16;

    private sealed class ProgramFound(GuestFunction program) : Exception { public GuestFunction Program { get; } = program; }

    private int _layers;

    public List<string> Diagnostics { get; } = [];
    public bool FoundVirtualMachine { get; private set; }

    public GuestFunction Recover(string source)
    {
        using var machine = new LuaMachine(budget);
        StandardLibrary.Install(machine);
        Fable.Roblox.RobloxHost.Install(machine);
        machine.Sandbox();
        machine.DynamicSourceCompiler = text =>
        {
            try { return [LuaValue.FromFunction(Load(machine, text.ToLatin1()))]; }
            catch (AnalysisException error) when (error.Code.StartsWith("SYNTAX", StringComparison.Ordinal) || error.Code.StartsWith("LEX", StringComparison.Ordinal)) { return [LuaValue.Nil, error.Message]; }
        };
        var lifters = new Dictionary<Dispatch, Lifter>();
        machine.RootCall = (callee, _) =>
        {
            if (callee.Object is not LuaClosure { Proto.Layer.Dispatch: Dispatch dispatch }) return;
            FoundVirtualMachine = true;
            // One lifter per interpreter: what it learns about storage in the first program holds for the next.
            if (!lifters.TryGetValue(dispatch, out var lifter))
            {
                var hashes = NativeHashes.Install(machine, (LuaClosure)callee.Object);
                log?.Invoke($"virtual machine starts, {hashes} hash functions replaced ({budget.Elapsed.TotalSeconds:0.0}s)");
                lifters[dispatch] = lifter = new Lifter(machine, dispatch) { InspectBootstrap = inspectBootstrap };
            }
            GuestFunction program;
            try { program = lifter.Lift(callee); }
            catch (BootstrapException) { log?.Invoke($"bootstrap program found, deriving its key ({budget.Elapsed.TotalSeconds:0.0}s)"); return; }
            Diagnostics.AddRange(lifter.Diagnostics.Distinct());
            log?.Invoke($"lifted {lifter.NodeCount} instructions ({budget.Elapsed.TotalSeconds:0.0}s)");
            throw new ProgramFound(program);
        };
        try { machine.Call(LuaValue.FromFunction(Load(machine, source)), []); }
        catch (ProgramFound found) { return found.Program; }
        catch (LuaRuntimeException error) when (error.Message.Contains("attempt to index nil") && machine.LastMissingGlobal is { } missing) { throw new AnalysisException("ENV_ROBLOX", $"The loader uses the engine global '{missing}', which the engine model does not have.", null, error); }
        catch (LuaRuntimeException error) { throw new AnalysisException("LOADER", "The loader stopped with an error: " + error.Message, null, error); }
        throw new AnalysisException("LOADER", FoundVirtualMachine ? "The virtual machine finished without starting a program." : "No 25ms virtual machine was found in this file.");
    }

    private LuaClosure Load(LuaMachine machine, string source)
    {
        if (++_layers > MaxLayers) throw new AnalysisException("LOADER_DEPTH", "Too many nested loader layers.");
        var chunk = Parser.Parse(source, budget: budget);
        var dispatch = Dispatch.Find(chunk);
        log?.Invoke($"layer {_layers}: {source.Length:N0} bytes{(dispatch is null ? "" : ", virtual machine")} ({budget.Elapsed.TotalSeconds:0.0}s)");
        return machine.Load(new SourceLayer(chunk, "=script") { Dispatch = dispatch });
    }
}
