using NanoFramework.Clr.Profiling;
using RP2040Sharp.NanoFramework.TestKit;

namespace NanoFramework.Clr.Tool;

/// <summary>
/// The nfprof command line, factored out of <c>Program</c> so it is testable (output and errors go to
/// the writers passed in, never to the process console directly). The composition root: it is the one
/// place that wires a concrete chip adapter (the per-chip test kit) into the chip-agnostic profiler.
/// </summary>
public static class NfprofCli
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Usage(output);
            return 0;
        }

        string verb = args[0];
        Dictionary<string, string> flags = ParseFlags(args, 1);
        string? Get(string name) => flags.TryGetValue(name, out string? v) ? v : null;

        if (verb == "manifest")
        {
            string? elf = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : Get("elf");
            return FirmwareManifest.Generate(elf, Get("out"), output, error);
        }

        if (verb is not ("memory" or "calls"))
        {
            error.WriteLine($"unknown command '{verb}'. Try: nfprof memory|calls|manifest …");
            return 2;
        }

        string? firmwareDir = Get("firmware");
        if (firmwareDir is null)
        {
            error.WriteLine("requires --firmware <dir>.");
            Usage(output);
            return 2;
        }

        string target = Get("target") ?? "rp2040";
        if (target != "rp2040")
        {
            error.WriteLine($"target '{target}' is not supported yet (only rp2040).");
            return 2;
        }

        string format = (Get("format") ?? "markdown").ToLowerInvariant();
        if (format is not ("markdown" or "md" or "json" or "speedscope" or "heapsnapshot"))
        {
            error.WriteLine($"unknown format '{format}' (markdown|json|speedscope|heapsnapshot).");
            return 2;
        }

        try
        {
            var firmware = NanoFirmware.FromDirectory(firmwareDir);
            NanoApp app = LoadApp(Get("deployment"), Get("app-dir"), Get("app-name"));
            using var harness = NanoClrHarness.Boot(firmware, app);

            string? until = Get("until");
            ProfileReport report = verb == "calls"
                ? ProfileCalls(harness, Get("title"), until, Get("instructions"), error)
                : ProfileMemory(harness, Get("from"), until, flags.ContainsKey("diff"), Get("title"), error);

            if (int.TryParse(Get("top"), out int top))
            {
                report.Top = top;
            }

            if (!harness.Session.Clr.LooksValid())
            {
                error.WriteLine("warning: the CLR doesn't look readable here (mscorlib not found) — the "
                    + "firmware manifest addresses may not match this build, or it didn't run far enough.");
            }

            string rendered = format switch
            {
                "json" => report.ToJson(),
                "speedscope" => report.Calls is not null
                    ? Speedscope.FromCallProfile(report.Calls)
                    : throw new ArgumentException("speedscope needs a call profile — use the 'calls' command."),
                "heapsnapshot" => V8HeapSnapshot.From(harness.Session.CaptureObjectGraph()),
                _ => report.ToMarkdown(),
            };

            string? outFile = Get("out");
            if (outFile is not null)
            {
                File.WriteAllText(outFile, rendered);
                error.WriteLine($"wrote {outFile}");
            }
            else
            {
                output.WriteLine(rendered);
            }

            return 0;
        }
        catch (Exception ex)
        {
            error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static ProfileReport ProfileMemory(NanoClrHarness harness, string? from, string? until, bool diff, string? title, TextWriter error)
    {
        // Optional baseline point: run there first, so a --diff measures from --from to --until (else from boot).
        if (from is not null && !harness.RunUntilNativeCall(from))
        {
            error.WriteLine($"warning: never reached baseline symbol '{from}'.");
        }

        if (diff)
        {
            return Profiler.MeasureAllocation(
                harness.Session,
                title ?? $"Allocated reaching {until ?? "boot"}",
                () =>
                {
                    if (until is not null && !harness.RunUntilNativeCall(until))
                    {
                        error.WriteLine($"warning: never reached native symbol '{until}'.");
                    }
                });
        }

        if (until is not null && !harness.RunUntilNativeCall(until))
        {
            error.WriteLine($"warning: never reached native symbol '{until}'; snapshotting anyway.");
        }

        return Profiler.Heap(harness.Session, title ?? $"Managed heap @ {until ?? "boot"}");
    }

    private static ProfileReport ProfileCalls(NanoClrHarness harness, string? title, string? until, string? instructions, TextWriter error)
    {
        // Run past boot into managed code first (the first tens of millions of instructions are native
        // boot, with no Execute_IL to count) — then profile the next window of method calls.
        if (until is not null && !harness.RunUntilNativeCall(until))
        {
            error.WriteLine($"warning: never reached native symbol '{until}'.");
        }

        long budget = long.TryParse(instructions, out long n) ? n : 50_000_000;
        long start = harness.InstructionCount;
        return Profiler.Calls(
            harness.Session,
            title ?? $"Calls over {budget} instructions after {until ?? "boot"}",
            () => harness.InstructionCount - start >= budget);
    }

    private static NanoApp LoadApp(string? deployment, string? appDir, string? appName)
    {
        if (deployment is not null)
        {
            return NanoApp.FromDeployment(File.ReadAllBytes(deployment));
        }

        if (appDir is not null && appName is not null)
        {
            return NanoApp.FromPeDirectory(appDir, appName);
        }

        throw new ArgumentException("provide --deployment <file>, or --app-dir <dir> with --app-name <name>.");
    }

    private static Dictionary<string, string> ParseFlags(string[] args, int start)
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

    private static void Usage(TextWriter w) => w.WriteLine(
        """
        nfprof — profile a deployed .NET nanoFramework app on the emulator.

        Usage:
          nfprof memory --firmware <dir> (--deployment <file> | --app-dir <dir> --app-name <name>) [options]
          nfprof calls  --firmware <dir> (--deployment <file> | --app-dir <dir> --app-name <name>) [options]

        Commands:
          memory   managed-heap snapshot (add --diff with --until for what an operation allocated)
          calls    per-method call profile over --instructions of execution

        Options:
          --firmware <dir>     dir with nanoBooter*.bin, nanoCLR*.bin, firmware.manifest.json
          --deployment <file>  the deployment image (concatenated .pe), e.g. deployment.bin
          --app-dir <dir>      directory of .pe assemblies (alternative to --deployment)
          --app-name <name>    the app assembly name (with --app-dir)
          --until <symbol>     run until managed code crosses into this native symbol
          --diff               (memory) report what was allocated reaching --until, not the full heap
          --instructions <n>   (calls) how many instructions to profile (default 50000000)
          --format <fmt>       markdown (default) | json | speedscope (calls only)
          --out <file>         write to a file instead of stdout
          --target <chip>      rp2040 (default)
          --title <text>       report title
        """);
}
