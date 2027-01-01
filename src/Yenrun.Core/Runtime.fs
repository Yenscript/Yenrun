namespace Yenrun.Core

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open Wasmtime

/// Host runtime for compiled Yenscript modules. Each call creates one instance,
/// invokes `_start` once, and disposes it; the module allocator is not reclaimed.
module Runtime =
    let private strictUtf8 = UTF8Encoding(false, true)
    let private hostUtf8 = UTF8Encoding(false, false)

    let private readHostString (caller: Caller) (ptr: int) (len: int) =
        if ptr < 0 || len < 0 then
            raise (TrapException("Invalid console string range"))

        match caller.GetMemory("memory") with
        | null -> raise (TrapException("Missing memory export"))
        | memory ->
            if int64 ptr + int64 len > memory.GetLength() then
                raise (TrapException("Invalid console string range"))

            try
                strictUtf8.GetString(memory.GetSpan<byte>(int64 ptr, len))
            with :? DecoderFallbackException ->
                raise (TrapException("Invalid UTF-8 in console string"))

    let internal defineConsole (store: Store) (linker: Linker) (name: string) (write: string -> unit) =
        let callback =
            CallerAction<int, int>(fun caller ptr len ->
                let text = readHostString caller ptr len
                write text)

        linker.DefineFunction("env", name, callback)

    let internal defineConsoleRead (linker: Linker) (readLine: unit -> string) =
        let callback =
            CallerFunc<int, int, int>(fun caller ptr capacity ->
                if ptr < 0 || capacity < 0 then
                    raise (TrapException("Invalid console input buffer"))

                match caller.GetMemory("memory") with
                | null -> raise (TrapException("Missing memory export"))
                | memory ->
                    if int64 ptr + int64 capacity > memory.GetLength() then
                        raise (TrapException("Invalid console input buffer"))

                    let bytes = hostUtf8.GetBytes(readLine ())
                    let count = min bytes.Length capacity

                    if count > 0 then
                        bytes.AsSpan(0, count).CopyTo(memory.GetSpan<byte>(int64 ptr, count))

                    count)

        linker.DefineFunction("env", "console_read", callback)

    let internal defineConsoleWrite (linker: Linker) (stdout: TextWriter) =
        let callback =
            CallerAction<int, int>(fun caller ptr len ->
                let text = readHostString caller ptr len
                stdout.Write(text))

        linker.DefineFunction("env", "console_write", callback)

    let internal defineConsoleControl
        (linker: Linker)
        (stdin: TextReader)
        (stdout: TextWriter)
        (terminal: bool)
        =
        let readKey () =
            try
                if Console.IsInputRedirected then
                    -1
                else
                    let key = Console.ReadKey(true)

                    if int key.KeyChar <> 0 then
                        int key.KeyChar
                    else
                        int key.Key
            with _ -> -1

        let pollKey () =
            try
                if Console.IsInputRedirected || not Console.KeyAvailable then
                    -1
                else
                    readKey ()
            with _ -> -1

        let waitKey (timeoutMs: int) =
            if Console.IsInputRedirected then
                -1
            else
                let watch = Stopwatch.StartNew()

                let rec wait () =
                    let key = pollKey ()

                    if key <> -1 then
                        key
                    elif timeoutMs > 0 && watch.ElapsedMilliseconds < int64 timeoutMs then
                        Thread.Sleep(10)
                        wait ()
                    else
                        -1

                wait ()

        let callback =
            Func<int, int, int>(fun command argument ->
                match command with
                | 0 ->
                    try
                        if Console.IsOutputRedirected then 80 else Console.WindowWidth
                    with _ -> 80
                | 1 ->
                    try
                        if Console.IsOutputRedirected then 24 else Console.WindowHeight
                    with _ -> 24
                | 2 ->
                    if terminal && Terminal.isTty () then
                        1
                    else
                        0
                | 3 -> waitKey argument
                | 4 -> pollKey ()
                | 5 ->
                    try
                        stdin.Read()
                    with _ -> -1
                | 6 ->
                    try
                        if Console.IsInputRedirected && stdin.Peek() = -1 then 1 else 0
                    with _ -> 1
                | 7 ->
                    if terminal && Terminal.setRawMode (argument <> 0) then 1 else 0
                | 8 ->
                    if terminal && Terminal.setEcho (argument <> 0) then 1 else 0
                | 9 ->
                    stdout.Flush()
                    0
                | 10 ->
                    if terminal && Terminal.enableVt () then 1 else 0
                | 11 ->
                    if terminal && Terminal.supportsAnsi () then 1 else 0
                | _ -> 0)

        linker.DefineFunction("env", "console_control", callback)

    let internal readConsoleLine () =
        match Console.In.ReadLine() with
        | null -> ""
        | line -> line

    let internal defineConsoleBeep (linker: Linker) =
        let callback =
            CallerAction<int, int>(fun _ duration frequency ->
                if duration < 0 || frequency < 37 || frequency > 32767 then
                    raise (TrapException("Invalid console beep parameters"))

                if duration > 0 then
                    if OperatingSystem.IsWindows() then
                        Console.Beep(frequency, duration)
                    else
                        Console.Out.Write('\a')
                        Console.Out.Flush())

        linker.DefineFunction("env", "console_beep", callback)

    let internal defineConsoleColors (linker: Linker) (stdout: TextWriter) =
        let foregroundCodes = [| 30; 34; 32; 36; 31; 35; 33; 37; 90; 94; 92; 96; 91; 95; 93; 97 |]
        let backgroundCodes = [| 40; 44; 42; 46; 41; 45; 43; 47; 100; 104; 102; 106; 101; 105; 103; 107 |]
        let foreground = ref 7
        let background = ref 0

        let validate (value: int) =
            if value < 0 || value > 15 then
                raise (TrapException("Invalid console color"))

        let emit (code: int) =
            stdout.Write("\u001b[" + string code + "m")
            stdout.Flush()

        linker.DefineFunction("env", "console_get_text_color", Func<int>(fun () -> foreground.Value))
        linker.DefineFunction("env", "console_get_background_color", Func<int>(fun () -> background.Value))

        linker.DefineFunction(
            "env",
            "console_set_text_color",
            CallerAction<int>(fun _ value ->
                validate value
                foreground.Value <- value
                emit foregroundCodes.[value])
        )

        linker.DefineFunction(
            "env",
            "console_set_background_color",
            CallerAction<int>(fun _ value ->
                validate value
                background.Value <- value
                emit backgroundCodes.[value])
        )

        linker.DefineFunction(
            "env",
            "console_reset_color",
            Action(fun () ->
                foreground.Value <- 7
                background.Value <- 0
                stdout.Write("\u001b[0m")
                stdout.Flush())
        )

    let internal defineRandomBits (linker: Linker) =
        linker.DefineFunction("env", "random_bits", Func<int>(fun () -> Random.Shared.Next()))

    let internal defineOs (linker: Linker) (args: string array) =
        let argBytes = args |> Array.map Encoding.UTF8.GetBytes
        let elapsed = Stopwatch.StartNew()

        let validate (name: string) (index: int) (count: int) =
            if index < 0 || index >= count then
                raise (TrapException("Invalid os." + name + " index"))

        linker.DefineFunction("env", "os_args_count", Func<int>(fun () -> argBytes.Length))

        linker.DefineFunction(
            "env",
            "os_arg_length",
            Func<int, int>(fun index ->
                validate "args" index argBytes.Length
                argBytes.[index].Length)
        )

        linker.DefineFunction(
            "env",
            "os_arg_byte",
            Func<int, int, int>(fun index position ->
                validate "args" index argBytes.Length
                let bytes = argBytes.[index]
                validate "arg byte" position bytes.Length
                int bytes.[position])
        )

        linker.DefineFunction(
            "env",
            "os_env_length",
            CallerFunc<int, int, int>(fun caller ptr len ->
                let name = readHostString caller ptr len

                match Environment.GetEnvironmentVariable(name) with
                | null -> 0
                | value -> Encoding.UTF8.GetByteCount(value))
        )

        linker.DefineFunction(
            "env",
            "os_env_byte",
            CallerFunc<int, int, int, int>(fun caller ptr len position ->
                let name = readHostString caller ptr len

                let bytes =
                    match Environment.GetEnvironmentVariable(name) with
                    | null -> [||]
                    | value -> Encoding.UTF8.GetBytes(value)

                validate "env byte" position bytes.Length
                int bytes.[position])
        )

        linker.DefineFunction(
            "env",
            "os_cwd_length",
            Func<int>(fun () -> Encoding.UTF8.GetByteCount(Directory.GetCurrentDirectory()))
        )

        linker.DefineFunction(
            "env",
            "os_cwd_byte",
            Func<int, int>(fun position ->
                let bytes = Encoding.UTF8.GetBytes(Directory.GetCurrentDirectory())
                validate "cwd byte" position bytes.Length
                int bytes.[position])
        )

        linker.DefineFunction(
            "env",
            "os_chdir",
            CallerAction<int, int>(fun caller ptr len ->
                let path = readHostString caller ptr len

                try
                    Directory.SetCurrentDirectory(path)
                with error ->
                    raise (TrapException("os.chdir failed: " + error.Message)))
        )

        linker.DefineFunction(
            "env",
            "os_now_seconds",
            Func<int>(fun () -> int (DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
        )

        linker.DefineFunction(
            "env",
            "os_monotonic_millis",
            Func<int>(fun () -> int (min (int64 Int32.MaxValue) elapsed.ElapsedMilliseconds))
        )

        linker.DefineFunction(
            "env",
            "os_monotonic_micros",
            Func<int>(fun () -> int (min (int64 Int32.MaxValue) (elapsed.Elapsed.Ticks / 10L)))
        )

        linker.DefineFunction(
            "env",
            "os_sleep_millis",
            Action<int>(fun milliseconds ->
                if milliseconds < 0 then
                    raise (TrapException("Invalid os.sleepMillis duration"))

                Thread.Sleep(milliseconds))
        )

        linker.DefineFunction("env", "os_exit", Action<int>(fun code -> Environment.Exit(code)))

        let fsReadCache = System.Collections.Generic.Dictionary<string, byte array>()
        let fsListCache = System.Collections.Generic.Dictionary<string, byte array array>()

        let fsFail (operation: string) (error: exn) =
            raise (TrapException("os.fs." + operation + " failed: " + error.Message))

        let fsClearCaches () =
            fsReadCache.Clear()
            fsListCache.Clear()

        let fsReadPath (path: string) =
            try
                let data = File.ReadAllBytes(path)
                fsReadCache.[path] <- data
                data
            with error ->
                fsFail "read" error

        let fsListPath (path: string) =
            match fsListCache.TryGetValue(path) with
            | true, entries -> entries
            | _ ->
                try
                    let entries =
                        DirectoryInfo(path).GetFileSystemInfos()
                        |> Array.map (fun info -> info.Name)
                        |> Array.sort
                        |> Array.map Encoding.UTF8.GetBytes

                    fsListCache.[path] <- entries
                    entries
                with error ->
                    fsFail "listDirectory" error

        let fsWritePath (append: bool) (operation: string) (path: string) (contents: byte array) =
            try
                if append then
                    use stream = File.Open(path, FileMode.Append, FileAccess.Write)
                    stream.Write(contents, 0, contents.Length)
                else
                    File.WriteAllBytes(path, contents)
            with error ->
                fsFail operation error

            fsClearCaches ()

        linker.DefineFunction(
            "env",
            "os_fs_exists",
            CallerFunc<int, int, int>(fun caller ptr len ->
                let path = readHostString caller ptr len
                if File.Exists(path) || Directory.Exists(path) then 1 else 0)
        )

        linker.DefineFunction(
            "env",
            "os_fs_is_file",
            CallerFunc<int, int, int>(fun caller ptr len ->
                let path = readHostString caller ptr len
                if File.Exists(path) then 1 else 0)
        )

        linker.DefineFunction(
            "env",
            "os_fs_is_dir",
            CallerFunc<int, int, int>(fun caller ptr len ->
                let path = readHostString caller ptr len
                if Directory.Exists(path) then 1 else 0)
        )

        linker.DefineFunction(
            "env",
            "os_fs_read_length",
            CallerFunc<int, int, int>(fun caller ptr len ->
                (fsReadPath (readHostString caller ptr len)).Length)
        )

        linker.DefineFunction(
            "env",
            "os_fs_read_byte",
            CallerFunc<int, int, int, int>(fun caller ptr len position ->
                let path = readHostString caller ptr len

                if not (fsReadCache.ContainsKey(path)) then
                    fsReadPath path |> ignore

                let data = fsReadCache.[path]

                if position < 0 || position >= data.Length then
                    raise (TrapException("Invalid os.fs.read byte index"))

                int data.[position])
        )

        linker.DefineFunction(
            "env",
            "os_fs_write",
            CallerAction<int, int, int, int>(fun caller ptr len contentPtr contentLen ->
                let path = readHostString caller ptr len
                let contents = Encoding.UTF8.GetBytes(readHostString caller contentPtr contentLen)
                fsWritePath false "write" path contents)
        )

        linker.DefineFunction(
            "env",
            "os_fs_append",
            CallerAction<int, int, int, int>(fun caller ptr len contentPtr contentLen ->
                let path = readHostString caller ptr len
                let contents = Encoding.UTF8.GetBytes(readHostString caller contentPtr contentLen)
                fsWritePath true "append" path contents)
        )

        linker.DefineFunction(
            "env",
            "os_fs_mkdir",
            CallerAction<int, int>(fun caller ptr len ->
                try
                    Directory.CreateDirectory(readHostString caller ptr len) |> ignore
                with error ->
                    fsFail "makeDirectory" error

                fsListCache.Clear())
        )

        linker.DefineFunction(
            "env",
            "os_fs_mkdir_all",
            CallerAction<int, int>(fun caller ptr len ->
                try
                    Directory.CreateDirectory(readHostString caller ptr len) |> ignore
                with error ->
                    fsFail "makeDirectoryAll" error

                fsListCache.Clear())
        )

        linker.DefineFunction(
            "env",
            "os_fs_remove_file",
            CallerAction<int, int>(fun caller ptr len ->
                try
                    File.Delete(readHostString caller ptr len)
                with error ->
                    fsFail "removeFile" error

                fsClearCaches ())
        )

        linker.DefineFunction(
            "env",
            "os_fs_remove_dir",
            CallerAction<int, int>(fun caller ptr len ->
                try
                    Directory.Delete(readHostString caller ptr len, false)
                with error ->
                    fsFail "removeDirectory" error

                fsClearCaches ())
        )

        linker.DefineFunction(
            "env",
            "os_fs_rename",
            CallerAction<int, int, int, int>(fun caller oldPtr oldLen newPtr newLen ->
                let oldPath = readHostString caller oldPtr oldLen
                let newPath = readHostString caller newPtr newLen

                try
                    if File.Exists(oldPath) then
                        File.Move(oldPath, newPath)
                    else
                        Directory.Move(oldPath, newPath)
                with error ->
                    fsFail "rename" error

                fsClearCaches ())
        )

        linker.DefineFunction(
            "env",
            "os_fs_list_count",
            CallerFunc<int, int, int>(fun caller ptr len ->
                (fsListPath (readHostString caller ptr len)).Length)
        )

        linker.DefineFunction(
            "env",
            "os_fs_list_length",
            CallerFunc<int, int, int, int>(fun caller ptr len index ->
                let entries = fsListPath (readHostString caller ptr len)

                if index < 0 || index >= entries.Length then
                    raise (TrapException("Invalid os.fs.list index"))

                entries.[index].Length)
        )

        linker.DefineFunction(
            "env",
            "os_fs_list_byte",
            CallerFunc<int, int, int, int, int>(fun caller ptr len index position ->
                let entries = fsListPath (readHostString caller ptr len)

                if index < 0 || index >= entries.Length then
                    raise (TrapException("Invalid os.fs.list index"))

                let entry = entries.[index]

                if position < 0 || position >= entry.Length then
                    raise (TrapException("Invalid os.fs.list byte index"))

                int entry.[position])
        )

    /// Small host API used by the Yenscript external-package fixtures. These
    /// imports live in the separate "host" module and are optional: modules that
    /// do not import them are unaffected.
    let internal defineHostCompat (linker: Linker) (stdout: TextWriter) =
        let counters = System.Collections.Generic.Dictionary<int, int>()
        counters.[1] <- 0

        linker.DefineFunction("host", "add", Func<int, int, int>(fun left right -> left + right))
        linker.DefineFunction("host", "identity", Func<int, int>(fun value -> value))

        linker.DefineFunction(
            "host",
            "record",
            CallerAction<int, int>(fun caller ptr len ->
                let text = readHostString caller ptr len
                stdout.WriteLine("record: " + text))
        )

        linker.DefineFunction("host", "counter_create", Func<int>(fun () -> 1))
        linker.DefineFunction("host", "counter_default", Func<int>(fun () -> 1))
        linker.DefineFunction("host", "counter_get", Func<int, int>(fun handle -> counters.[handle]))
        linker.DefineFunction("host", "counter_set", Action<int, int>(fun handle value -> counters.[handle] <- value))

        linker.DefineFunction(
            "host",
            "counter_add",
            Func<int, int, int>(fun handle amount ->
                let next = counters.[handle] + amount
                counters.[handle] <- next
                next)
        )

    /// Runs one module with host console imports and resource limits.
    /// Returns None on success or Some(error message) on failure.
    let private runWithOption
        (wasm: byte[] | null, fuel: int64, maxMemoryMiB: int, stdout: TextWriter, stderr: TextWriter, args: string array, signalsTraps: bool)
        : string option =
        match wasm with
        | null -> Some "not a core WebAssembly module"
        | wasm when not (Payload.isWasm wasm) -> Some "not a core WebAssembly module"
        | wasm ->
            try
                let config = new Config()
                config.WithFuelConsumption(fuel >= 0L) |> ignore

                // .NET 9+ apphosts opt into hardware shadow stacks (Intel CET) on
                // Windows. Wasmtime signal-based trap recovery is incompatible with
                // that and terminates the process; explicit checks are required.
                config.WithSignalsBasedTraps(signalsTraps) |> ignore

                use engine = new Engine(config)
                let module' = Module.FromBytes(engine, "program", ReadOnlySpan<byte>(wasm))
                use store = new Store(engine)

                store.SetLimits(
                    Nullable<int64>(int64 maxMemoryMiB * 1024L * 1024L),
                    Nullable<uint32>(),
                    Nullable<int64>(),
                    Nullable<int64>(),
                    Nullable<int64>()
                )

                if fuel >= 0L then
                    store.Fuel <- uint64 fuel

                use linker = new Linker(engine)
                let imports =
                    module'.Imports
                    |> Seq.map (fun import -> import.ModuleName, import.Name)
                    |> Set.ofSeq

                let hasImport moduleName name = imports.Contains((moduleName, name))

                let hasModule moduleName =
                    imports |> Set.exists (fun (name, _) -> name = moduleName)

                let defineIfPresent name action =
                    if hasImport "env" name then
                        action ()

                defineIfPresent "console_print" (fun () ->
                    defineConsole store linker "console_print" (fun text -> stdout.WriteLine text))

                defineIfPresent "console_warning" (fun () ->
                    defineConsole store linker "console_warning" (fun text -> stderr.WriteLine("warning: " + text)))

                defineIfPresent "console_error" (fun () ->
                    defineConsole store linker "console_error" (fun text -> stderr.WriteLine("error: " + text)))

                defineIfPresent "console_read" (fun () -> defineConsoleRead linker readConsoleLine)
                defineIfPresent "console_write" (fun () -> defineConsoleWrite linker stdout)

                defineIfPresent "console_control" (fun () ->
                    defineConsoleControl linker Console.In stdout (obj.ReferenceEquals(stdout, Console.Out)))

                defineIfPresent "console_beep" (fun () -> defineConsoleBeep linker)

                if
                    [ "console_get_text_color"
                      "console_get_background_color"
                      "console_set_text_color"
                      "console_set_background_color"
                      "console_reset_color" ]
                    |> List.exists (hasImport "env")
                then
                    defineConsoleColors linker stdout

                defineIfPresent "random_bits" (fun () -> defineRandomBits linker)

                if
                    imports
                    |> Set.exists (fun (name, importName) ->
                        name = "env" && importName.StartsWith("os_", StringComparison.Ordinal))
                then
                    defineOs linker args

                if hasModule "host" then
                    defineHostCompat linker stdout

                let aom =
                    if hasModule "aom" then
                        let heap = AomHeap(1_000_000)
                        let memoryRef = ref None
                        AomHost.defineImports linker heap memoryRef
                        Some(heap, memoryRef)
                    else
                        None

                let instance =
                    match aom with
                    | Some(heap, _) ->
                        heap.BeginCall()

                        try
                            let value = linker.Instantiate(store, module')
                            heap.EndCall(0) |> ignore
                            value
                        with error ->
                            heap.EndCall(0) |> ignore
                            reraise ()
                    | None -> linker.Instantiate(store, module')

                match aom with
                | Some(_, memoryRef) ->
                    match instance.GetMemory("memory") with
                    | null -> ()
                    | memory -> memoryRef.Value <- Some memory
                | None -> ()

                let start = instance.GetAction("_start")

                if isNull start then
                    Some "module has no _start export"
                else
                    match aom with
                    | Some(heap, _) ->
                        heap.BeginCall()

                        try
                            start.Invoke()
                        finally
                            heap.EndCall(0) |> ignore
                            Terminal.restore ()
                    | None ->
                        try
                            start.Invoke()
                        finally
                            Terminal.restore ()

                    None
            with
            | :? TrapException as trap ->
                if trap.Type = TrapCode.OutOfFuel then
                    Some "Wasm trap: out of fuel"
                else
                    Some("Wasm trap: " + trap.Message.ReplaceLineEndings(" ").Trim())
            | error -> Some("host error: " + error.Message.ReplaceLineEndings(" ").Trim())

    /// Runs one module with explicit streams. Null result means success.
    let runWith
        (wasm: byte[] | null, fuel: int64, maxMemoryMiB: int, stdout: TextWriter, stderr: TextWriter)
        : string | null =
        match runWithOption (wasm, fuel, maxMemoryMiB, stdout, stderr, [||], false) with
        | Some error -> error
        | None -> null

    /// Runs one module with explicit streams and program arguments.
    let runWithArgs
        (wasm: byte[] | null, fuel: int64, maxMemoryMiB: int, stdout: TextWriter, stderr: TextWriter, args: string array)
        : string | null =
        match runWithOption (wasm, fuel, maxMemoryMiB, stdout, stderr, args, false) with
        | Some error -> error
        | None -> null

    /// Throughput-oriented entry point: optional fuel and configurable traps.
    let runArgsWithOptions
        (wasm: byte[] | null, fuel: int64, maxMemoryMiB: int, args: string array, signalsTraps: bool)
        : string | null =
        match runWithOption (wasm, fuel, maxMemoryMiB, Console.Out, Console.Error, args, signalsTraps) with
        | Some error -> error
        | None -> null

    /// Runs one module with the process console streams. Null result means success.
    let run (wasm: byte[] | null, fuel: int64, maxMemoryMiB: int) : string | null =
        runWith (wasm, fuel, maxMemoryMiB, Console.Out, Console.Error)

    /// Runs one module with process console streams and program arguments.
    let runArgs (wasm: byte[] | null, fuel: int64, maxMemoryMiB: int, args: string array) : string | null =
        runWithArgs (wasm, fuel, maxMemoryMiB, Console.Out, Console.Error, args)
