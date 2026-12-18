#nowarn "3261"
#nowarn "3265"

namespace Yenrun.Core

open System
open System.Collections.Generic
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
    let aomMemory = ref None
    do
        Runtime.defineConsole store linker "console_print" (fun text -> stdout.WriteLine text)
        Runtime.defineConsole store linker "console_warning" (fun text -> stderr.WriteLine("warning: " + text))
        Runtime.defineConsole store linker "console_error" (fun text -> stderr.WriteLine("error: " + text))
        Runtime.defineConsoleRead linker Runtime.readConsoleLine
        Runtime.defineConsoleBeep linker
        Runtime.defineConsoleColors linker stdout
        Runtime.defineRandomBits linker
        Runtime.defineOs linker [||]
        AomHost.defineImports linker heap aomMemory

    let instance =
        heap.BeginCall()

        try
            let value = linker.Instantiate(store, module')
            heap.EndCall(0) |> ignore
            value
        with error ->
            heap.EndCall(0) |> ignore
            reraise ()

    do
        match instance.GetMemory("memory") with
        | null -> ()
        | memory -> aomMemory.Value <- Some memory

    let fns0 = Dictionary<string, Func<int>>()
    let fns1 = Dictionary<string, Func<int, int>>()
    let fns2 = Dictionary<string, Func<int, int, int>>()
    let fns3 = Dictionary<string, Func<int, int, int, int>>()
    let mutable last0Name = ""
    let mutable last0Fn: Func<int> = Unchecked.defaultof<_>
    let mutable last1Name = ""
    let mutable last1Fn: Func<int, int> = Unchecked.defaultof<_>
    let mutable last2Name = ""
    let mutable last2Fn: Func<int, int, int> = Unchecked.defaultof<_>
    let mutable last3Name = ""
    let mutable last3Fn: Func<int, int, int, int> = Unchecked.defaultof<_>
    let actions0 = Dictionary<string, Action>()
    let actions1 = Dictionary<string, Action<int>>()
    let actions2 = Dictionary<string, Action<int, int>>()
    let actions3 = Dictionary<string, Action<int, int, int>>()

    let get0 (name: string) =
        if obj.ReferenceEquals(name, last0Name) && not (isNull last0Fn) then
            last0Fn
        else
            match fns0.TryGetValue name with
            | true, fn ->
                last0Name <- name
                last0Fn <- fn
                fn
            | _ ->
                match instance.GetFunction<int>(name) with
                | null -> raise (ArgumentException("unknown export: " + name))
                | fn ->
                    fns0.[name] <- fn
                    last0Name <- name
                    last0Fn <- fn
                    fn

    let get1 (name: string) =
        if obj.ReferenceEquals(name, last1Name) && not (isNull last1Fn) then
            last1Fn
        else
            match fns1.TryGetValue name with
            | true, fn ->
                last1Name <- name
                last1Fn <- fn
                fn
            | _ ->
                match instance.GetFunction<int, int>(name) with
                | null -> raise (ArgumentException("unknown export: " + name))
                | fn ->
                    fns1.[name] <- fn
                    last1Name <- name
                    last1Fn <- fn
                    fn

    let get2 (name: string) =
        if obj.ReferenceEquals(name, last2Name) && not (isNull last2Fn) then
            last2Fn
        else
            match fns2.TryGetValue name with
            | true, fn ->
                last2Name <- name
                last2Fn <- fn
                fn
            | _ ->
                match instance.GetFunction<int, int, int>(name) with
                | null -> raise (ArgumentException("unknown export: " + name))
                | fn ->
                    fns2.[name] <- fn
                    last2Name <- name
                    last2Fn <- fn
                    fn

    let get3 (name: string) =
        if obj.ReferenceEquals(name, last3Name) && not (isNull last3Fn) then
            last3Fn
        else
            match fns3.TryGetValue name with
            | true, fn ->
                last3Name <- name
                last3Fn <- fn
                fn
            | _ ->
                match instance.GetFunction<int, int, int, int>(name) with
                | null -> raise (ArgumentException("unknown export: " + name))
                | fn ->
                    fns3.[name] <- fn
                    last3Name <- name
                    last3Fn <- fn
                    fn

    let getAction0 (name: string) =
        match actions0.TryGetValue name with
        | true, action -> action
        | _ ->
            match instance.GetAction(name) with
            | null -> raise (ArgumentException("unknown export: " + name))
            | action ->
                actions0.[name] <- action
                action

    let getAction1 (name: string) =
        match actions1.TryGetValue name with
        | true, action -> action
        | _ ->
            match instance.GetAction<int>(name) with
            | null -> raise (ArgumentException("unknown export: " + name))
            | action ->
                actions1.[name] <- action
                action

    let getAction2 (name: string) =
        match actions2.TryGetValue name with
        | true, action -> action
        | _ ->
            match instance.GetAction<int, int>(name) with
            | null -> raise (ArgumentException("unknown export: " + name))
            | action ->
                actions2.[name] <- action
                action

    let getAction3 (name: string) =
        match actions3.TryGetValue name with
        | true, action -> action
        | _ ->
            match instance.GetAction<int, int, int>(name) with
            | null -> raise (ArgumentException("unknown export: " + name))
            | action ->
                actions3.[name] <- action
                action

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
        if obj.ReferenceEquals(args, null) then
            invalidArg "args" "must not be null"

        match args.Length with
        | 0 -> (get0 name).Invoke()
        | 1 -> (get1 name).Invoke(args.[0])
        | 2 -> (get2 name).Invoke(args.[0], args.[1])
        | 3 -> (get3 name).Invoke(args.[0], args.[1], args.[2])
        | _ -> raise (ArgumentException("AomSession.Invoke supports between 0 and 3 i32 arguments"))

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

    /// Prepares a typed callable for an export returning an owned AOM handle.
    /// The returned delegate opens a call scope and transfers temporary ownership
    /// exactly like InvokeHandle, but avoids per-call name lookup and argument
    /// array allocation. Callers must release or root each returned handle.
    member this.PrepareHandleExport0(name: string) : Func<int> =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let fn = get0 name

        Func<int>(fun () ->
            if disposed then
                raise (ObjectDisposedException(nameof AomSession))

            heap.BeginCall()

            let result =
                try
                    fn.Invoke()
                with error ->
                    heap.EndCall(0) |> ignore
                    reraise ()

            heap.EndCall(result))

    member this.PrepareHandleExport1(name: string) : Func<int, int> =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let fn = get1 name

        Func<int, int>(fun argument ->
            if disposed then
                raise (ObjectDisposedException(nameof AomSession))

            heap.BeginCall()

            let result =
                try
                    fn.Invoke argument
                with error ->
                    heap.EndCall(0) |> ignore
                    reraise ()

            heap.EndCall(result))

    member this.PrepareHandleExport2(name: string) : Func<int, int, int> =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let fn = get2 name

        Func<int, int, int>(fun first second ->
            if disposed then
                raise (ObjectDisposedException(nameof AomSession))

            heap.BeginCall()

            let result =
                try
                    fn.Invoke(first, second)
                with error ->
                    heap.EndCall(0) |> ignore
                    reraise ()

            heap.EndCall(result))

    member this.PrepareHandleExport3(name: string) : Func<int, int, int, int> =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let fn = get3 name

        Func<int, int, int, int>(fun first second third ->
            if disposed then
                raise (ObjectDisposedException(nameof AomSession))

            heap.BeginCall()

            let result =
                try
                    fn.Invoke(first, second, third)
                with error ->
                    heap.EndCall(0) |> ignore
                    reraise ()

            heap.EndCall(result))

    /// Prepares a typed callable for a void export. The delegate opens the same
    /// call scope as InvokeVoid without per-call export lookup or argument-array
    /// allocation.
    member this.PrepareVoidExport0(name: string) : Action =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let action = getAction0 name

        Action(fun () ->
            if disposed then
                raise (ObjectDisposedException(nameof AomSession))

            heap.BeginCall()

            try
                action.Invoke()
            with error ->
                heap.EndCall(0) |> ignore
                reraise ()

            heap.EndCall(0) |> ignore)

    member this.PrepareVoidExport1(name: string) : Action<int> =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let action = getAction1 name

        Action<int>(fun argument ->
            if disposed then
                raise (ObjectDisposedException(nameof AomSession))

            heap.BeginCall()

            try
                action.Invoke argument
            with error ->
                heap.EndCall(0) |> ignore
                reraise ()

            heap.EndCall(0) |> ignore)

    member this.PrepareVoidExport2(name: string) : Action<int, int> =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let action = getAction2 name

        Action<int, int>(fun first second ->
            if disposed then
                raise (ObjectDisposedException(nameof AomSession))

            heap.BeginCall()

            try
                action.Invoke(first, second)
            with error ->
                heap.EndCall(0) |> ignore
                reraise ()

            heap.EndCall(0) |> ignore)

    member this.PrepareVoidExport3(name: string) : Action<int, int, int> =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        let action = getAction3 name

        Action<int, int, int>(fun first second third ->
            if disposed then
                raise (ObjectDisposedException(nameof AomSession))

            heap.BeginCall()

            try
                action.Invoke(first, second, third)
            with error ->
                heap.EndCall(0) |> ignore
                reraise ()

            heap.EndCall(0) |> ignore)

    member _.InvokeVoid(name: string, args: int[]) =
        if disposed then
            raise (ObjectDisposedException(nameof AomSession))

        if isNull (box args) then
            invalidArg "args" "must not be null"

        heap.BeginCall()

        try
            match args.Length with
            | 0 -> (getAction0 name).Invoke()
            | 1 -> (getAction1 name).Invoke(args.[0])
            | 2 -> (getAction2 name).Invoke(args.[0], args.[1])
            | 3 -> (getAction3 name).Invoke(args.[0], args.[1], args.[2])
            | _ -> raise (ArgumentException("AomSession.InvokeVoid supports between 0 and 3 i32 arguments"))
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
