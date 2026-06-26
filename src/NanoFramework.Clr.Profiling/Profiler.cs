using System;

namespace NanoFramework.Clr.Profiling;

/// <summary>
/// Captures profiling reports from a running CLR (<see cref="ClrSession"/>) — the orchestration on top
/// of the core's raw <c>CaptureHeap</c>/<c>ProfileCalls</c>: snapshot, measure an operation's
/// allocation, or profile calls, each returned as a <see cref="ProfileReport"/> ready to emit.
/// </summary>
public static class Profiler
{
    /// <summary>Captures the current managed-heap snapshot (used/free + per-type breakdown) and GC counters.</summary>
    public static ProfileReport Heap(ClrSession session, string title)
        => new(title) { Heap = session.CaptureHeap(), Gc = session.GcStats() };

    /// <summary>
    /// Measures what <paramref name="operation"/> allocates: snapshots the heap, runs the operation
    /// (which drives <paramref name="session"/> — e.g. a <c>RunUntil…</c>), snapshots again, and diffs.
    /// </summary>
    public static ProfileReport MeasureAllocation(ClrSession session, string title, Action operation)
    {
        ClrInspector.HeapSnapshot before = session.CaptureHeap();
        long startInstr = session.InstructionCount;
        operation();
        ClrInspector.HeapSnapshot after = session.CaptureHeap();

        return new ProfileReport(title)
        {
            Heap = after,
            Allocated = after.Since(before),
            Instructions = session.InstructionCount - startInstr,
            Gc = session.GcStats(),
        };
    }

    /// <summary>Profiles every managed method entry (call counts + instructions/cycles) until <paramref name="until"/> holds.</summary>
    public static ProfileReport Calls(ClrSession session, string title, Func<bool> until)
    {
        ClrCallProfile profile = session.ProfileCalls(until);
        return new ProfileReport(title) { Calls = profile, Instructions = profile.Instructions };
    }
}
