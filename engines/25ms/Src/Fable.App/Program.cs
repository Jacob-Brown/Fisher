using System.Text;
using System.Text.Json;
using Fable.Engines;
using Fable.Engines.TwentyFiveMs;
using Fable.Luau;

const string Usage = """
    usage: fable <input> <output> [options]   deobfuscate one file

      --engine <name>    use one engine instead of detecting it
      --timeout <sec>    give up after this many seconds (default 180)
      --verbose          print progress
      --listing          also write the lifted instructions next to the output
      --bootstrap        recover the loader's own key-deriving program instead of the script
      --json             print the result as JSON
    """;

// New deobfuscators are added here.
IDeobfuscationEngine[] engines = [new TwentyFiveMsEngine()];

var positional = new List<string>(); string? engineName = null; var timeout = 180; bool verbose = false, listing = false, bootstrap = false, json = false;
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--engine" when i + 1 < args.Length: engineName = args[++i]; break;
        case "--timeout" when i + 1 < args.Length && int.TryParse(args[i + 1], out var seconds) && seconds > 0: timeout = seconds; i++; break;
        case "--verbose": verbose = true; break;
        case "--listing": listing = true; break;
        case "--bootstrap": bootstrap = true; break;
        case "--json": json = true; break;
        case var option when option.StartsWith("--"): Console.Error.WriteLine($"Unknown or incomplete option {option}\n{Usage}"); return 2;
        case var path: positional.Add(path); break;
    }
if (positional.Count != 2) { Console.Error.WriteLine(Usage); return 2; }
var (input, output) = (Path.GetFullPath(positional[0]), Path.GetFullPath(positional[1]));

int Fail(string code, string message)
{
    if (json) Console.WriteLine(JsonSerializer.Serialize(new { ok = false, code, message }));
    else Console.Error.WriteLine($"{code}: {message}");
    return 1;
}

if (engineName is not null && (engines = engines.Where(e => e.Name.Equals(engineName, StringComparison.OrdinalIgnoreCase)).ToArray()).Length == 0) return Fail("ENGINE", $"There is no engine called {engineName}.");
if (!File.Exists(input)) return Fail("INPUT", $"No such file: {input}");
if (input.Equals(output, StringComparison.OrdinalIgnoreCase)) return Fail("OUTPUT", "The output would overwrite the input.");
try
{
    // Scripts are byte strings; Latin-1 keeps every byte through parsing and printing.
    var source = Encoding.Latin1.GetString(File.ReadAllBytes(input));
    var outcome = new EngineRunner(engines).Run(source, new() { Listing = listing, InspectBootstrap = bootstrap, Timeout = TimeSpan.FromSeconds(timeout), Log = verbose ? Console.Error.WriteLine : null });
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    File.WriteAllText(output, outcome.Text, Encoding.Latin1);
    if (outcome.Result.Listing is { } text) File.WriteAllText(output + ".listing.txt", text);
    var result = outcome.Result;
    if (json) Console.WriteLine(JsonSerializer.Serialize(new { ok = true, engine = outcome.Engine, functions = result.Functions, instructions = result.Instructions, seconds = outcome.Elapsed.TotalSeconds, warnings = result.Warnings }));
    else
    {
        foreach (var warning in result.Warnings) Console.Error.WriteLine("warning: " + warning);
        Console.WriteLine($"{outcome.Engine}: {result.Functions} functions, {result.Instructions:N0} instructions in {outcome.Elapsed.TotalSeconds:0.0}s, written to {positional[1]}");
    }
    return 0;
}
catch (AnalysisException error) { if (verbose) Console.Error.WriteLine(error.InnerException ?? error); return Fail(error.Code, error.Message); }
catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Fail("FILE", error.Message); }
catch (Exception error) { if (verbose) Console.Error.WriteLine(error); return Fail("INTERNAL", $"Unexpected {error.GetType().Name}. Run again with --verbose for details."); }
