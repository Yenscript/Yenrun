namespace Yenrun.Core

open System
open System.Runtime.InteropServices

/// Process-terminal state used by the console control bridge. Raw mode keeps
/// Ctrl+C as a process signal (ISIG / ENABLE_PROCESSED_INPUT) while disabling
/// canonical line buffering and echo; echo can be toggled independently.
module Terminal =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private TermiosLinux =
        val mutable c_iflag: uint32
        val mutable c_oflag: uint32
        val mutable c_cflag: uint32
        val mutable c_lflag: uint32
        val mutable c_line: byte

        [<MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)>]
        val mutable c_cc: byte[]

        val mutable c_ispeed: uint32
        val mutable c_ospeed: uint32

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private TermiosDarwin =
        val mutable c_iflag: uint64
        val mutable c_oflag: uint64
        val mutable c_cflag: uint64
        val mutable c_lflag: uint64

        [<MarshalAs(UnmanagedType.ByValArray, SizeConst = 20)>]
        val mutable c_cc: byte[]

        val mutable c_ispeed: uint64
        val mutable c_ospeed: uint64

    module private LinuxNative =
        [<DllImport("libc", SetLastError = true)>]
        extern int tcgetattr(int fd, TermiosLinux& termios)

        [<DllImport("libc", SetLastError = true)>]
        extern int tcsetattr(int fd, int optionalActions, TermiosLinux& termios)

    module private DarwinNative =
        [<DllImport("libSystem.dylib", SetLastError = true)>]
        extern int tcgetattr(int fd, TermiosDarwin& termios)

        [<DllImport("libSystem.dylib", SetLastError = true)>]
        extern int tcsetattr(int fd, int optionalActions, TermiosDarwin& termios)

    module private WindowsNative =
        [<DllImport("kernel32.dll", SetLastError = true)>]
        extern nativeint GetStdHandle(int nStdHandle)

        [<DllImport("kernel32.dll", SetLastError = true)>]
        extern int GetConsoleMode(nativeint hConsoleHandle, uint32& lpMode)

        [<DllImport("kernel32.dll", SetLastError = true)>]
        extern int SetConsoleMode(nativeint hConsoleHandle, uint32 dwMode)

    let private standardInputHandle = -10
    let private standardOutputHandle = -11

    let private enableLineInput = 0x0002u
    let private enableEchoInput = 0x0004u
    let private enableVirtualTerminalProcessing = 0x0004u

    type internal UnixFlags =
        { Icanon: uint64
          Echo: uint64
          Echonl: uint64
          Iexten: uint64
          Icrnl: uint64
          Inlcr: uint64
          Igncr: uint64
          Ixon: uint64
          Vmin: int
          Vtime: int }

    let internal unixFlags (macOS: bool) =
        if macOS then
            { Icanon = 0x100UL
              Echo = 0x8UL
              Echonl = 0x40UL
              Iexten = 0x400UL
              Icrnl = 0x100UL
              Inlcr = 0x40UL
              Igncr = 0x80UL
              Ixon = 0x200UL
              Vmin = 16
              Vtime = 17 }
        else
            { Icanon = 0x2UL
              Echo = 0x8UL
              Echonl = 0x40UL
              Iexten = 0x8000UL
              Icrnl = 0x100UL
              Inlcr = 0x40UL
              Igncr = 0x80UL
              Ixon = 0x400UL
              Vmin = 6
              Vtime = 5 }

    let internal unixLFlagAfter (flags: UnixFlags) (original: uint64) (raw: bool) (echoEnabled: bool) =
        let mutable value = original

        if raw then
            value <-
                value
                &&& ~~~(flags.Icanon ||| flags.Echo ||| flags.Echonl ||| flags.Iexten)

        if echoEnabled then
            value <- value ||| flags.Echo
        else
            value <- value &&& ~~~(flags.Echo ||| flags.Echonl)

        value

    let internal unixIFlagAfter (flags: UnixFlags) (original: uint64) (raw: bool) =
        if raw then
            original
            &&& ~~~(flags.Icrnl ||| flags.Inlcr ||| flags.Igncr ||| flags.Ixon)
        else
            original

    let internal windowsInputModeAfter (original: uint32) (raw: bool) (echoEnabled: bool) =
        let mutable value = original

        if raw then
            value <- value &&& ~~~(enableLineInput ||| enableEchoInput)

        if echoEnabled then
            value <- value ||| enableEchoInput
        else
            value <- value &&& ~~~enableEchoInput

        value

    type private UnixSnapshot =
        { IFlag: uint64
          OFlag: uint64
          CFlag: uint64
          LFlag: uint64
          CC: byte[]
          ISpeed: uint64
          OSpeed: uint64 }

    let mutable private originalUnix: UnixSnapshot option = None
    let mutable private originalWindowsInput: uint32 option = None
    let mutable private originalWindowsOutput: uint32 option = None
    let mutable private rawMode = false
    let mutable private echoOverride: bool option = None
    let mutable private vtEnabled = false
    let mutable private inputModeChanged = false
    let mutable private outputModeChanged = false
    let mutable private terminalChanged = false
    let mutable private handlersRegistered = false

    let private inputIsTerminal () = not Console.IsInputRedirected
    let private outputIsTerminal () = not Console.IsOutputRedirected

    let private readUnixSnapshot () =
        try
            if OperatingSystem.IsMacOS() then
                let mutable value = Unchecked.defaultof<TermiosDarwin>

                if DarwinNative.tcgetattr(0, &value) = 0 then
                    Some
                        { IFlag = value.c_iflag
                          OFlag = value.c_oflag
                          CFlag = value.c_cflag
                          LFlag = value.c_lflag
                          CC =
                              if obj.ReferenceEquals(value.c_cc, null) then
                                  [||]
                              else
                                  Array.copy value.c_cc
                          ISpeed = value.c_ispeed
                          OSpeed = value.c_ospeed }
                else
                    None
            elif OperatingSystem.IsLinux() then
                let mutable value = Unchecked.defaultof<TermiosLinux>

                if LinuxNative.tcgetattr(0, &value) = 0 then
                    Some
                        { IFlag = uint64 value.c_iflag
                          OFlag = uint64 value.c_oflag
                          CFlag = uint64 value.c_cflag
                          LFlag = uint64 value.c_lflag
                          CC =
                              if obj.ReferenceEquals(value.c_cc, null) then
                                  [||]
                              else
                                  Array.copy value.c_cc
                          ISpeed = uint64 value.c_ispeed
                          OSpeed = uint64 value.c_ospeed }
                else
                    None
            else
                None
        with _ ->
            None

    let private writeUnixSnapshot (snapshot: UnixSnapshot) =
        try
            if OperatingSystem.IsMacOS() then
                if snapshot.CC.Length <> 20 then
                    false
                else
                    let mutable value = Unchecked.defaultof<TermiosDarwin>
                    value.c_iflag <- snapshot.IFlag
                    value.c_oflag <- snapshot.OFlag
                    value.c_cflag <- snapshot.CFlag
                    value.c_lflag <- snapshot.LFlag
                    value.c_cc <- Array.copy snapshot.CC
                    value.c_ispeed <- snapshot.ISpeed
                    value.c_ospeed <- snapshot.OSpeed
                    DarwinNative.tcsetattr(0, 0, &value) = 0
            elif OperatingSystem.IsLinux() then
                if snapshot.CC.Length <> 32 then
                    false
                else
                    let mutable value = Unchecked.defaultof<TermiosLinux>
                    value.c_iflag <- uint32 snapshot.IFlag
                    value.c_oflag <- uint32 snapshot.OFlag
                    value.c_cflag <- uint32 snapshot.CFlag
                    value.c_lflag <- uint32 snapshot.LFlag
                    value.c_cc <- Array.copy snapshot.CC
                    value.c_ispeed <- uint32 snapshot.ISpeed
                    value.c_ospeed <- uint32 snapshot.OSpeed
                    LinuxNative.tcsetattr(0, 0, &value) = 0
            else
                false
        with _ ->
            false

    let private ensureUnixSnapshot () =
        match originalUnix with
        | Some snapshot -> Some snapshot
        | None ->
            let captured = readUnixSnapshot ()
            originalUnix <- captured
            captured

    let private applyUnix () =
        match ensureUnixSnapshot () with
        | None -> false
        | Some original ->
            let flags = unixFlags (OperatingSystem.IsMacOS())

            let echoEnabled =
                echoOverride
                |> Option.defaultValue (if rawMode then false else (original.LFlag &&& flags.Echo) <> 0UL)

            let controlChars = Array.copy original.CC

            if rawMode then
                if flags.Vmin >= 0 && flags.Vmin < controlChars.Length then
                    controlChars.[flags.Vmin] <- 1uy

                if flags.Vtime >= 0 && flags.Vtime < controlChars.Length then
                    controlChars.[flags.Vtime] <- 0uy

            let snapshot =
                { original with
                    IFlag = unixIFlagAfter flags original.IFlag rawMode
                    LFlag = unixLFlagAfter flags original.LFlag rawMode echoEnabled
                    CC = controlChars }

            let applied = writeUnixSnapshot snapshot

            if applied then
                inputModeChanged <- true
                terminalChanged <- true

            applied

    let private readWindowsInputMode () =
        if not (inputIsTerminal ()) then
            None
        else
            try
                let handle = WindowsNative.GetStdHandle(standardInputHandle)

                if handle = IntPtr(-1) then
                    None
                else
                    let mutable mode = 0u

                    if WindowsNative.GetConsoleMode(handle, &mode) <> 0 then
                        Some mode
                    else
                        None
            with _ ->
                None

    let private writeWindowsInputMode (mode: uint32) =
        try
            let handle = WindowsNative.GetStdHandle(standardInputHandle)

            handle <> IntPtr(-1)
            && WindowsNative.SetConsoleMode(handle, mode) <> 0
        with _ ->
            false

    let private readWindowsOutputMode () =
        if not (outputIsTerminal ()) then
            None
        else
            try
                let handle = WindowsNative.GetStdHandle(standardOutputHandle)

                if handle = IntPtr(-1) then
                    None
                else
                    let mutable mode = 0u

                    if WindowsNative.GetConsoleMode(handle, &mode) <> 0 then
                        Some mode
                    else
                        None
            with _ ->
                None

    let private writeWindowsOutputMode (mode: uint32) =
        try
            let handle = WindowsNative.GetStdHandle(standardOutputHandle)

            handle <> IntPtr(-1)
            && WindowsNative.SetConsoleMode(handle, mode) <> 0
        with _ ->
            false

    let private ensureWindowsInputMode () =
        match originalWindowsInput with
        | Some mode -> Some mode
        | None ->
            let captured = readWindowsInputMode ()
            originalWindowsInput <- captured
            captured

    let private ensureWindowsOutputMode () =
        match originalWindowsOutput with
        | Some mode -> Some mode
        | None ->
            let captured = readWindowsOutputMode ()
            originalWindowsOutput <- captured
            captured

    let private applyWindowsInput () =
        match ensureWindowsInputMode () with
        | None -> false
        | Some original ->
            let echoEnabled =
                echoOverride
                |> Option.defaultValue (if rawMode then false else (original &&& enableEchoInput) <> 0u)

            let applied =
                writeWindowsInputMode (windowsInputModeAfter original rawMode echoEnabled)

            if applied then
                inputModeChanged <- true
                terminalChanged <- true

            applied

    let isTty () =
        if OperatingSystem.IsWindows() then
            (readWindowsInputMode ()).IsSome && (readWindowsOutputMode ()).IsSome
        else
            inputIsTerminal () && outputIsTerminal ()

    let supportsAnsi () =
        if not (outputIsTerminal ()) then
            false
        elif OperatingSystem.IsWindows() then
            match readWindowsOutputMode () with
            | None -> false
            | Some mode when (mode &&& enableVirtualTerminalProcessing) <> 0u -> true
            | Some mode ->
                let probe = mode ||| enableVirtualTerminalProcessing
                let supported = writeWindowsOutputMode probe

                if supported then
                    writeWindowsOutputMode mode |> ignore

                supported
        else
            not (String.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase))

    let restore () =
        if terminalChanged && outputIsTerminal () then
            let canEmitAnsi =
                if OperatingSystem.IsWindows() then
                    vtEnabled || supportsAnsi ()
                else
                    true

            if canEmitAnsi then
                try
                    Console.Out.Write("\u001b[?1049l\u001b[0m\u001b[?25h")
                    Console.Out.Flush()
                with _ ->
                    ()

        if OperatingSystem.IsWindows() then
            if inputModeChanged then
                match originalWindowsInput with
                | Some mode -> writeWindowsInputMode mode |> ignore
                | None -> ()

            if outputModeChanged then
                match originalWindowsOutput with
                | Some mode -> writeWindowsOutputMode mode |> ignore
                | None -> ()
        else
            match originalUnix with
            | Some snapshot -> writeUnixSnapshot snapshot |> ignore
            | None -> ()

        originalUnix <- None
        originalWindowsInput <- None
        originalWindowsOutput <- None
        rawMode <- false
        echoOverride <- None
        vtEnabled <- false
        inputModeChanged <- false
        outputModeChanged <- false
        terminalChanged <- false

    let private ensureHandlers () =
        if not handlersRegistered then
            handlersRegistered <- true
            Console.CancelKeyPress.Add(fun _ -> restore ())
            AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> restore ())
            AppDomain.CurrentDomain.UnhandledException.Add(fun _ -> restore ())

    let setRawMode (enabled: bool) =
        ensureHandlers ()
        if not (inputIsTerminal ()) then
            false
        else
            rawMode <- enabled

            if OperatingSystem.IsWindows() then
                applyWindowsInput ()
            else
                applyUnix ()

    let setEcho (enabled: bool) =
        ensureHandlers ()
        if not (inputIsTerminal ()) then
            false
        else
            echoOverride <- Some enabled

            if OperatingSystem.IsWindows() then
                applyWindowsInput ()
            else
                applyUnix ()

    let enableVt () =
        ensureHandlers ()
        if not (outputIsTerminal ()) then
            false
        elif OperatingSystem.IsWindows() then
            match ensureWindowsOutputMode () with
            | None -> false
            | Some _ ->
                match readWindowsOutputMode () with
                | None -> false
                | Some current when (current &&& enableVirtualTerminalProcessing) <> 0u ->
                    vtEnabled <- true
                    terminalChanged <- true
                    true
                | Some current ->
                    let applied =
                        writeWindowsOutputMode (current ||| enableVirtualTerminalProcessing)

                    if applied then
                        vtEnabled <- true
                        outputModeChanged <- true
                        terminalChanged <- true

                    applied
        else
            let supported = supportsAnsi ()
            if supported then
                vtEnabled <- true
                terminalChanged <- true
            supported
