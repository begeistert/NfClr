using System;
using System.Collections.Generic;
using System.Linq;

namespace NanoFramework.Clr;

/// <summary>One aggregated call stack (root → leaf) and how many samples hit it — a flame-graph row.</summary>
public sealed record ClrStackSample(IReadOnlyList<string> Frames, int Count);

/// <summary>
/// A call profile: total instructions/cycles, how often each method was entered, and the aggregated
/// call stacks (for a flame graph) captured at each method entry.
/// </summary>
public sealed record ClrCallProfile(long Instructions, long Cycles, IReadOnlyDictionary<string, int> CallCounts)
{
    /// <summary>Aggregated call stacks (root → leaf) with sample weights — the flame graph.</summary>
    public IReadOnlyList<ClrStackSample> Stacks { get; init; } = Array.Empty<ClrStackSample>();
}

/// <summary>
/// Drives a running nanoCLR (via an <see cref="IClrHost"/>) to points of interest and reads managed
/// state there — generic conditions, a native function by symbol, a managed method, or a static field
/// predicate — plus dotMemory-style heap snapshots and dotTrace-style call profiles. Chip-agnostic:
/// the per-chip emulator supplies the host; this logic is shared by every test kit and the profiler.
/// </summary>
public sealed class ClrSession
{
    private readonly IClrHost _host;
    private ClrInspector? _inspector;

    public ClrSession(IClrHost host) => _host = host;

    /// <summary>The host being driven.</summary>
    public IClrHost Host => _host;

    /// <summary>Reads managed CLR state out of the host (needs <c>g_CLR_RT_TypeSystem</c> resolvable).</summary>
    public ClrInspector Clr => _inspector ??= new ClrInspector(
        _host,
        _host.ResolveSymbol("g_CLR_RT_TypeSystem"),
        ClrLayout.FromManifest(Resolve),
        wellKnownStringData: TryResolve("c_CLR_StringTable_Data"),
        wellKnownStringLookup: TryResolve("c_CLR_StringTable_Lookup"),
        wellKnownStringCount: TryResolve("c_CLR_StringTable_Size"));

    // A manifest value by name, or null if absent — so struct-layout fields fall back to ClrLayout.Default
    // and the well-known string table degrades gracefully on older manifests that lack these entries.
    private uint? Resolve(string symbol)
    {
        try
        {
            return _host.ResolveSymbol(symbol);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private uint TryResolve(string symbol) => Resolve(symbol) ?? 0;

    /// <summary>The symbol/method last reached by a run-until-call (null if none).</summary>
    public string? LastReachedSymbol { get; private set; }

    /// <summary>The cycle count when <see cref="LastReachedSymbol"/> was reached (-1 if none).</summary>
    public long LastReachedCycle { get; private set; } = -1;

    public uint Pc => _host.Pc;
    public bool IsLockedUp => _host.IsLockedUp;
    public long InstructionCount => _host.InstructionCount;

    /// <summary>
    /// Runs the CLR in hook-aware slices until <paramref name="ready"/> holds (checked at slice
    /// boundaries). Returns false if <paramref name="maxInstructions"/> is reached first.
    /// </summary>
    public bool RunUntil(Func<bool> ready, long maxInstructions = 200_000_000, int slice = 100_000)
    {
        long ran = 0;
        while (ran < maxInstructions && !ready())
        {
            _host.RunInstructions(slice);
            ran += slice;
        }

        return ready();
    }

    /// <summary>
    /// Runs until the CPU executes the native function <paramref name="symbol"/> — i.e. until managed
    /// code crosses into that InternalCall. Every executed instruction's PC is watched, so the crossing
    /// is caught exactly. On success records <see cref="LastReachedSymbol"/>/<see cref="LastReachedCycle"/>.
    /// </summary>
    public bool RunUntilNativeCall(string symbol, long maxInstructions = 200_000_000)
    {
        uint target = _host.ResolveSymbol(symbol);
        var watch = new PcWatch(target);
        RunObserved(watch, () => watch.Hit, maxInstructions);
        if (watch.Hit)
        {
            LastReachedSymbol = symbol;
            LastReachedCycle = watch.HitCycle;
        }

        return watch.Hit;
    }

    /// <summary>
    /// Runs until a managed method executes — until <c>Execute_IL</c> is entered for a stack frame whose
    /// method is <paramref name="methodFqn"/> ("Assembly!Method"). Needs <c>Execute_IL</c> resolvable.
    /// </summary>
    public bool RunUntilManagedMethod(string methodFqn, long maxInstructions = 200_000_000)
    {
        uint executeIl = _host.ResolveSymbol("Execute_IL");
        var watch = new MethodWatch(_host, Clr, executeIl, methodFqn);
        RunObserved(watch, () => watch.Hit, maxInstructions);
        if (watch.Hit)
        {
            LastReachedSymbol = methodFqn;
            LastReachedCycle = watch.HitCycle;
        }

        return watch.Hit;
    }

    /// <summary>
    /// Runs (profiled) until <paramref name="until"/> holds, tallying every managed method entry (each
    /// <c>Execute_IL</c>) by "Assembly!Method" and counting instructions/cycles. Needs <c>Execute_IL</c>.
    /// </summary>
    public ClrCallProfile ProfileCalls(Func<bool> until, long maxInstructions = 200_000_000)
    {
        uint ee = _host.ResolveSymbol("g_CLR_RT_ExecutionEngine");
        var prof = new StackSampler(Clr, ee, sampleEvery: 500);
        RunObserved(prof, until, maxInstructions);
        return new ClrCallProfile(prof.Instructions, prof.CycleSpan, prof.Calls) { Stacks = prof.Stacks };
    }

    // Drives the observed (profiled) execution path in chunks until done() holds or the budget runs out.
    private void RunObserved(IClrObserver observer, Func<bool> done, long maxInstructions)
    {
        long remaining = maxInstructions;
        while (remaining > 0 && !done())
        {
            long chunk = Math.Min(remaining, 1_000_000);
            _host.RunProfiled(chunk, observer);
            remaining -= chunk;
        }
    }

    /// <summary>Snapshots the managed heap (used/free + per-kind breakdown). Needs <c>g_CLR_RT_ExecutionEngine</c>.</summary>
    public ClrInspector.HeapSnapshot CaptureHeap() => Clr.CaptureHeap(_host.ResolveSymbol("g_CLR_RT_ExecutionEngine"));

    /// <summary>Snapshots the managed heap using an explicit <c>g_CLR_RT_ExecutionEngine</c> address.</summary>
    public ClrInspector.HeapSnapshot CaptureHeap(uint executionEngineAddress) => Clr.CaptureHeap(executionEngineAddress);

    /// <summary>The managed-heap reference graph (objects + their outgoing references) — for a V8 heap snapshot.</summary>
    public IReadOnlyList<ClrInspector.HeapObject> CaptureObjectGraph()
        => Clr.CaptureObjectGraph(_host.ResolveSymbol("g_CLR_RT_ExecutionEngine"));

    /// <summary>GC counters, or null if <c>g_CLR_RT_GarbageCollector</c> isn't in the firmware manifest.</summary>
    public ClrInspector.GcStats? GcStats()
    {
        try
        {
            return Clr.ReadGcStats(_host.ResolveSymbol("g_CLR_RT_GarbageCollector"));
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Element count of a managed <c>static int[]</c> field (a heap-allocated array object).</summary>
    public uint StaticArrayLength(string assembly, string field) => Clr.ReadArrayLength(ResolveStaticArray(assembly, field));

    /// <summary>Reads element <paramref name="index"/> of a managed <c>static int[]</c> field.</summary>
    public int ReadStaticArrayInt32(string assembly, string field, int index)
        => Clr.ReadArrayInt32(ResolveStaticArray(assembly, field), index);

    private uint ResolveStaticArray(string assembly, string field)
    {
        uint asm = Clr.FindAssembly(assembly);
        if (asm == 0 || !Clr.TryResolveStaticSlot(asm, field, out int slot))
        {
            throw new InvalidOperationException($"Static array '{field}' not found/ready in '{assembly}'.");
        }

        uint arrayObject = Clr.ReadStatic(asm, slot).Raw; // the static cell holds the array reference
        if (arrayObject == 0)
        {
            throw new InvalidOperationException($"Static array '{field}' is null.");
        }

        return arrayObject;
    }

    /// <summary>Reads a managed static field's cell (data type + raw value) by name (assembly must be loaded).</summary>
    public ClrInspector.HeapValue ReadStatic(string assembly, string field)
    {
        uint asm = Clr.FindAssembly(assembly);
        if (asm == 0)
        {
            throw new InvalidOperationException($"Assembly '{assembly}' is not loaded yet.");
        }

        if (!Clr.TryResolveStaticSlot(asm, field, out int slot))
        {
            throw new InvalidOperationException($"Static field '{field}' not found/ready in '{assembly}'.");
        }

        return Clr.ReadStatic(asm, slot);
    }

    /// <summary>Reads a managed <c>static int</c> field by name (the assembly must already be loaded).</summary>
    public int ReadStaticInt32(string assembly, string field) => ReadStatic(assembly, field).AsInt32;

    /// <summary>Reads a managed <c>static long</c> field by name (its full 64-bit value).</summary>
    public long ReadStaticInt64(string assembly, string field)
    {
        uint asm = Clr.FindAssembly(assembly);
        if (asm == 0 || !Clr.TryResolveStaticSlot(asm, field, out int slot))
        {
            throw new InvalidOperationException($"Static field '{field}' not found/ready in '{assembly}'.");
        }

        return Clr.ReadStaticInt64(asm, slot);
    }

    /// <summary>
    /// Reads an instance field by name from the object held in a static reference field — the
    /// <paramref name="instanceField"/> of type <paramref name="typeName"/> on the object in
    /// <paramref name="staticObjectField"/>.
    /// </summary>
    public ClrInspector.HeapValue ReadInstance(string assembly, string staticObjectField, string typeName, string instanceField)
    {
        uint asm = Clr.FindAssembly(assembly);
        if (asm == 0 || !Clr.TryResolveStaticSlot(asm, staticObjectField, out int objSlot))
        {
            throw new InvalidOperationException($"Static field '{staticObjectField}' not found/ready in '{assembly}'.");
        }

        uint obj = Clr.ReadStatic(asm, objSlot).Raw; // the static cell holds the object reference
        if (obj == 0)
        {
            throw new InvalidOperationException($"Static object '{staticObjectField}' is null.");
        }

        if (!Clr.TryResolveInstanceSlot(asm, typeName, instanceField, out int fieldSlot))
        {
            throw new InvalidOperationException($"Instance field '{typeName}.{instanceField}' not found in '{assembly}'.");
        }

        return Clr.ReadInstance(obj, fieldSlot);
    }

    /// <summary>Reads an <c>int</c> instance field by name from the object in a static reference field.</summary>
    public int ReadInstanceInt32(string assembly, string staticObjectField, string typeName, string instanceField)
        => ReadInstance(assembly, staticObjectField, typeName, instanceField).AsInt32;

    /// <summary>
    /// Runs the CLR until a managed static field satisfies <paramref name="predicate"/>. The assembly is
    /// loaded and the field resolved lazily (once the CLR has deployed it), then read at each slice
    /// boundary. Returns false if the budget is exhausted first.
    /// </summary>
    public bool RunUntilStatic(
        string assembly,
        string field,
        Func<ClrInspector.HeapValue, bool> predicate,
        long maxInstructions = 200_000_000,
        int slice = 100_000)
    {
        // Resolve fresh each time: the CLR may relocate the assembly object and (re)allocate its
        // statics during load, so a cached pointer/slot can go stale.
        bool Satisfied()
        {
            uint asm = Clr.FindAssembly(assembly);
            return asm != 0
                && Clr.TryResolveStaticSlot(asm, field, out int slot)
                && predicate(Clr.ReadStatic(asm, slot));
        }

        long ran = 0;
        while (ran < maxInstructions && !Satisfied())
        {
            _host.RunInstructions(slice);
            ran += slice;
        }

        return Satisfied();
    }

    // Stops at the first instruction whose PC equals the target.
    private sealed class PcWatch : IClrObserver
    {
        private readonly uint _target;

        public PcWatch(uint target) => _target = target;

        public bool Hit { get; private set; }
        public long HitCycle { get; private set; } = -1;

        public void OnInstruction(uint pc, long cycles)
        {
            if (!Hit && pc == _target)
            {
                Hit = true;
                HitCycle = cycles;
            }
        }
    }

    // Watches every Execute_IL entry; flags when the running frame's method matches the target. The
    // CLR_RT_StackFrame& is the call argument, so it sits in arg register 0 or 1 — check both.
    private sealed class MethodWatch : IClrObserver
    {
        private readonly IClrHost _host;
        private readonly ClrInspector _clr;
        private readonly uint _executeIl;
        private readonly string _fqn;

        public MethodWatch(IClrHost host, ClrInspector clr, uint executeIl, string fqn)
        {
            _host = host;
            _clr = clr;
            _executeIl = executeIl;
            _fqn = fqn;
        }

        public bool Hit { get; private set; }
        public long HitCycle { get; private set; } = -1;

        public void OnInstruction(uint pc, long cycles)
        {
            if (Hit || pc != _executeIl)
            {
                return;
            }

            if (_clr.MethodAt(_host.ArgRegister(1)) == _fqn || _clr.MethodAt(_host.ArgRegister(0)) == _fqn)
            {
                Hit = true;
                HitCycle = cycles;
            }
        }
    }

    // A sampling profiler: every N instructions it reads the current thread's call stack, tallies the
    // leaf method (self count) and aggregates the full stack (root → leaf) for a flame graph. Sampling
    // mid-execution (not at Execute_IL entry) is what reaches deep stacks.
    private sealed class StackSampler : IClrObserver
    {
        private readonly ClrInspector _clr;
        private readonly uint _executionEngine;
        private readonly int _every;
        private readonly Dictionary<string, int> _calls = new();
        private readonly Dictionary<string, (List<string> Frames, int Count)> _stacks = new();
        private long _firstCycle = -1;

        public StackSampler(ClrInspector clr, uint executionEngine, int sampleEvery)
        {
            _clr = clr;
            _executionEngine = executionEngine;
            _every = sampleEvery;
        }

        public long Instructions { get; private set; }
        public long CycleSpan { get; private set; }
        public IReadOnlyDictionary<string, int> Calls => _calls;

        public IReadOnlyList<ClrStackSample> Stacks =>
            _stacks.Values.Select(s => new ClrStackSample(s.Frames, s.Count)).ToList();

        public void OnInstruction(uint pc, long cycles)
        {
            Instructions++;
            if (_firstCycle < 0)
            {
                _firstCycle = cycles;
            }

            CycleSpan = cycles - _firstCycle;

            if (Instructions % _every != 0)
            {
                return;
            }

            // Sample every thread, not just the scheduled one: a sleeping or blocked thread still carries
            // its stack (e.g. Main → Thread.Sleep), so an I/O-bound app profiles as time spent waiting —
            // the way dotTrace shows it — instead of producing an empty profile.
            foreach (IReadOnlyList<string> leafToRoot in _clr.AllThreadStacks(_executionEngine))
            {
                Tally(leafToRoot);
            }
        }

        private void Tally(IReadOnlyList<string> leafToRoot)
        {
            // Leaf is the method executing (or waited in) at this sample — the dotTrace-style self count.
            string leaf = leafToRoot[0];
            _calls.TryGetValue(leaf, out int n);
            _calls[leaf] = n + 1;

            // Aggregate the full stack (root → leaf) for the flame graph.
            var rootToLeaf = new List<string>(leafToRoot);
            rootToLeaf.Reverse();
            string key = string.Join(";", rootToLeaf);
            if (_stacks.TryGetValue(key, out (List<string> Frames, int Count) e))
            {
                _stacks[key] = (e.Frames, e.Count + 1);
            }
            else
            {
                _stacks[key] = (rootToLeaf, 1);
            }
        }
    }
}
