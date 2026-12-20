using System.Runtime.InteropServices;
using System.Text;
using Yenrun.Core;

namespace Yenrun.Cli;

public static class Program
{
    private const long DefaultFuel = 1_000_000;
    private const int DefaultMaxMemoryMiB = 64;
    private static readonly string[] SupportedTargets = ["win-x64", "linux-x64", "osx-x64", "osx-arm64"];

    private const string Usage = """
yenrun - test host for Yenscript WebAssembly modules (MIT)

Usage:
  yenrun run <program.wasm> [--fuel N] [--max-memory-mib N] [-- program-args...]
  yenrun build <program.wasm> [--target <rid>] [-o <output>] [--host <host-executable>] [--fuel N] [--max-memory-mib N]
  yenrun build <rid> <program.wasm> ...
  yenrun pack <program.wasm> ... (alias for build)
  yenrun info <file.wasm | packed-executable>
  yenrun package [<name>] [-o <output>]
  yenrun --version
  yenrun --help

run   instantiate the module once, link env.console_print/warning/error/read/beep/colors,
      invoke _start and exit with 0 on success or 1 on a trap/error.
pack  append the wasm module to a host executable so the result runs the module
      when executed. Stages are printed to stderr. `build` is the preferred name.
      The target defaults to the current system; supported RIDs are win-x64,
      linux-x64, osx-x64, and osx-arm64 (aliases: win/windows, linux, mac/macos).
      For cross-target builds place host executables under YENRUN_HOSTS_DIR or
      next to yenrun in hosts/<rid>/; --host <path> selects one explicitly.
      --fuel/--max-memory-mib bake resource defaults into the executable;
      the packed host reads YENRUN_FUEL and YENRUN_MAX_MEMORY_MIB from the
      environment, which override the baked values, defaulting to 1000000
      and 64 when neither is set.
info  print whether a file carries an embedded module and its size.
package list embedded package manifests or write one (aom, aom-auto) to disk.
      `yenrun package aom` creates aom.ysp in the current directory; use it
      with `using package "aom.ysp" as aom;`. The AOM runtime itself is hosted
      by Yenrun and requires no external library.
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
            "build" or "pack" => BuildModule(args[1..]),
            "info" => ShowInfo(args[1..]),
            "package" or "packages" => PackageCommand(args[1..]),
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

    private static int BuildModule(string[] args)
    {
        if (args.Length == 0)
            throw new ArgumentException("build requires a .wasm file");

        string? output = null;
        string? hostOverride = null;
        string? targetOption = null;
        long fuel = 0;
        long maxMemory = 0;
        var positionals = new List<string>();

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "-o" or "--out":
                    output = NextValue(args, ref index);
                    break;
                case "--host":
                    hostOverride = NextValue(args, ref index);
                    break;
                case "--target" or "--platform":
                    targetOption = NormalizeTarget(NextValue(args, ref index));
                    break;
                case "--fuel":
                    fuel = ParseLong("--fuel", NextValue(args, ref index));
                    break;
                case "--max-memory-mib":
                    maxMemory = ParseInt("--max-memory-mib", NextValue(args, ref index));
                    break;
                default:
                    if (args[index].StartsWith('-'))
                        throw new ArgumentException("unknown option '" + args[index] + "'");
                    positionals.Add(args[index]);
                    break;
            }
        }

        if (positionals.Count is < 1 or > 2)
            throw new ArgumentException("build accepts <program.wasm> and optional <target>");

        string input;
        string? positionalTarget = null;

        if (positionals.Count == 1)
        {
            input = positionals[0];
        }
        else if (IsSupportedTarget(NormalizeTarget(positionals[0])))
        {
            positionalTarget = NormalizeTarget(positionals[0]);
            input = positionals[1];
        }
        else if (IsSupportedTarget(NormalizeTarget(positionals[1])))
        {
            positionalTarget = NormalizeTarget(positionals[1]);
            input = positionals[0];
        }
        else
        {
            throw new ArgumentException(
                "build accepts <program.wasm> and optional <target>; supported targets: "
                + string.Join(", ", SupportedTargets));
        }

        if (positionalTarget is not null && targetOption is not null)
            throw new ArgumentException("target was specified both positionally and with --target");

        var target = targetOption ?? positionalTarget ?? HostTarget();

        if (!IsSupportedTarget(target))
            throw new ArgumentException(
                "unsupported target '" + target + "'; supported targets: " + string.Join(", ", SupportedTargets));

        PackStage(1, "read wasm module");
        var wasm = File.ReadAllBytes(input);

        PackStage(2, "validate wasm module");
        if (!Payload.isWasm(wasm))
            throw new ArgumentException("not a core WebAssembly module: " + input);

        PackStage(3, "resolve host executable for " + target);
        var hostPath = ResolveHostExecutable(target, hostOverride);

        PackStage(4, "read host executable");
        var hostBytes = File.ReadAllBytes(hostPath);

        PackStage(5, "append wasm payload");
        var packed = Payload.appendWithConfig(hostBytes, wasm, fuel, maxMemory);
        var fullOutput = Path.GetFullPath(output ?? DefaultOutputPath(input, target));

        PackStage(6, "write packed executable");

        if (string.Equals(fullOutput, hostPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("output would overwrite the host executable; choose a different -o");

        File.WriteAllBytes(fullOutput, packed);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fullOutput, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        Console.WriteLine("built " + input + " -> " + fullOutput + " (" + target + ")");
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

    private static int PackageCommand(string[] args)
    {
        string? name = null;
        string? output = null;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "-o" or "--out":
                    output = NextValue(args, ref index);
                    break;
                default:
                    if (args[index].StartsWith('-'))
                        throw new ArgumentException("unknown option '" + args[index] + "'");
                    if (name is not null)
                        throw new ArgumentException("package accepts at most one package name");
                    name = args[index];
                    break;
            }
        }

        if (name is null)
        {
            Console.WriteLine("embedded packages: " + string.Join(", ", BuiltinPackages.names));
            return 0;
        }

        var content = BuiltinPackages.tryRead(name);
        if (content is null)
            throw new ArgumentException(
                "unknown embedded package '" + name + "'; available: " + string.Join(", ", BuiltinPackages.names));

        if (output == "-")
        {
            Console.Write(content.Value);
            return 0;
        }

        var fullOutput = Path.GetFullPath(output ?? name + ".ysp");
        File.WriteAllText(fullOutput, content.Value, new UTF8Encoding(false));
        Console.WriteLine("wrote " + fullOutput);
        return 0;
    }

    private static string DefaultOutputPath(string input, string target)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(input))!;
        var name = Path.GetFileNameWithoutExtension(input);
        return Path.Combine(directory, target.StartsWith("win-", StringComparison.Ordinal) ? name + ".exe" : name);
    }

    private static string HostTarget()
    {
        var arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

        if (OperatingSystem.IsWindows()) return arm64 ? "win-arm64" : "win-x64";
        if (OperatingSystem.IsMacOS()) return arm64 ? "osx-arm64" : "osx-x64";
        if (OperatingSystem.IsLinux()) return arm64 ? "linux-arm64" : "linux-x64";
        return "unknown";
    }

    private static string NormalizeTarget(string value) =>
        value.ToLowerInvariant() switch
        {
            "win" or "windows" => "win-x64",
            "linux" => "linux-x64",
            "osx" or "mac" or "macos" => "osx-arm64",
            _ => value
        };

    private static bool IsSupportedTarget(string value) => SupportedTargets.Contains(value);

    private static string HostExecutableName(string target) =>
        target.StartsWith("win-", StringComparison.Ordinal) ? "yenrun.exe" : "yenrun";

    private static string? CurrentSingleFileHost()
    {
        var self = Environment.ProcessPath;
        if (self is null || !File.Exists(self)) return null;

        var executableName = Path.GetFileNameWithoutExtension(self);
        if (executableName.Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return null;

        var sidecar = Path.Combine(Path.GetDirectoryName(self)!, executableName + ".dll");
        return File.Exists(sidecar) ? null : Path.GetFullPath(self);
    }

    private static string ResolveHostExecutable(string target, string? hostOverride)
    {
        if (hostOverride is not null)
            return Path.GetFullPath(hostOverride);

        var self = Environment.ProcessPath;
        var currentHost = CurrentSingleFileHost();

        if (target == HostTarget() && currentHost is not null)
            return currentHost;

        var executableName = HostExecutableName(target);
        var roots = new List<string>();

        var environmentRoot = Environment.GetEnvironmentVariable("YENRUN_HOSTS_DIR");
        if (!string.IsNullOrWhiteSpace(environmentRoot))
            roots.Add(environmentRoot);

        if (self is not null)
        {
            roots.Add(Path.Combine(Path.GetDirectoryName(self)!, "hosts"));
            roots.Add(Path.Combine(AppContext.BaseDirectory, "hosts"));
        }

        roots.Add(Path.Combine(Environment.CurrentDirectory, "artifacts", "hosts"));

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var candidate = Path.Combine(root, target, executableName);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        if (target == HostTarget() && currentHost is null)
            throw new InvalidOperationException(
                "the current host is framework-dependent and no single-file host bundle was found; pass --host <path>, " +
                "set YENRUN_HOSTS_DIR, or place hosts/" + target + "/" + executableName + " next to yenrun");

        throw new InvalidOperationException(
            "no host executable for target '" + target + "'; pass --host <path>, set YENRUN_HOSTS_DIR, " +
            "or place hosts/" + target + "/" + executableName + " next to yenrun");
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
