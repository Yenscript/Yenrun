using Yenrun.Core;

namespace Yenrun.Cli;

public static class Program
{
    private const long DefaultFuel = 1_000_000;
    private const int DefaultMaxMemoryMiB = 64;

    private const string Usage = """
yenrun - test host for Yenscript WebAssembly modules (MIT)

Usage:
  yenrun run <program.wasm> [--fuel N] [--max-memory-mib N] [-- program-args...]
  yenrun pack <program.wasm> [-o <output>] [--host <yenrun-executable>] [--fuel N] [--max-memory-mib N]
  yenrun info <file.wasm | packed-executable>
  yenrun --version
  yenrun --help

run   instantiate the module once, link env.console_print/warning/error/read/beep/colors,
      invoke _start and exit with 0 on success or 1 on a trap/error.
pack  append the wasm module to a self-contained yenrun executable so the
      result runs the module when executed. Stages are printed to stderr.
      --fuel/--max-memory-mib bake resource defaults into the executable;
      the packed host reads YENRUN_FUEL and YENRUN_MAX_MEMORY_MIB from the
      environment, which override the baked values, defaulting to 1000000
      and 64 when neither is set.
info  print whether a file carries an embedded module and its size.
""";

    public static int Main(string[] args)
    {
        try
        {
            var self = Environment.ProcessPath;
            if (self is not null && File.Exists(self))
            {
                var packed = Payload.tryReadPackedFromFile(self);

                if (packed is not null)
                    return Execute(
                        packed.Wasm,
                        ReadEnvironmentLong("YENRUN_FUEL", packed.Fuel > 0 ? packed.Fuel : DefaultFuel),
                        ReadEnvironmentInt(
                            "YENRUN_MAX_MEMORY_MIB",
                            packed.MaxMemoryMiB > 0 ? (int)packed.MaxMemoryMiB : DefaultMaxMemoryMiB),
                        args);
            }

            return RunCommand(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("yenrun: " + error.Message);
            return 1;
        }
    }

    private static int RunCommand(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        return args[0] switch
        {
            "--help" or "-h" or "help" => ShowHelp(),
            "--version" or "version" => ShowVersion(),
            "run" => RunModule(args[1..]),
            "pack" => PackModule(args[1..]),
            "info" => ShowInfo(args[1..]),
            _ => UnknownCommand(args[0])
        };
    }

    private static int ShowHelp()
    {
        Console.WriteLine(Usage);
        return 0;
    }

    private static int ShowVersion()
    {
        var version = typeof(Program).Assembly.GetName().Version;
        Console.WriteLine("yenrun " + (version is null ? "0.1.0" : version.ToString(3)));
        return 0;
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine("yenrun: unknown command '" + command + "'");
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private static int RunModule(string[] args)
    {
        if (args.Length == 0)
            throw new ArgumentException("run requires a .wasm file");

        var file = args[0];
        var fuel = DefaultFuel;
        var maxMemory = DefaultMaxMemoryMiB;
        var programArgs = new List<string>();

        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--fuel":
                    fuel = ParseLong("--fuel", NextValue(args, ref index));
                    break;
                case "--max-memory-mib":
                    maxMemory = ParseInt("--max-memory-mib", NextValue(args, ref index));
                    break;
                case "--":
                    programArgs.AddRange(args[(index + 1)..]);
                    index = args.Length;
                    break;
                default:
                    throw new ArgumentException("unknown option '" + args[index] + "'");
            }
        }

        return Execute(File.ReadAllBytes(file), fuel, maxMemory, programArgs.ToArray());
    }

    private static void PackStage(int number, string name)
    {
        Console.Error.WriteLine($"[{number}/6] {name}");
    }

    private static int PackModule(string[] args)
    {
        if (args.Length == 0)
            throw new ArgumentException("pack requires a .wasm file");

        var input = args[0];
        string? output = null;
        string? hostOverride = null;
        long fuel = 0;
        long maxMemory = 0;

        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "-o" or "--out":
                    output = NextValue(args, ref index);
                    break;
                case "--host":
                    hostOverride = NextValue(args, ref index);
                    break;
                case "--fuel":
                    fuel = ParseLong("--fuel", NextValue(args, ref index));
                    break;
                case "--max-memory-mib":
                    maxMemory = ParseInt("--max-memory-mib", NextValue(args, ref index));
                    break;
                default:
                    throw new ArgumentException("unknown option '" + args[index] + "'");
            }
        }

        PackStage(1, "read wasm module");
        var wasm = File.ReadAllBytes(input);

        PackStage(2, "validate wasm module");
        if (!Payload.isWasm(wasm))
            throw new ArgumentException("not a core WebAssembly module: " + input);

        PackStage(3, "resolve host executable");
        var hostPath = ResolveHostExecutable(hostOverride);

        PackStage(4, "read host executable");
        var hostBytes = File.ReadAllBytes(hostPath);

        PackStage(5, "append wasm payload");
        var packed = Payload.appendWithConfig(hostBytes, wasm, fuel, maxMemory);
        var fullOutput = Path.GetFullPath(output ?? DefaultOutputPath(input));

        PackStage(6, "write packed executable");

        if (string.Equals(fullOutput, hostPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("output would overwrite the host executable; choose a different -o");

        File.WriteAllBytes(fullOutput, packed);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fullOutput, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        Console.WriteLine("packed " + input + " -> " + fullOutput);
        return 0;
    }

    private static int ShowInfo(string[] args)
    {
        if (args.Length != 1)
            throw new ArgumentException("info requires one file");

        var packed = Payload.tryReadPackedFromFile(args[0]);

        if (packed is null)
        {
            Console.WriteLine("no embedded module");
            return 0;
        }

        Console.WriteLine("embedded wasm: " + packed.Wasm.Length + " bytes");

        if (packed.Fuel > 0)
            Console.WriteLine("baked fuel: " + packed.Fuel);

        if (packed.MaxMemoryMiB > 0)
            Console.WriteLine("baked max memory: " + packed.MaxMemoryMiB + " MiB");

        return 0;
    }

    private static string DefaultOutputPath(string input)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(input))!;
        var name = Path.GetFileNameWithoutExtension(input);
        return Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);
    }

    private static string ResolveHostExecutable(string? hostOverride)
    {
        if (hostOverride is not null)
            return Path.GetFullPath(hostOverride);

        var self = Environment.ProcessPath;
        if (self is null)
            throw new InvalidOperationException("cannot locate the current executable; pass --host <path>");

        var executableName = Path.GetFileNameWithoutExtension(self);

        if (executableName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "yenrun is running under the dotnet host; pass --host <path> or use a published host executable");

        var sidecar = Path.Combine(
            Path.GetDirectoryName(self)!,
            executableName + ".dll");

        if (File.Exists(sidecar))
            throw new InvalidOperationException(
                "the current host needs side-by-side .NET files; publish a single-file host " +
                "(`dotnet publish -c Release -r <rid> --self-contained true -p:PublishSingleFile=true`) " +
                "or pass --host <path>");

        return Path.GetFullPath(self);
    }

    private static int Execute(byte[] wasm, long fuel, int maxMemoryMiB, string[]? programArgs = null)
    {
        var error = Runtime.runArgs(wasm, fuel, maxMemoryMiB, programArgs ?? []);

        if (error is null)
            return 0;

        Console.Error.WriteLine("yenrun: " + error);
        return 1;
    }

    private static string NextValue(string[] args, ref int index)
    {
        index++;
        if (index >= args.Length)
            throw new ArgumentException("missing value for " + args[index - 1]);
        return args[index];
    }

    private static long ParseLong(string name, string value)
    {
        if (!long.TryParse(value, out var parsed) || parsed <= 0)
            throw new ArgumentException(name + " must be a positive integer");
        return parsed;
    }

    private static int ParseInt(string name, string value)
    {
        if (!int.TryParse(value, out var parsed) || parsed <= 0)
            throw new ArgumentException(name + " must be a positive integer");
        return parsed;
    }

    private static long ReadEnvironmentLong(string name, long fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return long.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
    }

    private static int ReadEnvironmentInt(string name, int fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
    }
}
