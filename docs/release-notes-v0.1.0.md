# Yenrun v0.1.0 release notes

Yenrun is the test host and standalone executable packer for Yenscript
WebAssembly modules.

## Highlights

- Run core WebAssembly modules with a deterministic fuel limit and memory ceiling.
- Pack a `.wasm` module into a standalone executable for Windows, Linux, or macOS.
- `yenrun build <wasm> --target <rid>` (or `yenrun build <rid> <wasm>`) selects the
  target explicitly; the target defaults to the current system. `pack` remains a
  compatibility alias.
- Supported targets: `win-x64`, `linux-x64`, `osx-x64`, and `osx-arm64`. Release
  bundles for every platform contain the CLI for that platform plus host
  executables for all four targets, so cross-target packing works without a
  cross-compiler.
- Built-in `aom` host object manager with deterministic reference counting, weak
  fields, host root sets, and `AomSession` for long-running hosts. AOM is
  opt-in and has no garbage collector.
- Host compatibility imports for the M1 fixture suite (`external`, `objects`,
  and `package-code`).
- Host implementation of the expanded Yenscript console ABI:
  `env.console_write` for newline-free output and `env.console_control` for
  terminal size/TTY queries, key polling, flush, raw/echo control hooks, and
  ANSI capability reporting.
- The Yenrun test suite includes a 1000-frame Yen3D software-render fixture
  running under a 64 MiB memory ceiling to guard long-running managed record
  and table workloads.

## Yenscript integration

Yenrun's AOM ABI is exposed by the built-in `aom` namespace in the Yenscript
compiler. No `aom.ysp`/`aom-auto.ysp` package or `using` declaration is needed:

```yenscript
@AutomaticOwnershipManagement;

export fn makePair(): AomHandle {
    return aom:newObject();
}
```

MOM (`@ManualOwnershipManagement;`, the default) uses integer AOM handles; AOM
(`@AutomaticOwnershipManagement;`) uses `AomHandle` and the compiler inserts
retain/release operations. `aom.*` host imports are emitted only for modules that
actually use the namespace. The host `aom` namespace is separate from these two
Yenscript ownership modes.

## Requirements and compatibility

- Build from source with the .NET 10 SDK.
- Published hosts are self-contained single-file executables; the target
  machine does not need a .NET runtime.
- The packed module payload is platform independent.
- Modules must export `memory` and `_start`, and provide the host imports they
  use. Yenrun hosts console, random, operating-system, AOM, and M1 compatibility
  imports.

## Not included in v0.1

- WASI, filesystem/network capabilities, threads, async/await, or an event
  runtime.
- Garbage collection; AOM is deterministic reference counting.
- Built-in macOS compiler publication; Yenrun ships macOS host bundles only.

## Validation

- `tests/Yenrun.Tests` covers runtime, payload formats, AOM, and CLI-independent
  behavior.
- Release bundles contain `LICENSE`, `README.md`, the platform CLI, and
  `hosts/<rid>/` for all supported targets.
- `SHA256SUMS.txt` accompanies the generated release archives.
