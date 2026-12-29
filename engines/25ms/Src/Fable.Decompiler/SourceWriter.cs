using Fable.Luau.Runtime;
using Fable.Luau.Syntax;

namespace Fable.Decompiler;

public sealed record DecompiledSource(string Text, IReadOnlyList<string> Problems);

/// <summary>Turns lifted guest functions into Luau source.</summary>
public static class SourceWriter
{
    public static DecompiledSource Write(GuestFunction program)
    {
        var script = new Script();
        var body = Emitter.Emit(script, program);
        Tidy.Run(body);
        Naming.Apply(body);
        LocalLimit.Apply(body);
        var text = Printer.Print(body.Body);
        // The output has to be Luau: parse it back before anyone sees it.
        Parser.Parse(text);
        return new(text, script.Problems.Distinct().ToArray());
    }

    /// <summary>The source form of a plain value.</summary>
    public static Expr Literal(LuaValue value) => Emitter.Literal(value);

    /// <summary>A plain listing of the lifted operations, for studying a program the decompiler does not handle well.</summary>
    public static string Listing(GuestFunction program)
    {
        var o = new StringWriter();
        void Function(GuestFunction f)
        {
            o.WriteLine($"=== {f.Name} params={f.Parameters}{(f.IsVararg ? "..." : "")} captures=[{string.Join(", ", f.Captures)}]");
            if (f.Source is not null) { o.WriteLine("  kept as source by the obfuscator"); return; }
            Segment(f.Entry, "  ");
            foreach (var node in f.Nodes) { o.WriteLine(node.Key + ":"); Segment(node.Body, "    "); }
            foreach (var child in f.Children) Function(child);
        }
        void Segment(Segment s, string indent)
        {
            foreach (var op in s.Ops) o.WriteLine(indent + op.Describe());
            switch (s.End)
            {
                case Goto g: o.WriteLine(indent + "goto " + g.Target.Key); break;
                case Return r: o.WriteLine(indent + "return " + string.Join(", ", r.Values.Select(Op.Text))); break;
                case Throw t: o.WriteLine(indent + "throw " + Op.Text(t.Value)); break;
                case Trap t: o.WriteLine(indent + "trap " + t.Reason); break;
                case Branch b: o.WriteLine(indent + "if " + b.Condition); Segment(b.Then, indent + "  "); o.WriteLine(indent + "else"); Segment(b.Else, indent + "  "); break;
            }
        }
        Function(program);
        return o.ToString();
    }
}
