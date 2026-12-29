# 25ms deobfuscator

Static deobfuscator for scripts protected with 25ms. It turns an obfuscated file back into readable Luau, from the command line. Everything is C# (.NET 10). It needs the [.NET 10 SDK](https://dotnet.microsoft.com/download) and nothing else.

## Use it

```powershell
.\build.ps1                                  # build into .\bin
.\deobfuscate.ps1 .\input.lua .\output.lua   # recover one file; the output name is optional
```

Useful options for `deobfuscate.ps1`: `--verbose` prints progress, `--listing` also writes the lifted instructions, `--bootstrap` recovers the loader's own key-deriving program, which shows the engine checks a build uses.

## Is anything executed?

No script code runs on your machine. The loader and the virtual machine are evaluated by an interpreter written in C# that has no file, network or process access. The user's program is never run, not even there: it is lifted symbolically, and every call it would make is recorded instead of performed.

The loader's key depends on Roblox behaviour (raycasts, part mass, enums and so on). Those answers are computed by the engine model in `Fable.Roblox`. The obfuscator authenticates its key, so a wrong answer stops the run; it cannot produce a wrong script.

## How it works

1. **Unwrap.** The loader is evaluated until it hands over the virtual machine.
2. **Find the interpreter** by structure: the loop with the opcode comparisons, the function that creates closures, the storage for variables.
3. **Lift.** The dispatch loop is partially evaluated. Its bookkeeping stays concrete and the program's values stay symbolic, so shuffled opcodes, merged instructions, operand masks and register layouts need no tables.
4. **Hidden constants.** `if x == K` is compiled to "decrypt the body with x". Likely constants are tried against the script's own integrity check.
5. **Decompile** to SSA, recover loops and conditions, name variables from how they are used, and print Luau. Functions marked `OBF_NO_VIRTUALIZE` are still source inside the script; they are cleaned up and put back without the macro.

## Projects

| Project | Role |
| --- | --- |
| `Fable.Luau` | Luau parser, printer and the host-free evaluator |
| `Fable.Roblox` | Static model of the Roblox engine |
| `Fable.Decompiler` | Lifted operations to Luau source; shared by all engines |
| `Fable.Engines` | The contract an engine implements, and the runner |
| `Fable.Engines.TwentyFiveMs` | The 25ms engine |
| `Fable.App` | Command line; `--json` prints the result for other programs |

To make another deobfuscator, replace `Fable.Engines.TwentyFiveMs` with `Fable.Engines.<Name>`, which implements `IDeobfuscationEngine`, and change the list in `Src/Fable.App/Program.cs`.

## Limits

- A hidden constant outside the search (for example a long secret string) cannot be recovered. The run finishes and reports a warning for that spot.
- A build that checks an engine feature the model lacks stops with `ENV_ROBLOX` and names the feature. Add it in `Fable.Roblox`.
- Original variable names and comments are not in the obfuscated file. Names are derived from use.
