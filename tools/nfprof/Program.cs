using NanoFramework.Clr.Profiling;
using RP2040Sharp.NanoFramework.TestKit;

// nfprof — profile a deployed .NET nanoFramework app on the emulator and emit a report.
//   nfprof memory --firmware <dir> --deployment <file> [--until <symbol>] [--format markdown|json] [--out <file>]

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Usage();
    return 0;
}

string verb = args[0];
Dictionary<string, string> flags = ParseFlags(args, 1);
string? Get(string name) => flags.TryGetValue(name, out string? v) ? v : null;

if (verb != "memory")
{
    Console.Error.WriteLine($"unknown command '{verb}'. Try: nfprof memory ...");
    return 2;
}

string? firmwareDir = Get("firmware");
string? deployment = Get("deployment");
if (firmwareDir is null || deployment is null)
{
    Console.Error.WriteLine("memory requires --firmware <dir> and --deployment <file>.");
    Usage();
    return 2;
}

string target = Get("target") ?? "rp2040";
if (target != "rp2040")
{
    Console.Error.WriteLine($"target '{target}' is not supported yet (only rp2040).");
    return 2;
}

// Compose the chip-agnostic core with the concrete RP2040 adapter — this is the only place they meet.
var firmware = NanoFirmware.FromDirectory(firmwareDir);
var app = NanoApp.FromDeployment(File.ReadAllBytes(deployment));
using var harness = NanoClrHarness.Boot(firmware, app);

string? until = Get("until");
if (until is not null && !harness.RunUntilNativeCall(until))
{
    Console.Error.WriteLine($"warning: never reached native symbol '{until}'; snapshotting anyway.");
}

string title = Get("title") ?? $"Managed heap @ {until ?? "boot"} ({target})";
ProfileReport report = Profiler.Heap(harness.Session, title);

string format = (Get("format") ?? "markdown").ToLowerInvariant();
string output = format switch
{
    "json" => report.ToJson(),
    "markdown" or "md" => report.ToMarkdown(),
    _ => null!,
};

if (output is null)
{
    Console.Error.WriteLine($"unknown format '{format}' (markdown|json).");
    return 2;
}

string? outFile = Get("out");
if (outFile is not null)
{
    File.WriteAllText(outFile, output);
    Console.Error.WriteLine($"wrote {outFile}");
}
else
{
    Console.WriteLine(output);
}

return 0;

static Dictionary<string, string> ParseFlags(string[] args, int start)
{
    var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (int i = start; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--"))
        {
            continue;
        }

        string key = args[i][2..];
        string value = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "true";
        flags[key] = value;
    }

    return flags;
}

static void Usage() => Console.WriteLine(
    """
    nfprof — profile a deployed .NET nanoFramework app on the emulator.

    Usage:
      nfprof memory --firmware <dir> --deployment <file> [options]

    Options:
      --firmware <dir>     directory with nanoBooter*.bin, nanoCLR*.bin, firmware.manifest.json
      --deployment <file>  the deployment image (concatenated .pe), e.g. deployment.bin
      --until <symbol>     run until managed code crosses into this native symbol before snapshotting
      --format <fmt>       markdown (default) | json
      --out <file>         write to a file instead of stdout
      --target <chip>      rp2040 (default)
      --title <text>       report title
    """);
