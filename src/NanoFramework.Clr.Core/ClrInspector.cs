using System;
using System.Collections.Generic;
using System.Text;

namespace NanoFramework.Clr;

/// <summary>
/// Reads managed state out of a running nanoCLR by walking its in-RAM data structures with a
/// <see cref="ClrLayout"/>, over a chip-agnostic <see cref="IClrMemory"/>. Resolves a managed
/// <c>static</c> field by name — assembly (<c>g_CLR_RT_TypeSystem.m_assemblies</c>) → type/field
/// (the <c>.pe</c> metadata tables) → the cross-reference slot → the <c>CLR_RT_HeapBlock</c> — plus
/// instance fields, array elements, stack-frame methods, and a full managed-heap snapshot.
/// </summary>
public sealed class ClrInspector
{
    private readonly IClrMemory _m;
    private readonly ClrLayout _l;
    private readonly uint _typeSystem;
    private readonly uint _wkStringData;
    private readonly uint _wkStringLookup;
    private readonly uint _wkStringCount;

    public ClrInspector(IClrMemory memory, uint typeSystemAddress, ClrLayout? layout = null,
        uint wellKnownStringData = 0, uint wellKnownStringLookup = 0, uint wellKnownStringCount = 0)
    {
        _m = memory;
        _typeSystem = typeSystemAddress;
        _l = layout ?? ClrLayout.Default;
        _wkStringData = wellKnownStringData;
        _wkStringLookup = wellKnownStringLookup;
        _wkStringCount = wellKnownStringCount;
    }

    private uint Rd(uint a) => _m.ReadWord(a);
    private ushort Rh(uint a) => _m.ReadHalfWord(a);
    private byte Rb(uint a) => _m.ReadByte(a);

    // Reads a NUL-terminated C string, capped: real identifiers are short, and a cap stops a runaway
    // read when a speculative/garbage pointer lands in memory with no NUL nearby.
    private string CStr(uint a)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 128; i++)
        {
            byte c = Rb(a + (uint)i);
            if (c == 0)
            {
                break;
            }

            sb.Append((char)c);
        }

        return sb.ToString();
    }

    private static bool Printable(string s)
    {
        foreach (char c in s)
        {
            if (c < ' ' || c > '~')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The CLR_RT_Assembly pointer for the loaded assembly named <paramref name="name"/> (0 if none).</summary>
    public uint FindAssembly(string name)
    {
        uint max = Rd(_typeSystem + _l.TS_AssembliesMax);
        for (uint i = 0; i < max && i < 64; i++)
        {
            uint asm = Rd(_typeSystem + _l.TS_Assemblies + i * 4);
            if (asm == 0)
            {
                continue;
            }

            uint namePtr = Rd(asm + _l.ASM_Name);
            if (namePtr != 0 && CStr(namePtr) == name)
            {
                return asm;
            }
        }

        return 0;
    }

    /// <summary>
    /// A cheap sanity check that this build's layout/symbol addresses are right: <c>mscorlib</c> is
    /// always deployed, so once the CLR has run, failing to resolve it means the offsets or the
    /// <c>g_CLR_RT_TypeSystem</c> address are stale (e.g. a hand-written manifest against a newer firmware).
    /// </summary>
    public bool LooksValid() => FindAssembly("mscorlib") != 0;

    /// <summary>
    /// Resolves the static-field slot (the cross-reference offset into <c>m_pStaticFields</c>) for the
    /// static field named <paramref name="fieldName"/> in assembly <paramref name="asm"/>. Searches every
    /// type's static fields; pass <paramref name="typeName"/> to disambiguate a repeated field name.
    /// </summary>
    public bool TryResolveStaticSlot(uint asm, string fieldName, out int slot, string? typeName = null)
    {
        slot = -1;
        uint header = Rd(asm + _l.ASM_Header);
        uint sot = header + _l.SOT;
        uint typeDefTable = header + Rd(sot + (uint)_l.TBL_TypeDef * 4);
        uint fieldDefTable = header + Rd(sot + (uint)_l.TBL_FieldDef * 4);
        uint stringHeap = header + Rd(sot + (uint)_l.TBL_Strings * 4);

        uint xref = Rd(asm + _l.ASM_XrefFieldDef);
        if (xref == 0 || Rd(asm + _l.ASM_StaticFields) == 0)
        {
            return false; // the CLR has not finished allocating this assembly's statics yet
        }

        // TypeDef record count = byte span to the next table / record size (tables are contiguous).
        uint typeDefBytes = Rd(sot + (uint)(_l.TBL_TypeDef + 1) * 4) - Rd(sot + (uint)_l.TBL_TypeDef * 4);
        int typeCount = (int)(typeDefBytes / _l.TD_Size);

        for (int t = 0; t < typeCount; t++)
        {
            uint td = typeDefTable + (uint)t * _l.TD_Size;
            if (typeName != null && CStr(stringHeap + Rh(td + _l.TD_Name)) != typeName)
            {
                continue;
            }

            int first = Rh(td + _l.TD_SFieldsFirst);
            int num = Rb(td + _l.TD_SFieldsNum);
            for (int fi = first; fi < first + num; fi++)
            {
                uint fd = fieldDefTable + (uint)fi * _l.FD_Size;
                if (CStr(stringHeap + Rh(fd + _l.FD_Name)) == fieldName)
                {
                    slot = Rh(xref + (uint)fi * 2); // CLR_RT_FieldDef_CrossReference[fi].m_offset
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>A static field's stored cell: its nanoCLR data type and the raw 32 bits of value.</summary>
    public readonly record struct HeapValue(byte DataType, uint Raw)
    {
        public int AsInt32 => (int)Raw;
        public uint AsUInt32 => Raw;
        public bool AsBoolean => Raw != 0;
    }

    /// <summary>Reads the static field's storage cell (its data type byte + the value's low 32 bits).</summary>
    public HeapValue ReadStatic(uint asm, int slot)
    {
        uint heapBlock = Rd(asm + _l.ASM_StaticFields) + (uint)slot * _l.HB_Size;
        byte dataType = Rb(heapBlock); // CLR_RT_HeapBlock.m_id.dataType @ 0
        return new HeapValue(dataType, Rd(heapBlock + _l.HB_Data));
    }

    /// <summary>Reads a managed <c>static int</c> field as a 32-bit value.</summary>
    public int ReadStaticInt32(uint asm, int slot) => ReadStatic(asm, slot).AsInt32;

    /// <summary>Reads a managed <c>static long</c> field as a 64-bit value (the cell's 8 data bytes).</summary>
    public long ReadStaticInt64(uint asm, int slot)
    {
        uint hb = Rd(asm + _l.ASM_StaticFields) + (uint)slot * _l.HB_Size;
        ulong lo = Rd(hb + _l.HB_Data);
        ulong hi = Rd(hb + _l.HB_Data + 4);
        return (long)(lo | (hi << 32));
    }

    // ---- instance fields (by name) ------------------------------------

    /// <summary>
    /// Resolves the instance-field slot for <paramref name="fieldName"/> of <paramref name="typeName"/>
    /// (the offset, in heap blocks, of the field within an object of that type).
    /// </summary>
    public bool TryResolveInstanceSlot(uint asm, string typeName, string fieldName, out int slot)
    {
        slot = -1;
        uint header = Rd(asm + _l.ASM_Header);
        uint sot = header + _l.SOT;
        uint typeDefTable = header + Rd(sot + (uint)_l.TBL_TypeDef * 4);
        uint fieldDefTable = header + Rd(sot + (uint)_l.TBL_FieldDef * 4);
        uint stringHeap = header + Rd(sot + (uint)_l.TBL_Strings * 4);
        uint xref = Rd(asm + _l.ASM_XrefFieldDef);
        if (xref == 0)
        {
            return false;
        }

        uint typeDefBytes = Rd(sot + (uint)(_l.TBL_TypeDef + 1) * 4) - Rd(sot + (uint)_l.TBL_TypeDef * 4);
        int typeCount = (int)(typeDefBytes / _l.TD_Size);

        for (int t = 0; t < typeCount; t++)
        {
            uint td = typeDefTable + (uint)t * _l.TD_Size;
            if (CStr(stringHeap + Rh(td + _l.TD_Name)) != typeName)
            {
                continue;
            }

            int first = Rh(td + _l.TD_IFieldsFirst);
            int num = Rb(td + _l.TD_IFieldsNum);
            for (int fi = first; fi < first + num; fi++)
            {
                uint fd = fieldDefTable + (uint)fi * _l.FD_Size;
                if (CStr(stringHeap + Rh(fd + _l.FD_Name)) == fieldName)
                {
                    slot = Rh(xref + (uint)fi * 2);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Reads instance field <paramref name="slot"/> of the object at <paramref name="obj"/>. The slot is
    /// the field's cross-reference m_offset, which already counts past the object header (the nanoCLR does
    /// <c>res = Dereference(); res += m_offset</c>), so it is <em>not</em> additionally offset by the header.
    /// </summary>
    public HeapValue ReadInstance(uint obj, int slot)
    {
        uint hb = obj + (uint)slot * _l.HB_Size;
        return new HeapValue(Rb(hb), Rd(hb + _l.HB_Data));
    }

    // ---- methods (stack frames) ---------------------------------------

    private uint StringHeapOf(uint asm)
    {
        uint header = Rd(asm + _l.ASM_Header);
        return header + Rd(header + _l.SOT + (uint)_l.TBL_Strings * 4);
    }

    // Resolves a CLR_STRING name token to its text (CLR_RT_Assembly::GetString). A token in the top
    // c_CLR_StringTable_Size slots is a "well-known" string shared across assemblies (e.g. "Sleep",
    // "Main"): it indexes a global firmware table, not the assembly's own string heap — so InternalCall
    // method names resolve. Below that range the token is a byte offset into the assembly's string heap.
    private string ResolveString(uint asm, uint token)
    {
        if (_wkStringData != 0 && _wkStringCount != 0 && token >= 0xFFFFu - _wkStringCount)
        {
            uint dataOffset = Rh(_wkStringLookup + ((0xFFFFu - token) * 2)); // c_CLR_StringTable_Lookup[] is u16
            return CStr(_wkStringData + dataOffset);
        }

        return CStr(StringHeapOf(asm) + token);
    }

    /// <summary>
    /// The managed method a <c>CLR_RT_StackFrame</c> is running, as "Assembly!Method"
    /// (m_call.m_assm.m_szName + m_call.m_target's name). "" if <paramref name="stackFrame"/> is not one.
    /// </summary>
    public string MethodAt(uint stackFrame)
    {
        // A stack frame and its CLR_RT_Assembly are heap objects, so they live in RAM. When this is
        // called speculatively (e.g. the call profiler reads R0/R1 at every Execute_IL, and only one of
        // them is the frame), a register that isn't a frame pointer fails this and yields "" — no garbage.
        if (stackFrame < _m.RamStart || stackFrame >= _m.RamEnd)
        {
            return string.Empty;
        }

        uint asm = Rd(stackFrame + _l.SF_CallAssm);
        if (asm < _m.RamStart || asm >= _m.RamEnd)
        {
            return string.Empty;
        }

        uint namePtr = Rd(asm + _l.ASM_Name);
        uint md = Rd(stackFrame + _l.SF_CallTarget);
        if (namePtr == 0 || md == 0)
        {
            return string.Empty;
        }

        string asmName = CStr(namePtr);
        string method = ResolveString(asm, Rh(md + _l.MD_Name));

        // A real method has a non-empty, printable assembly and method name. Garbage (a register that
        // wasn't a frame pointer but happened to land in RAM) fails this — so the call profiler is clean.
        if (asmName.Length == 0 || !Printable(asmName) || !Printable(method))
        {
            return string.Empty;
        }

        // After well-known resolution an empty name means a method whose name truly isn't in metadata
        // (or the string table wasn't supplied) — keep it readable rather than a dangling "asm!".
        return asmName + "!" + (method.Length == 0 ? "(internal call)" : method);
    }

    /// <summary>
    /// The managed call stack of the thread currently scheduled in <c>g_CLR_RT_ExecutionEngine</c>
    /// (<c>m_currentThread</c> @ +344), leaf → root. Sampling this uniformly mid-execution — not at
    /// <c>Execute_IL</c> entry, where the frame list is still shallow — yields a real flame graph.
    /// </summary>
    public IReadOnlyList<string> CurrentStack(uint executionEngineAddress)
    {
        uint thread = Rd(executionEngineAddress + _l.EE_CurrentThread);
        if (thread < _m.RamStart || thread >= _m.RamEnd)
        {
            return Array.Empty<string>();
        }

        return WalkFrames(Rd(thread + _l.TH_StackFrames + 8)); // CLR_RT_Thread.m_stackFrames.m_last (top frame)
    }

    /// <summary>
    /// The managed call stack of every live thread — those ready to run AND those parked (sleeping or
    /// blocked) — each leaf → root. Unlike <see cref="CurrentStack"/> (only the scheduled thread), this
    /// captures a thread sitting in Thread.Sleep or a blocking wait, so an idle / I-O-bound app reads as
    /// wall-clock time spent in those frames — the way dotTrace shows it — not as an empty profile.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>> AllThreadStacks(uint executionEngineAddress)
    {
        var stacks = new List<IReadOnlyList<string>>();

        // m_threadsReady / m_threadsWaiting — each a CLR_RT_DblLinkedList (m_first @ +0).
        foreach (uint listHead in new[] { executionEngineAddress + _l.EE_ThreadsReady, executionEngineAddress + _l.EE_ThreadsWaiting })
        {
            uint thread = Rd(listHead); // m_first
            for (int t = 0; t < 32; t++)
            {
                // The list is intrusive — its 12-byte head doubles as the end sentinel — so stop when the
                // link points back into the list struct (this also catches an empty list).
                if ((thread >= listHead && thread < listHead + 12) || thread < _m.RamStart || thread >= _m.RamEnd)
                {
                    break;
                }

                List<string> frames = WalkFrames(Rd(thread + _l.TH_StackFrames + 8)); // m_stackFrames.m_last
                if (frames.Count > 0)
                {
                    stacks.Add(frames);
                }

                thread = Rd(thread + _l.CLUSTER_Next); // CLR_RT_HeapBlock_Node.nextBlock — the next thread
            }
        }

        return stacks;
    }

    /// <summary>The managed call stack rooted at <paramref name="topFrame"/> (a CLR_RT_StackFrame), leaf → root.</summary>
    public IReadOnlyList<string> StackFrom(uint topFrame) => WalkFrames(topFrame);

    // Walks a frame chain from the top frame up via prevBlock (the caller link), resolving each method.
    // Bounded and RAM-checked, so it stops cleanly at the list sentinel or a non-frame value.
    private List<string> WalkFrames(uint topFrame)
    {
        var methods = new List<string>();
        for (uint node = topFrame; node >= _m.RamStart && node < _m.RamEnd && methods.Count < 64;)
        {
            string method = MethodAt(node);
            if (method.Length == 0)
            {
                break;
            }

            methods.Add(method);
            node = Rd(node + 8); // CLR_RT_HeapBlock_Node.prevBlock — the caller frame
        }

        return methods;
    }

    // ---- instance heap objects (arrays) -------------------------------

    /// <summary>Element count of a managed array object (its <c>CLR_RT_HeapBlock_Array</c> header).</summary>
    public uint ReadArrayLength(uint arrayObject) => Rd(arrayObject + _l.ARR_NumElems);

    /// <summary>Reads element <paramref name="index"/> of a managed <c>int[]</c> object.</summary>
    public int ReadArrayInt32(uint arrayObject, int index) => (int)Rd(arrayObject + _l.ARR_DataOff + (uint)index * 4);

    // ---- managed heap snapshot (dotMemory-style) ----------------------

    /// <summary>A per-kind tally inside a <see cref="HeapSnapshot"/>: live object count and total bytes.</summary>
    public readonly record struct HeapKind(int Count, long Bytes);

    /// <summary>
    /// A snapshot of the managed heap: bytes used vs free and the live objects broken down by kind
    /// (string / class instance / boxed value type / array / …), taken by walking every cluster's blocks.
    /// </summary>
    public sealed record HeapSnapshot(
        long TotalBytes,
        long UsedBytes,
        long FreeBytes,
        int BlockCount,
        int FreeBlockCount,
        IReadOnlyDictionary<string, HeapKind> ByKind)
    {
        /// <summary>What the heap gained since <paramref name="baseline"/> — i.e. what an operation allocated.</summary>
        public HeapSnapshotDelta Since(HeapSnapshot baseline)
        {
            var kinds = new Dictionary<string, HeapKind>();
            foreach (var (kind, here) in ByKind)
            {
                baseline.ByKind.TryGetValue(kind, out HeapKind was);
                int dc = here.Count - was.Count;
                long db = here.Bytes - was.Bytes;
                if (dc != 0 || db != 0)
                {
                    kinds[kind] = new HeapKind(dc, db);
                }
            }

            return new HeapSnapshotDelta(UsedBytes - baseline.UsedBytes, BlockCount - baseline.BlockCount, kinds);
        }
    }

    /// <summary>The change between two <see cref="HeapSnapshot"/>s — used bytes, block count, and per kind.</summary>
    public sealed record HeapSnapshotDelta(long UsedBytes, int BlockCount, IReadOnlyDictionary<string, HeapKind> ByKind);

    /// <summary>
    /// Walks the managed heap of the running CLR — every cluster's contiguous block run — and tallies
    /// used vs free bytes plus a per-kind object breakdown. <paramref name="executionEngineAddress"/> is
    /// <c>g_CLR_RT_ExecutionEngine</c> (its <c>m_heap</c> is the cluster list). Bounds-checked against the
    /// SRAM window and capped, so a corrupt link can never spin or read outside RAM.
    /// </summary>
    public HeapSnapshot CaptureHeap(uint executionEngineAddress)
    {
        uint ramLo = _m.RamStart, ramHi = _m.RamEnd; // the target's RAM window — no chip baked in here
        long total = 0, used = 0, free = 0;
        int blocks = 0, freeBlocks = 0;
        var byKind = new Dictionary<string, HeapKind>();

        uint cluster = Rd(executionEngineAddress + _l.EE_Heap); // m_heap.m_first
        for (int c = 0; c < 64 && cluster >= ramLo && cluster < ramHi; c++)
        {
            uint start = Rd(cluster + _l.CLUSTER_PayloadStart);
            uint end = Rd(cluster + _l.CLUSTER_PayloadEnd);
            if (start < ramLo || end <= start || end > ramHi)
            {
                break;
            }

            for (uint ptr = start; ptr < end;)
            {
                ushort sz = Rh(ptr + _l.HB_SizeField); // block size, in 12-byte heap blocks
                if (sz == 0)
                {
                    break; // malformed run — stop this cluster rather than spin forever
                }

                uint bytes = (uint)sz * _l.HB_Size;
                total += bytes;
                blocks++;
                if (Rb(ptr) == _l.DATATYPE_FreeBlock)
                {
                    free += bytes;
                    freeBlocks++;
                }
                else
                {
                    used += bytes;
                    string kind = KindOrType(ptr, Rb(ptr));
                    byKind.TryGetValue(kind, out HeapKind e);
                    byKind[kind] = new HeapKind(e.Count + 1, e.Bytes + bytes);
                }

                ptr += bytes;
            }

            uint next = Rd(cluster + _l.CLUSTER_Next);
            if (next == cluster)
            {
                break;
            }

            cluster = next;
        }

        return new HeapSnapshot(total, used, free, blocks, freeBlocks, byKind);
    }

    /// <summary>
    /// One live heap object: its address, a display label (managed type, or a string's value), byte size,
    /// the addresses it references, and its raw <c>dataType</c> (so a viewer can render arrays/strings).
    /// </summary>
    public readonly record struct HeapObject(uint Address, string Label, int Bytes, IReadOnlyList<uint> References, byte DataType);

    /// <summary>
    /// Walks the heap and returns every live object with its type and its outgoing object references —
    /// the reference graph. In nanoCLR an object's fields are themselves heap blocks, so a field is a
    /// reference exactly when its <c>dataType</c> is <c>DATATYPE_OBJECT</c>; no per-type metadata needed.
    /// Feed this to a V8 .heapsnapshot and a heap viewer computes retained sizes / dominators / retainers.
    /// </summary>
    public IReadOnlyList<HeapObject> CaptureObjectGraph(uint executionEngineAddress)
    {
        var objects = new List<HeapObject>();
        uint cluster = Rd(executionEngineAddress + _l.EE_Heap);
        for (int c = 0; c < 64 && cluster >= _m.RamStart && cluster < _m.RamEnd; c++)
        {
            uint start = Rd(cluster + _l.CLUSTER_PayloadStart);
            uint end = Rd(cluster + _l.CLUSTER_PayloadEnd);
            if (start < _m.RamStart || end <= start || end > _m.RamEnd)
            {
                break;
            }

            for (uint ptr = start; ptr < end;)
            {
                ushort sz = Rh(ptr + _l.HB_SizeField);
                if (sz == 0)
                {
                    break;
                }

                uint bytes = (uint)sz * _l.HB_Size;
                byte dt = Rb(ptr);
                if (dt != _l.DATATYPE_FreeBlock)
                {
                    var references = new List<uint>();
                    string label = KindOrType(ptr, dt);

                    if (dt == (byte)ClrDataType.Class || dt == (byte)ClrDataType.ValueType)
                    {
                        // Fields follow the 1-block header; an object-reference field has dataType OBJECT.
                        for (uint i = 1; i < sz; i++)
                        {
                            uint field = ptr + i * _l.HB_Size;
                            if (Rb(field) == (byte)ClrDataType.Object)
                            {
                                AddReference(references, Rd(field + _l.HB_Data));
                            }
                        }
                    }
                    else if (dt == (byte)ClrDataType.SzArray && Rb(ptr + 18) != 0)
                    {
                        // m_fReference @ +18: the elements are object references. Each is m_sizeOfElement
                        // bytes from the data offset (m_numOfElements @ +12, m_sizeOfElement @ +17).
                        uint count = Rd(ptr + _l.ARR_NumElems);
                        byte elementSize = Rb(ptr + _l.ARR_SizeElem);
                        for (uint i = 0; i < count && i < 4096 && elementSize >= 4; i++)
                        {
                            AddReference(references, Rd(ptr + _l.ARR_DataOff + (i * elementSize)));
                        }
                    }
                    else if (dt == (byte)ClrDataType.String)
                    {
                        // m_data.string holds a pointer to the UTF-8 value; show it (truncated) as the label.
                        string value = CStr(Rd(ptr + _l.HB_Data));
                        label = "\"" + (value.Length > 32 ? value.Substring(0, 32) + "…" : value) + "\"";
                    }

                    objects.Add(new HeapObject(ptr, label, (int)bytes, references, dt));
                }

                ptr += bytes;
            }

            uint next = Rd(cluster + _l.CLUSTER_Next);
            if (next == cluster)
            {
                break;
            }

            cluster = next;
        }

        return objects;
    }

    private void AddReference(List<uint> references, uint target)
    {
        if (target >= _m.RamStart && target < _m.RamEnd)
        {
            references.Add(target);
        }
    }

    /// <summary>Cumulative GC counters from <c>g_CLR_RT_GarbageCollector</c>: collections run, and the heap size/free at the last GC.</summary>
    public readonly record struct GcStats(uint Collections, uint TotalBytes, uint FreeBytes);

    /// <summary>Reads the GC counters (m_numberOfGarbageCollections @ +8, m_totalBytes @ +28, m_freeBytes @ +32).</summary>
    public GcStats ReadGcStats(uint garbageCollectorAddress)
        => new(Rd(garbageCollectorAddress + 8), Rd(garbageCollectorAddress + 28), Rd(garbageCollectorAddress + 32));

    // For an object block, the actual managed type name (e.g. "PioProgram"); for everything else, the
    // kind label. Falls back to the kind if the type can't be resolved.
    private string KindOrType(uint block, byte dataType)
    {
        if (dataType == (byte)ClrDataType.Class || dataType == (byte)ClrDataType.ValueType)
        {
            string type = TypeNameAt(block);
            if (type.Length != 0)
            {
                return type;
            }
        }

        return KindName(dataType);
    }

    // The managed type name of a heap object: its CLR_RT_TypeDef_Index (m_data.objectHeader.cls) packs an
    // assembly index (high 16 bits) and a TypeDef record index (low 16 bits); resolve the record's name.
    private string TypeNameAt(uint objectBlock)
    {
        uint typeDef = Rd(objectBlock + _l.HB_Data); // m_data.objectHeader.cls
        int assemblyIndex = (int)(typeDef >> 16);
        int typeIndex = (int)(typeDef & 0xFFFF);
        if (assemblyIndex <= 0)
        {
            return string.Empty;
        }

        uint asm = Rd(_typeSystem + _l.TS_Assemblies + (uint)(assemblyIndex - 1) * 4);
        if (asm < _m.RamStart || asm >= _m.RamEnd)
        {
            return string.Empty;
        }

        uint header = Rd(asm + _l.ASM_Header);
        uint sot = header + _l.SOT;
        uint typeDefTable = header + Rd(sot + (uint)_l.TBL_TypeDef * 4);
        uint stringHeap = header + Rd(sot + (uint)_l.TBL_Strings * 4);
        uint td = typeDefTable + (uint)typeIndex * _l.TD_Size;
        string name = CStr(stringHeap + Rh(td + _l.TD_Name));
        return Printable(name) ? name : string.Empty;
    }

    // Maps a CLR_RT_HeapBlock m_id.dataType to a human label for the heap breakdown.
    private static string KindName(byte dataType) => (ClrDataType)dataType switch
    {
        ClrDataType.String => "String",
        ClrDataType.Object => "Object",
        ClrDataType.Class => "Class",
        ClrDataType.ValueType => "ValueType",
        ClrDataType.SzArray => "Array",
        ClrDataType.CachedBlock => "Cached",
        ClrDataType.Assembly => "Assembly",
        ClrDataType.ArrayByRef => "ArrayByRef",
        ClrDataType.DelegateHead => "Delegate",
        ClrDataType.Thread => "Thread",
        ClrDataType.SubThread => "SubThread",
        ClrDataType.StackFrame => "StackFrame",
        ClrDataType.TimerHead => "Timer",
        _ => $"dt{dataType}",
    };
}

/// <summary>The nanoCLR <c>CLR_DataType</c> values the heap breakdown labels (a subset of the full enum).</summary>
internal enum ClrDataType : byte
{
    String = 15,
    Object = 16,
    Class = 17,
    ValueType = 18,
    SzArray = 19,
    FreeBlock = 24,
    CachedBlock = 25,
    Assembly = 26,
    ArrayByRef = 29,
    DelegateHead = 30,
    Thread = 34,
    SubThread = 35,
    StackFrame = 36,
    TimerHead = 37,
}
