# Yenrun

A small test host for [Yenscript](https://github.com/Yenscript/Yenscript) WebAssembly modules.

- `Yenrun.Core` (F#) embeds Wasmtime and runs one module instance.
- `Yenrun.Cli` (C#) is the `yenrun` command: it runs `.wasm` files and **packs a
  host executable + wasm module into a single executable** that runs the module
  when started.

Licensed under the MIT License. This is a test host, not a production runtime.

## Requirements

- .NET 10 SDK to build.
- No WABT or WASI at runtime; the wasm module is supplied by the Yenscript
  compiler.

## Build and test

```sh
dotnet restore Yenrun.sln
dotnet build Yenrun.sln -c Release -warnaserror
dotnet test Yenrun.sln -c Release --no-build
```

## Run a module

```sh
dotnet run --project src/Yenrun.Cli -c Release -- run hello.wasm
```

Options:

- `--fuel N` — fuel budget for the single `_start` call (default `1000000`);
- `--max-memory-mib N` — linear memory ceiling (default `64`).

Exit code is `0` on success and `1` when instantiation, execution, or a trap
fails. `console_print` goes to stdout; `console_warning` and `console_error`
go to stderr with a `warning: ` / `error: ` prefix. `console_read` reads one
line from standard input for `console:read()`. `console_beep` plays a tone via
`Console.Beep` on Windows and falls back to a terminal bell elsewhere.

## Pack a module into an executable

Build a self-contained single-file host first, then use it to pack modules:

```sh
dotnet publish src/Yenrun.Cli/Yenrun.Cli.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/publish/win-x64

artifacts/publish/win-x64/yenrun.exe pack hello.wasm -o hello.exe
./hello.exe
```

On Linux/macOS use the matching runtime identifier (`linux-x64`, `osx-arm64`, ...)
and a host without the `.exe` suffix. `pack` appends the wasm module to a copy of
the current host; the packed program is standalone and does not need the `.wasm`
file, the .NET runtime, or `yenrun` beside it. `pack` prints its stages to stderr:

```text
[1/6] read wasm module
[2/6] validate wasm module
[3/6] resolve host executable
[4/6] read host executable
[5/6] append wasm payload
[6/6] write packed executable
```

`pack` refuses to use a framework-dependent host (one that needs a side-by-side
`.dll`); pass `--host <path-to-single-file-yenrun>` to pack from another build.

`pack --fuel N --max-memory-mib N` bakes resource defaults into the executable:

```sh
yenrun pack loop.wasm -o loop.exe --fuel 4000000000 --max-memory-mib 128
./loop.exe   # runs with the baked defaults, no environment needed
```

Packed programs read `YENRUN_FUEL` and `YENRUN_MAX_MEMORY_MIB` from the
environment if they are set to positive integers; the environment overrides the
baked values, which override the built-in defaults (1000000 fuel, 64 MiB).

`yenrun info <file>` reports whether a file carries an embedded module, its size,
and any baked resource defaults.

## Payload format

The packed executable is the host bytes followed by the wasm module and a trailer.
Format v1 ends with an 8-byte little-endian wasm length and the 8-byte ASCII magic
`YENRUN01`. Format v2 (`YENRUN02`) inserts two little-endian i64 fields before the
length — baked fuel and max memory MiB (0 = unset) — and is written when `pack`
receives `--fuel`/`--max-memory-mib`. New hosts read both formats; packing strips a
previous payload first, so repacking is safe. The host reads the trailer from its
own executable, checks the length, and runs the slice.

## Host contract

A module must:

- import `env.console_print`, `env.console_warning`, `env.console_error` as
  `(i32 ptr, i32 byteLength) -> ()`, `env.console_read` as
  `(i32 ptr, i32 capacity) -> i32`, and `env.console_beep` as
  `(i32 milliseconds, i32 frequency) -> ()`, the color getters/setters
  `env.console_get_background_color`, `env.console_set_background_color`,
  `env.console_get_text_color`, `env.console_set_text_color`, and
  `env.console_reset_color`, plus `env.random_bits() -> i32` (only the imports
  actually declared are required by Wasmtime; Yenrun always provides these
  eleven), and the `operating_system` callbacks `env.os_args_count`,
  `env.os_arg_length`, `env.os_arg_byte`, `env.os_env_length`, `env.os_env_byte`,
  `env.os_cwd_length`, `env.os_cwd_byte`, `env.os_chdir`, `env.os_now_seconds`,
  `env.os_monotonic_millis`, `env.os_sleep_millis`, and `env.os_exit`;
- export `memory` and `_start() -> ()`.

`_start` is invoked exactly once. The instance is discarded afterwards; Yenrun
has no WASI, no filesystem/network capabilities, no garbage collector, and no
source mapping yet. Modules that import additional package functions will fail
to instantiate with a missing-import error. Memory and fuel limits are enforced
by the store; a trap or out-of-fuel condition is reported on stderr with exit
code `1` and the instance is not reused.

`run` accepts program arguments after `--`; the `operating_system` package can use
`os:args()` and `os:exit(code)`. Packed executables pass command-line arguments to
the embedded module, and `os:exit` terminates with the requested process code.

## AOM: deterministic object management

Yenrun also provides **AOM**, an optional host-side object manager. AOM is
**opt-in**: a module that does not import `aom.*` uses the ordinary Yenscript
linear-memory allocator, and Yenrun does not automatically convert its strings,
tables, or allocations. To use AOM, import the `aom` package explicitly and
follow its ownership rules.

Yenscript modules can opt into compiler-generated ownership with
`@AutomaticOwnershipManagment;`. Ordinary strings and tables are managed without
importing AOM; `@managed` native handle types additionally use Yenrun AOM
imports (`retain`/`release`/`adopt`/`publish`), with an example in
`examples/aom/aom-auto.ysp`. It is still deterministic reference counting
without GC.

AOM is *not a garbage collector*: there is no tracing, mark/sweep, or background
collection. Objects are destroyed immediately when their last strong reference
is released; slots are reused; strong cycles are rejected and cyclic graphs use
weak fields. Host root sets cover event-handler and coroutine-style lifetimes.
`yenrun run` executes `_start` once and has no host root API; long-running hosts
use `AomSession`.

The ABI is exposed through `aom.*` imports and does not require Yenscript
language or compiler changes. Legacy modules do not import it and run unchanged.
See [docs/aom.md](docs/aom.md) for the quick-start checklist, ABI, ownership
rules, limitations, tests, and the benchmark against the legacy Yenrun path. A
Yenscript package using the ABI is in `examples/aom/aom.ysp`; its test module is
compiled from `examples/aom/main.ys`.

## Tests

`tests/Yenrun.Tests/fixtures` contains wasm modules compiled with Yenscript/WABT
and small hand-written AOM fixtures: `hello.wasm` (console output), `trap.wasm`
(integer division trap), `loop.wasm` (infinite loop for the fuel limit),
`aom-api.wasm` (hand-written AOM ABI module, source in `aom-api.wat`), and
`aom-yenscript.wasm` (compiled from `examples/aom/main.ys` with the AOM package).

## License

[MIT](LICENSE). Copyright (c) 2026 CopperIron8.
