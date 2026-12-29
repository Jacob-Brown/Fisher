using Fable.Decompiler;
using Fable.Luau;
using Fable.Luau.Syntax;

namespace Fable.Engines.TwentyFiveMs;

/// <summary>25ms: a compressed loader around a stack virtual machine whose key depends on engine probes.</summary>
public sealed class TwentyFiveMsEngine : IDeobfuscationEngine
{
    public string Name => "25ms";

    /// <summary>
    /// Either the loader (a table literal whose method is called at once and passes a long encoded string to <c>loadstring</c>), or
    /// the bare virtual machine it unpacks.
    /// </summary>
    public bool Recognizes(string source)
    {
        Chunk chunk;
        try { chunk = Parser.Parse(source); }
        catch (AnalysisException) { return false; }
        bool loads = false, blob = false, table = false;
        foreach (var node in SyntaxTraversal.Descendants(chunk.Main))
            switch (node)
            {
                case NameExpr { Symbol: null, Name: "loadstring" or "load" }: loads = true; break;
                case StringExpr { Value.Length: > 4096 }: blob = true; break;
                case MethodCallExpr call when Strip(call.Target) is TableExpr: table = true; break;
            }
        return loads && blob && table || Dispatch.Find(chunk) is not null;
        static Expr Strip(Expr e) => e is ParenExpr p ? Strip(p.Inner) : e;
    }

    public EngineResult Run(string source, WorkBudget budget, EngineOptions options)
    {
        var loader = new Loader(budget, options.Log, options.InspectBootstrap);
        var program = loader.Recover(source);
        var text = SourceWriter.Write(program);
        options.Log?.Invoke($"decompiled ({budget.Elapsed.TotalSeconds:0.0}s)");
        int functions = 0, steps = 0;
        void Count(GuestFunction f) { functions++; steps += f.Nodes.Count; foreach (var child in f.Children) Count(child); }
        Count(program);
        return new(text.Text, [.. loader.Diagnostics, .. text.Problems], functions, steps, options.Listing ? SourceWriter.Listing(program) : null);
    }
}
