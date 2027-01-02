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

`yenrun --version` prints the assembly informational version, including source
revision metadata (`0.1.0+<commit>`), so host builds can be distinguished even
while the semantic version remains `0.1.0`. The same build metadata is embedded
in packed host executables.

## Run a module

```sh
dotnet run --project src/Yenrun.Cli -c Release -- run hello.wasm
```

Options:

- `--fuel N` — fuel budget for the single `_start` call (default `1000000`);
- `--max-memory-mib N` — linear memory ceiling (default `64`).
- `--no-fuel` — disable fuel instrumentation for throughput benchmarks (use
  explicit memory and process timeouts instead);
- `--signals-traps` — opt into Wasmtime's signals-based trap handling. This is a
  throughput option for compatible hosts; some native apphosts/hardware
  shadow-stack configurations require the default explicit checks.

Exit code is `0` on success and `1` when instantiation, execution, or a trap
fails. `console_print` goes to stdout; `console_warning` and `console_error`
go to stderr with a `warning: ` / `error: ` prefix. `console_read` reads one
line from standard input for `console:read()`. `console_beep` plays a tone via
`Console.Beep` on Windows and falls back to a terminal bell elsewhere.

`console_control` implements the interactive terminal commands. Raw mode and
echo are applied through `termios` on Unix and the Windows Console API; raw mode
keeps Ctrl+C as a process interrupt. `enableVt` enables virtual-terminal
processing on Windows console output. Original input/output modes are restored
when the module finishes, on traps, and on Ctrl+C, and a reset sequence is
emitted when the host changed terminal state.

## Benchmarking

The cross-language [benchmark suite](https://github.com/Yenscript/benchmark)
measures Yenscript through Yenrun in throughput mode:

```sh
yenrun run program.wasm --no-fuel --signals-traps --max-memory-mib 512
```

`--no-fuel` removes fuel-metering overhead and `--signals-traps` opts into
Wasmtime's signal-based trap handling; the suite enforces its own process
timeout and memory ceiling. The harness records the host revision printed by
`yenrun --version`, so results can be tied to a specific Yenrun build. The
suite covers Yenscript, C#, F#, Java, Kotlin, Lua, Python, Ruby, JavaScript,
PHP, VBScript, and PowerShell across recursive, loop, array, string, dispatch,
collection, record, sort, prime-sieve, and matrix workloads.

The host inspects `Module.Imports` and registers only the callbacks and helpers
the module actually imports. Modules that use only `console_print` avoid the
operating-system caches, host-compatibility callbacks and AOM heap allocation,
which keeps short benchmark runs dominated by the workload rather than host
setup.

## Build a module into an executable

`yenrun build` appends a wasm module to a standalone host executable. The target
defaults to the current system and can be selected explicitly:

```sh
yenrun build hello.wasm -o hello
yenrun build hello.wasm --target linux-x64 -o hello-linux
yenrun build osx-arm64 hello.wasm -o hello-macos
```

Supported targets are `win-x64`, `linux-x64`, `osx-x64`, and `osx-arm64`;
`win`/`windows`, `linux`, and `mac`/`macos` are accepted as aliases (macOS maps
to `osx-arm64`). The default output name follows the target: `hello.exe` for
Windows and `hello` for Linux/macOS. The old `pack` command is kept as an alias
for `build`.

Because the wasm payload is identical on every platform, cross-target packaging
only needs a host executable for the requested target. `yenrun` looks for one in:

1. `--host <path>`;
2. `YENRUN_HOSTS_DIR/<target>/yenrun[.exe]`;
3. `hosts/<target>/yenrun[.exe]` next to the current `yenrun` executable;
4. `artifacts/hosts/<target>/yenrun[.exe]` in the current directory.

When the target matches the current system and `yenrun` is already a published
single-file executable, it uses itself. A framework-dependent `dotnet run` build
therefore needs `--host` or a host bundle. On Windows a generated Linux/macOS
file has no Unix executable bit until it is transferred to a Unix filesystem
and marked executable (for example `chmod +x hello`); release archives preserve
the mode.

Build stages are printed to stderr:

```text
[1/6] read wasm module
[2/6] validate wasm module
[3/6] resolve host executable for <rid>
[4/6] read host executable
[5/6] append wasm payload
[6/6] write packed executable
```

`--fuel N --max-memory-mib N` bakes resource defaults into the executable:

```sh
yenrun build loop.wasm -o loop.exe --fuel 4000000000 --max-memory-mib 128
./loop.exe   # runs with the baked defaults, no environment needed
```

Packed programs read `YENRUN_FUEL` and `YENRUN_MAX_MEMORY_MIB` from the
environment if they are set to positive integers; the environment overrides the
baked values, which override the built-in defaults (1000000 fuel, 64 MiB).

`yenrun info <file>` reports whether a file carries an embedded module, its size,
and any baked resource defaults.

## Release artifacts and cross-platform hosts

`python scripts/publish.py` builds single-file self-contained hosts for all four
targets into `artifacts/hosts/<rid>/` and creates per-platform release bundles
in `artifacts/release/`:

- `yenrun-win-x64.zip`;
- `yenrun-linux-x64.tar.gz`;
- `yenrun-osx-x64.tar.gz`;
- `yenrun-osx-arm64.tar.gz`;
- `SHA256SUMS.txt`.

Each bundle contains the `yenrun` CLI for that platform, `LICENSE`, `README.md`,
and `hosts/win-x64`, `hosts/linux-x64`, `hosts/osx-x64`, and `hosts/osx-arm64`.
Thus the Windows bundle can build Linux and macOS executables, the Linux bundle
can build Windows and macOS executables, and the macOS bundle can build Windows
and Linux executables. The generated hosts use the trimmed .NET single-file
self-contained runtime; they do not require .NET on the target machine. The
native Wasmtime engine is the largest remaining component of the published
executable.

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
  `(i32 ptr, i32 capacity) -> i32`, `env.console_write` as
  `(i32 ptr, i32 byteLength) -> ()`, `env.console_control(command: i32, argument: i32) -> i32`,
  and `env.console_beep` as
  `(i32 milliseconds, i32 frequency) -> ()`, the color getters/setters
  `env.console_get_background_color`, `env.console_set_background_color`,
  `env.console_get_text_color`, `env.console_set_text_color`, and
  `env.console_reset_color`, plus `env.random_bits() -> i32` (only the imports
  actually declared are required by Wasmtime; Yenrun always provides these
  eleven), and the `operating_system` callbacks `env.os_args_count`,
  `env.os_arg_length`, `env.os_arg_byte`, `env.os_env_length`, `env.os_env_byte`,
  `env.os_cwd_length`, `env.os_cwd_byte`, `env.os_chdir`, `env.os_now_seconds`,
  `env.os_monotonic_millis`, `env.os_monotonic_micros`, `env.os_sleep_millis`, and
  `env.os_exit`;
- export `memory` and `_start() -> ()`.

`_start` is invoked exactly once. The instance is discarded afterwards; Yenrun
has no WASI, no filesystem/network capabilities, no garbage collector, and no
source mapping yet. Modules that import additional package functions will fail
to instantiate with a missing-import error. Memory and fuel limits are enforced
by the store; a trap or out-of-fuel condition is reported on stderr with exit
code `1` and the instance is not reused.

For fixture compatibility Yenrun also provides optional host-module imports:
`host.add(a: i32, b: i32) -> i32`, `host.identity(value: i32) -> i32`,
`host.record(ptr: i32, len: i32) -> ()`, and the `host.counter_*` functions
(`counter_create`, `counter_default`, `counter_get`, `counter_set`,
`counter_add`). They are only linked when a module imports them; `host.record`
decodes the UTF-8 string and prints `record: <text>` to stdout.

`run` accepts program arguments after `--`; the `operating_system` package can use
`os:args()` and `os:exit(code)`. Packed executables pass command-line arguments to
the embedded module, and `os:exit` terminates with the requested process code.

## Host-side object manager (host module `aom`)

Yenrun also provides an optional host-side object manager through host imports
in module `aom`. Yenscript exposes it through built-in namespaces: `mom` in MOM
(integer handles) and `aom` in AOM (`AomHandle`). It manages explicit host
objects with deterministic reference counts; it is not a Yenscript
memory-management mode. Yenscript has exactly two deterministic ownership modes:
**AOM** (`@AutomaticOwnershipManagement;`, compiler-managed reference counting
for ordinary strings, tables, and `@managed` handles) and **MOM**
(`@ManualOwnershipManagement;`, manual ownership). The host `aom` module is
orthogonal to that ownership choice and is only used by modules that reference
`mom.*` or `aom.*`.

The host namespace is **opt-in**: a module that does not use `mom.*` or `aom.*`
does not create host objects, and Yenrun does not convert its strings, tables,
or allocations. To use the host object manager, call the appropriate built-in
namespace and follow its ownership rules. No package manifest or import is
required:

```yenscript
fn main() {
    const object: int = mom:newObject();
}
```

In MOM (`@ManualOwnershipManagement;`, the default), `mom:newObject()` and the
other host calls use integer handles. In AOM (`@AutomaticOwnershipManagement;`)
the `aom` namespace returns `AomHandle` and the compiler inserts
`retain`/`release`/`adopt`/`publish` automatically:

```yenscript
@AutomaticOwnershipManagement;

export fn makePair(): AomHandle {
    return aom:newObject();
}
```

The runtime ABI is hosted by Yenrun itself; no extra shared library is needed.
`aom.*` host imports are emitted only for modules that use a handle namespace.

Yenscript modules select AOM with `@AutomaticOwnershipManagement;`. Ordinary
strings and tables are managed by the compiler without using a handle namespace;
`@managed` native handle types additionally use Yenrun's `aom` host imports
(`retain`/`release`/`adopt`/`publish`). Both Yenscript ownership modes and this
host object manager are deterministic; none uses a GC.

This host object manager is *not a garbage collector*: there is no tracing,
mark/sweep, or background collection. Objects are destroyed immediately when
their last strong reference is released; slots are reused; strong cycles are
rejected and cyclic graphs use weak fields. Host root sets cover event-handler
and coroutine-style lifetimes. `yenrun run` executes `_start` once and has no
host root API; long-running hosts use `AomSession`.

The ABI is exposed through `aom.*` imports; the Yenscript compiler provides the
`aom`/`mom` namespaces. Modules that do not use them run unchanged. See
[docs/aom.md](docs/aom.md) for the quick-start checklist, ABI,
ownership rules, limitations, and tests. The test module is compiled from
`examples/aom/main.ys`; `examples/aom/auto.ys` demonstrates `AomHandle`.

## Tests

`tests/Yenrun.Tests/fixtures` contains wasm modules compiled with Yenscript/WABT
and small hand-written AOM fixtures: `hello.wasm` (console output), `trap.wasm`
(integer division trap), `loop.wasm` (infinite loop for the fuel limit),
`aom-api.wasm` (hand-written AOM ABI module, source in `aom-api.wat`), and
`aom-yenscript.wasm` (compiled from `examples/aom/main.ys` with the AOM package).

## License

[MIT](LICENSE). Copyright (c) 2026 CopperIron8.
