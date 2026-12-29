using System.Collections.Immutable;
using Fable.Decompiler;
using Fable.Luau.Runtime;

namespace Fable.Engines.TwentyFiveMs;

/// <summary>Everything a VM step can observe: heap writes since the lifter's base point plus the dispatch frame.</summary>
internal sealed record MachineState(
    JournalPoint Heap,
    Frame? Frame, LuaValue[] Slots, Cell[] Cells,
    ImmutableDictionary<LuaTable, string> Boxes,
    ImmutableSortedDictionary<string, int> Tokens);

/// <summary>What is needed to start decoding a function: the heap at its creation and the factory call that created it.</summary>
internal sealed record PendingFunction(LuaValue[] FactoryArguments) { public MachineState Creation { get; set; } = null!; }
