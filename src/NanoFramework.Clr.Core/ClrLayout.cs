using System;

namespace NanoFramework.Clr;

/// <summary>
/// In-RAM struct offsets of a specific nanoCLR build, used to read managed state (e.g. a static
/// field) out of the emulator's memory. The values come from the firmware's DWARF
/// (<c>arm-none-eabi-gdb -batch nanoCLR.elf -ex 'ptype /o struct …'</c>) and are therefore tied to
/// the build — keep them next to the firmware. <see cref="Default"/> matches the vendored RP_PICO build.
/// </summary>
public sealed record ClrLayout
{
    // CLR_RT_TypeSystem (g_CLR_RT_TypeSystem)
    public uint TS_Assemblies { get; init; }       // m_assemblies[64]
    public uint TS_AssembliesMax { get; init; }    // m_assembliesMax

    // CLR_RT_Assembly
    public uint ASM_Header { get; init; }          // m_header (-> CLR_RECORD_ASSEMBLY in flash)
    public uint ASM_Name { get; init; }            // m_szName (const char*)
    public uint ASM_StaticFields { get; init; }    // m_pStaticFields (CLR_RT_HeapBlock[])
    public uint ASM_XrefFieldDef { get; init; }    // m_pCrossReference_FieldDef (CLR_RT_FieldDef_CrossReference[])

    // CLR_RT_HeapBlock
    public uint HB_Size { get; init; }             // sizeof(CLR_RT_HeapBlock)
    public uint HB_Data { get; init; }             // m_data (numeric value lives here)

    // CLR_RECORD_ASSEMBLY (.pe header)
    public uint SOT { get; init; }                 // startOfTables[16] (CLR_OFFSET_LONG, 4 bytes each)

    // metadata table indices
    public int TBL_TypeDef { get; init; }
    public int TBL_FieldDef { get; init; }
    public int TBL_Strings { get; init; }

    // CLR_RECORD_TYPEDEF
    public uint TD_Size { get; init; }
    public uint TD_Name { get; init; }             // CLR_STRING (offset into the string heap)
    public uint TD_SFieldsFirst { get; init; }     // first static FieldDef index
    public uint TD_SFieldsNum { get; init; }       // static field count (1 byte)
    public uint TD_IFieldsFirst { get; init; }     // first instance FieldDef index
    public uint TD_IFieldsNum { get; init; }       // instance field count (1 byte)

    // CLR_RECORD_FIELDDEF
    public uint FD_Size { get; init; }
    public uint FD_Name { get; init; }             // CLR_STRING

    // CLR_RECORD_METHODDEF
    public int TBL_MethodDef { get; init; }
    public uint MD_Size { get; init; }
    public uint MD_Name { get; init; }             // CLR_STRING

    // CLR_RT_StackFrame.m_call (CLR_RT_MethodDef_Instance)
    public uint SF_CallAssm { get; init; }         // m_call.m_assm (CLR_RT_Assembly*)
    public uint SF_CallTarget { get; init; }       // m_call.m_target (CLR_RECORD_METHODDEF*)

    // Instance object / array layout (object data is a CLR_RT_HeapBlock[]; arrays add a header)
    public uint OBJ_FieldsOff { get; init; }       // object pointer -> first instance field
    public uint ARR_NumElems { get; init; }        // CLR_RT_HeapBlock_Array.m_numOfElements
    public uint ARR_SizeElem { get; init; }        // .m_sizeOfElement
    public uint ARR_DataOff { get; init; }         // first element

    // CLR_RT_Assembly.m_pTablesSize[16] — per-table record counts.
    public uint ASM_TablesSize { get; init; }

    // Managed heap walk: g_CLR_RT_ExecutionEngine.m_heap is a CLR_RT_DblLinkedList of
    // CLR_RT_HeapCluster; each cluster's payload (m_payloadStart..m_payloadEnd) is a contiguous run
    // of CLR_RT_HeapBlock, every block sized (in 12-byte blocks) by its m_id.size field.
    public uint EE_Heap { get; init; }             // CLR_RT_ExecutionEngine.m_heap (DblLinkedList.m_first)
    public uint CLUSTER_Next { get; init; }        // CLR_RT_HeapBlock_Node.nextBlock (cluster list link)
    public uint CLUSTER_PayloadStart { get; init; }// CLR_RT_HeapCluster.m_payloadStart
    public uint CLUSTER_PayloadEnd { get; init; }  // CLR_RT_HeapCluster.m_payloadEnd
    public uint HB_SizeField { get; init; }        // CLR_RT_HeapBlock.m_id.size (block count)
    public byte DATATYPE_FreeBlock { get; init; }  // m_id.dataType marking a free block

    // CLR_RT_ExecutionEngine threads + CLR_RT_Thread — for the call-stack sampler.
    public uint EE_CurrentThread { get; init; }    // m_currentThread
    public uint EE_ThreadsReady { get; init; }     // m_threadsReady (DblLinkedList)
    public uint EE_ThreadsWaiting { get; init; }   // m_threadsWaiting (DblLinkedList)
    public uint TH_StackFrames { get; init; }      // CLR_RT_Thread.m_stackFrames (DblLinkedList)

    /// <summary>Offsets for the vendored RP_PICO (RP2040) nanoCLR build.</summary>
    public static ClrLayout Default { get; } = new()
    {
        TS_Assemblies = 0,
        TS_AssembliesMax = 256,
        ASM_Header = 20,
        ASM_Name = 24,
        ASM_TablesSize = 32,
        ASM_StaticFields = 96,
        ASM_XrefFieldDef = 128,
        HB_Size = 12,
        HB_Data = 4,
        SOT = 40,
        TBL_TypeDef = 4,
        TBL_FieldDef = 5,
        TBL_Strings = 11,
        TD_Size = 24,
        TD_Name = 0,
        TD_SFieldsFirst = 16,
        TD_SFieldsNum = 20,
        TD_IFieldsFirst = 18,
        TD_IFieldsNum = 21,
        FD_Size = 8,
        FD_Name = 0,
        TBL_MethodDef = 6,
        MD_Size = 16,
        MD_Name = 0,
        SF_CallAssm = 44,
        SF_CallTarget = 48,
        OBJ_FieldsOff = 12,
        ARR_NumElems = 12,
        ARR_SizeElem = 17,
        ARR_DataOff = 20,
        EE_Heap = 256,
        CLUSTER_Next = 4,
        CLUSTER_PayloadStart = 24,
        CLUSTER_PayloadEnd = 28,
        HB_SizeField = 2,
        DATATYPE_FreeBlock = 24,
        EE_CurrentThread = 344,
        EE_ThreadsReady = 304,
        EE_ThreadsWaiting = 316,
        TH_StackFrames = 336,
    };

    /// <summary>
    /// Builds a layout from a firmware manifest's derived struct offsets, falling back to
    /// <see cref="Default"/> for any field the manifest doesn't carry. <paramref name="resolve"/> returns
    /// a field's offset by name (the <c>"layout"</c> entries from <c>nfprof manifest</c>) or null. This is
    /// what keeps the profiler version-agnostic: the offsets come from the actual build, not hardcoded.
    /// </summary>
    public static ClrLayout FromManifest(Func<string, uint?> resolve)
    {
        ClrLayout d = Default;
        uint U(string field, uint fallback) => resolve(field) ?? fallback;
        return d with
        {
            TS_Assemblies = U(nameof(TS_Assemblies), d.TS_Assemblies),
            TS_AssembliesMax = U(nameof(TS_AssembliesMax), d.TS_AssembliesMax),
            ASM_Header = U(nameof(ASM_Header), d.ASM_Header),
            ASM_Name = U(nameof(ASM_Name), d.ASM_Name),
            ASM_StaticFields = U(nameof(ASM_StaticFields), d.ASM_StaticFields),
            ASM_XrefFieldDef = U(nameof(ASM_XrefFieldDef), d.ASM_XrefFieldDef),
            ASM_TablesSize = U(nameof(ASM_TablesSize), d.ASM_TablesSize),
            HB_Size = U(nameof(HB_Size), d.HB_Size),
            HB_Data = U(nameof(HB_Data), d.HB_Data),
            SOT = U(nameof(SOT), d.SOT),
            TD_Name = U(nameof(TD_Name), d.TD_Name),
            FD_Name = U(nameof(FD_Name), d.FD_Name),
            MD_Name = U(nameof(MD_Name), d.MD_Name),
            SF_CallAssm = U(nameof(SF_CallAssm), d.SF_CallAssm),
            SF_CallTarget = U(nameof(SF_CallTarget), d.SF_CallTarget),
            ARR_NumElems = U(nameof(ARR_NumElems), d.ARR_NumElems),
            ARR_SizeElem = U(nameof(ARR_SizeElem), d.ARR_SizeElem),
            EE_Heap = U(nameof(EE_Heap), d.EE_Heap),
            CLUSTER_PayloadStart = U(nameof(CLUSTER_PayloadStart), d.CLUSTER_PayloadStart),
            CLUSTER_PayloadEnd = U(nameof(CLUSTER_PayloadEnd), d.CLUSTER_PayloadEnd),
            EE_CurrentThread = U(nameof(EE_CurrentThread), d.EE_CurrentThread),
            EE_ThreadsReady = U(nameof(EE_ThreadsReady), d.EE_ThreadsReady),
            EE_ThreadsWaiting = U(nameof(EE_ThreadsWaiting), d.EE_ThreadsWaiting),
            TH_StackFrames = U(nameof(TH_StackFrames), d.TH_StackFrames),
        };
    }
}
