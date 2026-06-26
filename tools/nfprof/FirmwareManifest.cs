using System.Text.Json;
using System.Text.RegularExpressions;

namespace NanoFramework.Clr.Tool;

/// <summary>
/// Generates <c>firmware.manifest.json</c> from a nanoCLR ELF directly — no external <c>nm</c>, no
/// Python. It carries the symbol addresses the profiler needs <em>and</em> the nanoCLR struct field
/// offsets (read from DWARF), so the layout is derived from the firmware build rather than hardcoded —
/// the profiler stays version-agnostic and the manifest can never silently drift out of sync.
/// </summary>
internal static class FirmwareManifest
{
    // Friendly manifest name → regex matching its (possibly C++-mangled) symbol in the ELF symbol table.
    private static readonly (string Name, string Pattern)[] Wanted =
    {
        ("g_CLR_RT_TypeSystem", @"\bg_CLR_RT_TypeSystem$"),
        ("g_CLR_RT_ExecutionEngine", @"\bg_CLR_RT_ExecutionEngine$"),
        ("g_CLR_RT_GarbageCollector", @"\bg_CLR_RT_GarbageCollector$"),
        ("Execute_IL", @"CLR_RT_Thread\d+Execute_IL"),
        ("NativeAddProgram", @"Library_.*PioBlock\d+NativeAddProgram.*STATIC"),
        ("c_CLR_StringTable_Data", @"c_CLR_StringTable_Data$"),
        ("c_CLR_StringTable_Lookup", @"c_CLR_StringTable_Lookup$"),
    };

    // ClrLayout field → DWARF struct path(s). A single path is "Struct.member" (or "Struct" for a byte
    // size); multiple paths are nested members whose offsets are summed (e.g. m_call.m_assm).
    private static readonly (string Field, string[] Path)[] LayoutFields =
    {
        ("TS_Assemblies", new[] { "CLR_RT_TypeSystem.m_assemblies" }),
        ("TS_AssembliesMax", new[] { "CLR_RT_TypeSystem.m_assembliesMax" }),
        ("ASM_Header", new[] { "CLR_RT_Assembly.m_header" }),
        ("ASM_Name", new[] { "CLR_RT_Assembly.m_szName" }),
        ("ASM_StaticFields", new[] { "CLR_RT_Assembly.m_pStaticFields" }),
        ("ASM_XrefFieldDef", new[] { "CLR_RT_Assembly.m_pCrossReference_FieldDef" }),
        ("ASM_TablesSize", new[] { "CLR_RT_Assembly.m_pTablesSize" }),
        ("HB_Size", new[] { "CLR_RT_HeapBlock" }),
        ("HB_Data", new[] { "CLR_RT_HeapBlock.m_data" }),
        ("EE_Heap", new[] { "CLR_RT_ExecutionEngine.m_heap" }),
        ("EE_CurrentThread", new[] { "CLR_RT_ExecutionEngine.m_currentThread" }),
        ("EE_ThreadsReady", new[] { "CLR_RT_ExecutionEngine.m_threadsReady" }),
        ("EE_ThreadsWaiting", new[] { "CLR_RT_ExecutionEngine.m_threadsWaiting" }),
        ("TH_StackFrames", new[] { "CLR_RT_Thread.m_stackFrames" }),
        ("SF_CallAssm", new[] { "CLR_RT_StackFrame.m_call", "CLR_RT_MethodDef_Instance.m_assm" }),
        ("SF_CallTarget", new[] { "CLR_RT_StackFrame.m_call", "CLR_RT_MethodDef_Instance.m_target" }),
        ("ARR_NumElems", new[] { "CLR_RT_HeapBlock_Array.m_numOfElements" }),
        ("ARR_SizeElem", new[] { "CLR_RT_HeapBlock_Array.m_sizeOfElement" }),
        ("CLUSTER_PayloadStart", new[] { "CLR_RT_HeapCluster.m_payloadStart" }),
        ("CLUSTER_PayloadEnd", new[] { "CLR_RT_HeapCluster.m_payloadEnd" }),
        ("TD_Name", new[] { "CLR_RECORD_TYPEDEF.name" }),
        ("FD_Name", new[] { "CLR_RECORD_FIELDDEF.name" }),
        ("MD_Name", new[] { "CLR_RECORD_METHODDEF.name" }),
        ("SOT", new[] { "CLR_RECORD_ASSEMBLY.startOfTables" }),
    };

    public static int Generate(string? elfPath, string? outPath, TextWriter output, TextWriter error)
    {
        if (elfPath is null)
        {
            error.WriteLine("usage: nfprof manifest <nanoCLR.elf> [--out <file>]");
            return 2;
        }

        if (!File.Exists(elfPath))
        {
            error.WriteLine($"ELF not found: {elfPath}");
            return 2;
        }

        ElfImage elf;
        try
        {
            elf = new ElfImage(File.ReadAllBytes(elfPath));
        }
        catch (Exception ex)
        {
            error.WriteLine($"could not read ELF: {ex.Message}");
            return 1;
        }

        List<ElfImage.Symbol> symbols = elf.Symbols().ToList();
        var resolved = new Dictionary<string, string>();
        foreach ((string name, string pattern) in Wanted)
        {
            var rx = new Regex(pattern);
            ElfImage.Symbol? hit = null;
            foreach (ElfImage.Symbol s in symbols)
            {
                if (rx.IsMatch(s.Name))
                {
                    hit = s;
                    break;
                }
            }

            if (hit is { } sym)
            {
                resolved[name] = "0x" + sym.Value.ToString("x");
            }
            else
            {
                error.WriteLine($"WARNING: symbol for '{name}' not found");
            }
        }

        // c_CLR_StringTable_Size is a compile-time constant (no readable symbol) but equals the lookup
        // table's element count — one u16 per well-known string — so derive it from that symbol's byte size.
        foreach (ElfImage.Symbol s in symbols)
        {
            if (Regex.IsMatch(s.Name, @"c_CLR_StringTable_Lookup$") && s.Size > 0)
            {
                resolved["c_CLR_StringTable_Size"] = "0x" + (s.Size / 2).ToString("x");
                break;
            }
        }

        // Struct field offsets, read from DWARF, so the in-memory layout is derived from the build rather
        // than hardcoded. Each ClrLayout field maps to a DWARF path (nested members are summed).
        Dictionary<string, int> dwarf = DwarfStructs.ReadLayouts(elf);
        var layout = new Dictionary<string, string>();
        foreach ((string field, string[] path) in LayoutFields)
        {
            int sum = 0;
            bool ok = true;
            foreach (string part in path)
            {
                if (dwarf.TryGetValue(part, out int v))
                {
                    sum += v;
                }
                else
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                layout[field] = "0x" + sum.ToString("x");
            }
            else
            {
                error.WriteLine($"WARNING: layout '{field}' ({string.Join(" + ", path)}) not found in DWARF");
            }
        }

        string json = JsonSerializer.Serialize(
            new { symbols = resolved, layout },
            new JsonSerializerOptions { WriteIndented = true });
        if (outPath is not null)
        {
            File.WriteAllText(outPath, json + "\n");
            output.WriteLine($"wrote {resolved.Count} symbols to {outPath}");
        }
        else
        {
            output.WriteLine(json);
        }

        return 0;
    }
}
