using System.Text.Json;
using NanoFramework.Clr;

namespace NanoFramework.Clr.Tool;

// `nfprof manifest <elf>`: dumps the firmware descriptor (symbols + layout + native checksums), all
// derived from the ELF, as JSON. The derivation itself lives in Core (FirmwareElf), shared with the test kit.
internal static class FirmwareManifest
{
    private static readonly (string Name, string Pattern)[] Wanted =
    {
        ("g_CLR_RT_TypeSystem", @"\bg_CLR_RT_TypeSystem$"),
        ("g_CLR_RT_ExecutionEngine", @"\bg_CLR_RT_ExecutionEngine$"),
        ("g_CLR_RT_GarbageCollector", @"\bg_CLR_RT_GarbageCollector$"),
        ("Execute_IL", @"CLR_RT_Thread\d+Execute_IL"),
        ("NativeAddProgram", @"Library_.*PioBlock\d+NativeAddProgram.*STATIC"),
        ("PioBlock.NativeAddProgram", @"Library_.*PioBlock\d+NativeAddProgram.*STATIC"),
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

        FirmwareDescriptor d;
        try
        {
            d = FirmwareElf.Read(File.ReadAllBytes(elfPath), Wanted);
        }
        catch (Exception ex)
        {
            error.WriteLine($"could not read ELF: {ex.Message}");
            return 1;
        }

        static Dictionary<string, string> Hex(IReadOnlyDictionary<string, uint> m) =>
            m.ToDictionary(k => k.Key, v => "0x" + v.Value.ToString("x"));

        string json = JsonSerializer.Serialize(
            new { symbols = Hex(d.Symbols), layout = Hex(d.Layout), nativeChecksums = Hex(d.NativeChecksums) },
            new JsonSerializerOptions { WriteIndented = true });

        if (outPath is not null)
        {
            File.WriteAllText(outPath, json + "\n");
            output.WriteLine($"wrote {d.Symbols.Count} symbols to {outPath}");
        }
        else
        {
            output.WriteLine(json);
        }

        return 0;
    }
}
