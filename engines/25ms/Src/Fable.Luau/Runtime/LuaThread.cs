using System.Runtime.ExceptionServices;

namespace Fable.Luau.Runtime;

/// <summary>Stackful Lua coroutine with strict handoff; one evaluator thread runs at a time.</summary>
public sealed class LuaThread(LuaFunction function)
{
    public LuaFunction Function { get; } = function;
    public string Status { get; internal set; } = "suspended";
    internal Thread? Worker;
    internal readonly SemaphoreSlim Resumed = new(0), Paused = new(0);
    internal LuaValue[] Transfer = [];
    internal Exception? Failure;
    internal bool Closing, Finished;
    internal List<Frame> Stack = [];
    /// <summary>A coroutine's stack is much smaller than the main one, so it starts near the call limit.</summary>
    internal int Depth = LuaMachine.MaxCallDepth - 400;
}

internal sealed class CoroutineClosed : Exception;

internal static class CoroutineScheduler
{
    private const int StackBytes = 64 * 1024 * 1024;

    public static void Install(LuaMachine m)
    {
        var library = StandardLibrary.Library(m, "coroutine");
        StandardLibrary.Define(library, "create", (machine, a) => [LuaValue.FromThread(Create(machine, StandardLibrary.Arg(a, 0)))]);
        StandardLibrary.Define(library, "resume", (machine, a) => Resume(machine, Argument(machine, a), a.Skip(1).ToArray()));
        StandardLibrary.Define(library, "yield", Yield);
        StandardLibrary.Define(library, "status", (machine, a) => [LuaValue.FromString(Argument(machine, a).Status)]);
        StandardLibrary.Define(library, "running", (machine, _) => [machine.RunningThread is { } running ? LuaValue.FromThread(running) : LuaValue.Nil]);
        StandardLibrary.Define(library, "isyieldable", (machine, _) => [machine.RunningThread is not null && machine.YieldBarriers == 0]);
        StandardLibrary.Define(library, "close", (machine, a) => Close(machine, Argument(machine, a)));
        StandardLibrary.Define(library, "wrap", (machine, a) =>
        {
            var thread = Create(machine, StandardLibrary.Arg(a, 0));
            return [new LuaBuiltin("coroutine.wrap", (inner, arguments) =>
            {
                var result = Resume(inner, thread, arguments);
                if (!result[0].IsTruthy) throw new LuaRuntimeException(result[1]) { PendingLevel = 1 };
                return result[1..];
            })];
        });
    }

    private static LuaThread Argument(LuaMachine m, LuaValue[] a)
    {
        var value = StandardLibrary.Arg(a, 0);
        value.RequireResolved("Coroutine argument");
        return value.Kind == ValueKind.Thread ? value.AsThread : throw m.Error("thread expected");
    }

    private static LuaThread Create(LuaMachine m, LuaValue function)
    {
        function.RequireResolved("Coroutine creation");
        if (!function.IsFunction) throw m.Error("function expected");
        if (m.Threads.Count >= 64) throw new AnalysisException("BUDGET_COROUTINES", "Coroutine count exceeds 64.");
        var thread = new LuaThread(function.AsFunction);
        m.Threads.Add(thread);
        return thread;
    }

    private static LuaValue[] Resume(LuaMachine m, LuaThread thread, LuaValue[] args)
    {
        m.Budget.Check();
        if (thread.Status != "suspended") return [false, LuaValue.FromString("cannot resume " + thread.Status + " coroutine")];
        var parent = m.RunningThread; var stack = m.Stack; var depth = m.CallDepth; var barriers = m.YieldBarriers;
        if (parent is not null) parent.Status = "normal";
        thread.Status = "running"; thread.Transfer = args;
        m.RunningThread = thread; m.Stack = thread.Stack; m.RestoreDepth(thread.Depth); m.YieldBarriers = 0;
        try
        {
            if (thread.Worker is null)
            {
                m.Budget.Tick(1 << 16);
                thread.Worker = new Thread(() => Body(m, thread), StackBytes) { IsBackground = true, Name = "luau-coroutine" };
                thread.Worker.Start();
            }
            else thread.Resumed.Release();
            thread.Paused.Wait();
            thread.Stack = m.Stack; thread.Depth = m.CallDepth;
        }
        finally
        {
            m.RunningThread = parent; m.Stack = stack; m.RestoreDepth(depth); m.YieldBarriers = barriers;
            if (parent is not null) parent.Status = "running";
        }
        thread.Status = thread.Finished ? "dead" : "suspended";
        if (thread.Failure is LuaRuntimeException error) return [false, error.Value];
        if (thread.Failure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
        return new LuaValue[] { true }.Concat(thread.Transfer).ToArray();
    }

    private static void Body(LuaMachine m, LuaThread thread)
    {
        try { thread.Transfer = m.Call(thread.Function, thread.Transfer); }
        catch (CoroutineClosed) { thread.Transfer = []; }
        catch (Exception error) { if (error is LuaRuntimeException lua) m.ErrorObserved?.Invoke(lua); thread.Failure = error; thread.Transfer = []; }
        finally { thread.Finished = true; thread.Paused.Release(); }
    }

    private static LuaValue[] Yield(LuaMachine m, LuaValue[] values)
    {
        var thread = m.RunningThread ?? throw new AnalysisException("ENV_MAIN_YIELD", "Yielding the main thread requires an external scheduler.");
        if (m.YieldBarriers != 0) throw m.Error("attempt to yield across metamethod/C-call boundary");
        thread.Transfer = values; thread.Paused.Release(); thread.Resumed.Wait();
        if (thread.Closing) throw new CoroutineClosed();
        m.Budget.Check();
        return thread.Transfer;
    }

    private static LuaValue[] Close(LuaMachine m, LuaThread thread)
    {
        if (thread.Status is "running" or "normal") throw m.Error("cannot close " + thread.Status + " coroutine");
        if (!thread.Finished && thread.Worker is not null)
        {
            var parent = m.RunningThread; var stack = m.Stack; var depth = m.CallDepth;
            m.RunningThread = thread; m.Stack = thread.Stack; m.RestoreDepth(thread.Depth);
            try { thread.Closing = true; thread.Resumed.Release(); thread.Paused.Wait(); thread.Worker.Join(); }
            finally { m.RunningThread = parent; m.Stack = stack; m.RestoreDepth(depth); }
        }
        thread.Status = "dead";
        return thread.Failure is LuaRuntimeException error ? [false, error.Value] : [true];
    }

    public static void CloseAll(LuaMachine m)
    {
        foreach (var thread in m.Threads) if (thread.Status == "suspended") Close(m, thread);
        m.Threads.Clear();
    }
}
