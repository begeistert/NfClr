using NanoFramework.Clr.Tool;

// nfprof — profile a deployed .NET nanoFramework app on the emulator. All logic lives in NfprofCli
// (so it is testable); this is just the process entry point.
return NfprofCli.Run(args, Console.Out, Console.Error);
