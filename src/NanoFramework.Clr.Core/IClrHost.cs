namespace NanoFramework.Clr;

/// <summary>
/// Sees every executed instruction during a profiled run — the chip-agnostic counterpart of an
/// emulator's per-instruction profiling hook. <paramref name="cycles"/> is the cumulative cycle count.
/// </summary>
public interface IClrObserver
{
    void OnInstruction(uint pc, long cycles);
}

/// <summary>
/// A running nanoCLR the test/profiler can drive: read its RAM (<see cref="IClrMemory"/>), step it in
/// hook-aware slices (plain or observed), and resolve native symbols. The per-chip emulator adapter
/// implements this; everything above it (run-until, heap snapshots, call profiles) is chip-agnostic.
/// </summary>
public interface IClrHost : IClrMemory
{
    /// <summary>The current program counter.</summary>
    uint Pc { get; }

    /// <summary>Total instructions retired so far.</summary>
    long InstructionCount { get; }

    /// <summary>Whether the CPU has locked up (faulted into a stop state).</summary>
    bool IsLockedUp { get; }

    /// <summary>Resolves a native symbol address by name (e.g. from the firmware manifest).</summary>
    uint ResolveSymbol(string name);

    /// <summary>
    /// A call-argument register, by position (0, 1, …). The CLR passes a <c>CLR_RT_StackFrame&amp;</c>
    /// in the first argument register(s); on ARM that is R0/R1. Lets the method profiler read the frame
    /// without the core knowing the chip's calling convention.
    /// </summary>
    uint ArgRegister(int index);

    /// <summary>Runs <paramref name="count"/> instructions through the hook-aware execution path.</summary>
    void RunInstructions(long count);

    /// <summary>Runs <paramref name="count"/> instructions, feeding each to <paramref name="observer"/>.</summary>
    void RunProfiled(long count, IClrObserver observer);
}
