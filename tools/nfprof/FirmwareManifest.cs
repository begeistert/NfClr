using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NanoFramework.Clr.Tool;

/// <summary>
/// Generates <c>firmware.manifest.json</c> (symbol name → address) by reading the nanoCLR ELF directly —
/// no external <c>nm</c>, no Python. The profiler needs these addresses to find the CLR globals and the
/// well-known string table in the emulated firmware's memory; deriving them from the ELF means they can
/// never silently drift out of sync with the firmware build.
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
        // The global "well-known" string table: shared method/type names (e.g. "Sleep") live here, not in
        // an assembly's own string heap, so the profiler needs these to name InternalCall frames.
        ("c_CLR_StringTable_Data", @"c_CLR_StringTable_Data$"),
        ("c_CLR_StringTable_Lookup", @"c_CLR_StringTable_Lookup$"),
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

        List<ElfSymbol> symbols;
        try
        {
            symbols = ReadSymbols(File.ReadAllBytes(elfPath));
        }
        catch (Exception ex)
        {
            error.WriteLine($"could not read ELF symbols: {ex.Message}");
            return 1;
        }

        var resolved = new Dictionary<string, string>();
        foreach ((string name, string pattern) in Wanted)
        {
            var rx = new Regex(pattern);
            ElfSymbol? hit = Find(symbols, s => rx.IsMatch(s.Name));
            if (hit is { } s)
            {
                resolved[name] = "0x" + s.Value.ToString("x");
            }
            else
            {
                error.WriteLine($"WARNING: symbol for '{name}' not found");
            }
        }

        // c_CLR_StringTable_Size is a compile-time constant (no readable symbol) but equals the lookup
        // table's element count — one u16 per well-known string — so derive it from that symbol's byte size.
        ElfSymbol? lookup = Find(symbols, s => Regex.IsMatch(s.Name, @"c_CLR_StringTable_Lookup$"));
        if (lookup is { Size: > 0 } l)
        {
            resolved["c_CLR_StringTable_Size"] = "0x" + (l.Size / 2).ToString("x");
        }
        else
        {
            error.WriteLine("WARNING: c_CLR_StringTable_Lookup size not found — well-known names won't resolve");
        }

        string json = JsonSerializer.Serialize(new { symbols = resolved }, new JsonSerializerOptions { WriteIndented = true });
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

    private static ElfSymbol? Find(List<ElfSymbol> symbols, Func<ElfSymbol, bool> match)
    {
        foreach (ElfSymbol s in symbols)
        {
            if (match(s))
            {
                return s;
            }
        }

        return null;
    }

    private readonly record struct ElfSymbol(string Name, uint Value, uint Size);

    // Minimal ELF32 little-endian symbol-table reader (enough for an ARM nanoCLR image).
    private static List<ElfSymbol> ReadSymbols(byte[] elf)
    {
        if (elf.Length < 0x34 || elf[0] != 0x7F || elf[1] != (byte)'E' || elf[2] != (byte)'L' || elf[3] != (byte)'F')
        {
            throw new InvalidDataException("not an ELF file");
        }

        if (elf[4] != 1 || elf[5] != 1)
        {
            throw new InvalidDataException("expected a little-endian ELF32 image");
        }

        uint U32(int o) => BitConverter.ToUInt32(elf, o);
        ushort U16(int o) => BitConverter.ToUInt16(elf, o);

        uint shoff = U32(0x20);          // e_shoff
        ushort shentsize = U16(0x2E);    // e_shentsize
        ushort shnum = U16(0x30);        // e_shnum

        var result = new List<ElfSymbol>();
        for (int i = 0; i < shnum; i++)
        {
            int sh = (int)shoff + (i * shentsize);
            if (U32(sh + 4) != 2)        // sh_type == SHT_SYMTAB
            {
                continue;
            }

            uint symOff = U32(sh + 0x10);    // sh_offset
            uint symSize = U32(sh + 0x14);   // sh_size
            uint strIndex = U32(sh + 0x18);  // sh_link → the string-table section
            uint entSize = U32(sh + 0x24);   // sh_entsize
            if (entSize == 0)
            {
                entSize = 16;
            }

            uint strOff = U32((int)(shoff + (strIndex * shentsize)) + 0x10);

            for (uint o = 0; o + entSize <= symSize; o += entSize)
            {
                int s = (int)(symOff + o);
                uint nameIdx = U32(s);       // st_name (offset into the string table)
                if (nameIdx == 0)
                {
                    continue;
                }

                string name = ReadCStr(elf, (int)(strOff + nameIdx));
                if (name.Length > 0)
                {
                    result.Add(new ElfSymbol(name, U32(s + 4) /*st_value*/, U32(s + 8) /*st_size*/));
                }
            }
        }

        return result;
    }

    private static string ReadCStr(byte[] data, int offset)
    {
        int end = offset;
        while (end < data.Length && data[end] != 0)
        {
            end++;
        }

        return Encoding.ASCII.GetString(data, offset, end - offset);
    }
}
