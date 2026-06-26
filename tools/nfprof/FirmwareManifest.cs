using System.Text.Json;
using NanoFramework.Clr;

namespace NanoFramework.Clr.Tool;

// `nfprof manifest <elf>`: dumps the firmware descriptor (symbols + layout + native checksums), all
// derived from the ELF, as JSON. The derivation itself lives in Core (FirmwareElf), shared with the test kit.
internal static class FirmwareManifest
{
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
            d = FirmwareElf.Read(
                File.ReadAllBytes(elfPath),
                ("NativeAddProgram", "PioBlock.NativeAddProgram"),
                ("PioBlock.NativeAddProgram", "PioBlock.NativeAddProgram"));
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
