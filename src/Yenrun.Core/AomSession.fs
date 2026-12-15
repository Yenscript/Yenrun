namespace Yenrun.Core

open System
open System.IO
open Wasmtime

/// Host-driven session for AOM-enabled modules. The host calls exported
/// functions and may collect the AOM heap between calls, when no module frame
/// holds temporary handles.
type AomSession(wasm: byte[], fuel: int64, maxMemoryMiB: int, maxObjects: int, stdout: TextWriter, stderr: TextWriter) =
    let heap = AomHeap(maxObjects)
    let mutable disposed = false

    do
        if not (Payload.isWasm wasm) then
            invalidArg "wasm" "not a core WebAssembly module"

    let config = new Config()
    do
        config.WithFuelConsumption(true) |> ignore
        config.WithSignalsBasedTraps(false) |> ignore

    let engine = new Engine(config)
    let module' = Module.FromBytes(engine, "program", ReadOnlySpan<byte>(wasm))
    let store = new Store(engine)
    do
        store.SetLimits(
            Nullable<int64>(int64 maxMemoryMiB * 1024L * 1024L),
            Nullable<uint32>(),
            Nullable<int64>(),
            Nullable<int64>(),
            Nullable<int64>()
        )
        store.Fuel <- uint64 fuel

    let linker = new Linker(engine)
    do
        Runtime.defineConsole store linker "console_print" (fun text -> stdout.WriteLine text)
        Runtime.defineConsole store linker "console_warning" (fun text -> stderr.WriteLine("warning: " + text))
        Runtime.defineConsole store linker "console_error" (fun text -> stderr.WriteLine("error: " + text))
        AomHost.defineImports linker heap

    let instance =
        heap.BeginCall()

        try
            let value = linker.Instantiate(store, module')
            heap.EndCall(0) |> ignore
            value
        with error ->
            heap.EndCall(0) |> ignore
            reraise ()

    member _.Heap = heap

    member _.Start() =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let start = instance.GetAction("_start")

        if isNull start then
            raise (InvalidOperationException("module has no _start export"))

        heap.BeginCall()

        try
            start.Invoke()
        with error ->
            heap.EndCall(0) |> ignore
            reraise ()

        heap.EndCall(0) |> ignore

    member private _.InvokeCore(name: string, args: int[]) : int =
        if isNull (box args) then
            invalidArg "args" "must not be null"

        match instance.GetFunction(name) with
        | null -> raise (ArgumentException("unknown export: " + name))
        | fn ->
            let boxes =
                match args.Length with
                | 0 -> [||]
                | 1 -> [| ValueBox.op_Implicit args.[0] |]
                | 2 -> [| ValueBox.op_Implicit args.[0]; ValueBox.op_Implicit args.[1] |]
                | 3 -> [| ValueBox.op_Implicit args.[0]; ValueBox.op_Implicit args.[1]; ValueBox.op_Implicit args.[2] |]
                | _ -> raise (ArgumentException("AomSession.Invoke supports between 0 and 3 i32 arguments"))

            match fn.Invoke(boxes) with
            | null -> raise (InvalidOperationException("export does not return a value: " + name))
            | :? int as value -> value
            | value ->
                raise (
                    InvalidOperationException(
                        "export does not return exactly one i32 value: " + name + " (" + value.GetType().FullName + ")"
                    )
                )

    /// Invokes an export returning a plain i32 (for example a length or byte).
    member this.Invoke(name: string, args: int[]) : int =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        heap.BeginCall()

        let result =
            try
                this.InvokeCore(name, args)
            with error ->
                heap.EndCall(0) |> ignore
                reraise ()

        heap.EndCall(0) |> ignore
        result

    /// Invokes an export returning an owned AOM handle. The caller must release
    /// the handle or transfer it into a root set.
    member this.InvokeHandle(name: string, args: int[]) : int =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        heap.BeginCall()

        let result =
            try
                this.InvokeCore(name, args)
            with error ->
                heap.EndCall(0) |> ignore
                reraise ()

        heap.EndCall(result)

    member _.InvokeVoid(name: string, args: int[]) =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        if isNull (box args) then
            invalidArg "args" "must not be null"

        match instance.GetFunction(name) with
        | null -> raise (ArgumentException("unknown export: " + name))
        | fn ->
            let boxes =
                match args.Length with
                | 0 -> [||]
                | 1 -> [| ValueBox.op_Implicit args.[0] |]
                | 2 -> [| ValueBox.op_Implicit args.[0]; ValueBox.op_Implicit args.[1] |]
                | 3 -> [| ValueBox.op_Implicit args.[0]; ValueBox.op_Implicit args.[1]; ValueBox.op_Implicit args.[2] |]
                | _ -> raise (ArgumentException("AomSession.InvokeVoid supports between 0 and 3 i32 arguments"))

            heap.BeginCall()

            try
                fn.Invoke(boxes) |> ignore
            with error ->
                heap.EndCall(0) |> ignore
                reraise ()

            heap.EndCall(0) |> ignore

    member this.Dispose() =
        if not disposed then
            disposed <- true
            heap.Clear()
            linker.Dispose()
            store.Dispose()
            engine.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Dispose()
