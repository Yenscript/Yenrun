# AOM: host-side object lifetime management

AOM is Yenrun's optional host-side object manager. It is **not a garbage
collector**: there is no mark/sweep, no tracing, no background collector, and no
`collect` operation. Object lifetime is deterministic and is governed by
reference counts, strong/weak fields, and host root sets. An object is destroyed
immediately when its last strong reference is released.

AOM is implemented in `Yenrun.Core` only. It does not require changes to the
Yenscript language, compiler, or existing user source. Legacy modules keep their
current linear-memory allocation behavior and remain compatible.

## Is AOM automatic?

**No. AOM is available in Yenrun, but a program opts in explicitly.**

- If a module does not import `aom.*`, it uses the legacy Yenscript
  linear-memory allocator. Yenrun does not intercept `alloc`/`free`, convert the
  module's strings/tables, or apply reference counting to them.
- A module opts in by importing functions from `"aom"`. A Yenscript program can
  use the ordinary `.ysp` package in `examples/aom/aom.ysp`; no compiler or build
  change is required. Yenrun already registers the host imports.
- Yenscript files that start with `@AutomaticOwnershipManagment;` automatically
  manage ordinary `string` and `table<T>` values without importing AOM. Native
  types marked `@managed` use compiler-generated AOM ownership through the
  optional `examples/aom/aom-auto.ysp` package.
- AOM objects are separate host-side objects, not Yenscript `table<T>` or string
  values. Converting between them requires explicit ABI calls.
- AOM is deterministic reference counting, not a garbage collector. Follow the
  ownership rules below: handles returned by creation/read operations are owned;
  store them in an object/array/root set or release them. Temporary handles are
  released when the exported call returns. Strong cycles trap; represent cycles
  with weak fields.
- `yenrun run` calls `_start` once and has no host root API. For long-running or
  event-handler lifetimes, create an `AomSession` and use root sets from the host.

Minimal opt-in module:

```yenscript
using package "aom.ysp" as aom;

export fn tick(root: int) {
    aom:newLinkedChildVoid(root, 0, 0, 0);
}
```

Host-side session:

```csharp
using var session = new AomSession(
    wasmBytes, fuel: 10_000_000_000, maxMemoryMiB: 256, maxObjects: 10_000,
    TextWriter.Null, TextWriter.Null);

var heap = session.Heap;
var roots = heap.CreateRootSet();
var root = heap.CreateObject();
roots.Add(root);

session.InvokeVoid("tick", [root]);

// The graph is destroyed immediately when the last root is released.
roots.Remove(root);
```

Before using AOM, check:

- Do not expect automatic GC or automatic conversion of Yenscript tables/strings.
  Automatic ownership mode manages ordinary tables/strings in the Yenscript
  runtime and `@managed` native handles through AOM imports.
- Release or root every owned handle; do not use a handle after releasing it.
- Do not keep a temporary handle after the exported call returns unless it was
  stored in a strong field/array or transferred into a root set.
- Use weak fields for parent/back references; strong cycles are rejected.
- Use `AomSession` when the host must control lifetimes across multiple calls.

## Why this is not transparent for legacy modules

The existing Yenscript ABI exports `alloc`/`free`, but generated code owns the
allocator internally and exposes no root set, stack maps, or allocation hooks.
Strings and tables are raw references in linear memory, so a host cannot know
which of them are still reachable between exported calls. Safely collecting them
would require ABI/compiler cooperation (allocation imports and root information),
which is outside AOM's no-compiler-change scope.

AOM therefore manages a separate host object heap. Modules opt in by importing
the `aom.*` host functions; existing modules without those imports behave
exactly as before. A new Yenscript program can use AOM without compiler changes
through a normal `.ysp` package (see `examples/aom/aom.ysp`).

## Data model and ownership

- Handles are non-zero `i32` values; `0` is null. A released or invalid handle
  traps when used.
- Object kinds: `0` object, `1` array/table, `2` string. Strings are immutable
  UTF-8 byte arrays copied from module memory; objects have strong and weak
  fields; arrays hold strong handles.
- Handles returned by `new_object`, `new_child`, `new_child_with_weak`, `new_linked_child`, `new_array`, `new_string`, `get_field`,
  `get_weak_field`, `array_get`, and handle-returning exports are **owned
  references**. The caller must either release them or transfer them into a root
  set/object/array.
- `set_field`, `set_weak_field`, `array_push`, and `array_set` store a reference
  in the receiver. Strong stores retain the value; weak stores do not. Replacing a
  strong field releases the previous value.
- Strong references are object fields, array elements, and root sets. Weak
  fields never keep a target alive; reading a weak field whose target was
  destroyed returns `0`.
- **Strong cycles are rejected** with an AOM trap (`strong reference cycle`).
  Represent cyclic graphs with weak back-references (for example `set_weak_field`
  for the edge back to a parent). This keeps reference counting leak-free without
  a cycle collector.

## Wasm ABI

Imports are exported by the host in module `"aom"`:

| Import | Signature | Behavior |
| --- | --- | --- |
| `new_object` | `() -> i32` | New empty object; returns an owned handle |
| `new_child` | `(parent, index) -> i32` | Create an empty object and store it as a strong field of `parent`; returns an owned handle. Safe without a cycle search because the new object has no outgoing edges |
| `new_child_with_weak` | `(parent, index, weakTarget, weakIndex) -> i32` | Create an object, attach it to a strong field of `parent`, and set its weak field; returns an owned handle. All inputs are validated before mutation |
| `new_linked_child` | `(parent, parentField, childField, weakIndex) -> i32` | Create parent → first → second strong chain, set second's weak field to first, and return first in one host call |
| `new_linked_child_void` | `(parent, parentField, childField, weakIndex) -> ()` | Same creation/linking as `new_linked_child`, but no handle is returned and no temporary reference is created. This is the operation for long loops and void constructors |
| `retain` | `(handle) -> i32` | Create a matching owned reference; the returned reference is not a call-scope temporary. `0` stays `0` |
| `release` | `(handle) -> ()` | Release one owned reference; `0` is a no-op |
| `adopt` | `(handle) -> i32` | Remove one temporary reference from the current call scope and transfer it to the caller without changing the count |
| `publish` | `(handle) -> i32` | Add one owned reference to the current call scope for export-return transfer without changing the count |
| `new_array` | `() -> i32` | New empty array/table; returns an owned handle |
| `new_string` | `(ptr: i32, len: i32) -> i32` | Copy strict UTF-8 bytes from module memory (range-checked); returns an owned handle |
| `batch` | `(commands: i32) -> i32` | Execute a command table (`table<int>`) in one host call; returns the number of executed commands |
| `batch_repeat` | `(commands: i32, iterations: i32) -> i32` | Parse a command table once and execute it `iterations` times; returns the total number of executed commands. Only non-handle-producing opcodes are accepted |
| `set_field` | `(object, index, value) -> ()` | Store a strong field (grows fields, retains `value`, rejects strong cycles) |
| `get_field` | `(object, index) -> i32` | Return an owned reference to a field, or `0` when unset/out of range |
| `set_weak_field` | `(object, index, value) -> ()` | Store a weak field; no retain, no cycle check |
| `get_weak_field` | `(object, index) -> i32` | Return an owned reference if the weak target is alive, otherwise `0` |
| `array_push` | `(array, value) -> ()` | Append a strong element (retains, rejects strong cycles) |
| `array_get` | `(array, index) -> i32` | Bounds-checked; returns an owned reference |
| `array_set` | `(array, index, value) -> ()` | Bounds-checked; retains new value, releases old |
| `array_length` | `(array) -> i32` | Element count |
| `string_length` | `(string) -> i32` | UTF-8 byte length |
| `string_byte` | `(string, index) -> i32` | Bounds-checked byte value |
| `kind` | `(handle) -> i32` | `0` object, `1` array, `2` string |

Limits: negative indices, out-of-range array/string indices, wrong kinds, invalid
or destroyed handles, non-UTF-8 strings, excessive field indices, array lengths
above `1_000_000`, and a heap configured with a positive `maxObjects` limit that
is exceeded all trap. The host heap is an object-count-bounded structure; it is
not part of the module's linear memory limit.

### Batched ABI (`batch`)

`batch` accepts a pointer to a Yenscript `table<int>` and requires the module's
`memory` export; Yenrun captures that memory after instantiation. `new_string`
also reads module memory and has the same requirement.

```
[elementCount, capacity, payloadPointer, reserved]
elements = payloadPointer .. payloadPointer + elementCount*4
elements[0] = commandCount
elements[1..] = commandCount records of six ints:
    [opcode, a, b, c, d, resultSlot]
remaining elements = result area
```

The table header is Yenscript table ABI v2; the host reads `elementCount` and the
four-byte-aligned `payloadPointer`, ignores `reserved`, and validates that
`capacity >= elementCount` and that the payload range is inside module memory.
For already-precompiled fixtures and benchmarks, the host still accepts the legacy
v1 batch-table layout `[elementCount, stride=4, elements...]`; newly compiled
Yenscript tables always use v2.

`resultSlot` is a zero-based index into the result area; `-1` means no result.
If a slot is given, the command result is written there (void operations write
`0`). A negative argument value references a result produced earlier in the same
batch: `-slot - 1` (for example `-1` references result slot 0). Referencing a slot
before it is produced, an unknown opcode, or malformed table bounds traps. The
batch is not atomic: prior commands remain applied if a later command traps.

Opcodes:

| Opcode | Operation | Arguments |
| --- | --- | --- |
| 0 | `new_object` | — |
| 1 | `new_array` | — |
| 2 | `new_string` | `a=ptr, b=len` |
| 3 | `set_field` | `a=object, b=index, c=value` |
| 4 | `get_field` | `a=object, b=index` |
| 5 | `set_weak_field` | `a=object, b=index, c=value` |
| 6 | `get_weak_field` | `a=object, b=index` |
| 7 | `array_push` | `a=array, b=value` |
| 8 | `array_get` | `a=array, b=index` |
| 9 | `array_set` | `a=array, b=index, c=value` |
| 10 | `array_length` | `a=array` |
| 11 | `string_length` | `a=string` |
| 12 | `string_byte` | `a=string, b=index` |
| 13 | `kind` | `a=handle` |
| 14 | `new_child` | `a=parent, b=index` |
| 15 | `new_child_with_weak` | `a=parent, b=index, c=weakTarget, d=weakIndex` |
| 16 | `new_linked_child` | `a=parent, b=parentField, c=childField, d=weakIndex` |
| 17 | `new_linked_child_void` | `a=parent, b=parentField, c=childField, d=weakIndex` |

Handles produced by batch commands are temporary for the current exported call,
exactly like handles returned by individual imports; store/root them before the
call returns. Yenscript can use the ABI directly through `table<int>` without
compiler changes (see `batchStep` in `examples/aom/main.ys`).

Batch has a fixed per-call cost for validating and reading the table from Wasm
memory. For very small groups (the benchmark's two-operation step), the
two-import composite path is faster; batching pays off when one call carries a
larger group of operations.

`batch_repeat` avoids repeating the table parsing and validation. It parses the
table once, builds compact host-side command arrays, and executes them
`iterations` times. To keep temporary-reference accounting bounded, it accepts
only commands that do not produce handles: opcodes 3, 5, 7, 9, 10, 11, 12, 13,
and 17. A table containing any handle-producing opcode traps before execution.
Result slots are reset at the start of each iteration; after the call the result
area contains the values from the final iteration. The operation is not atomic:
prior commands remain applied if a later command traps.

### Temporary call scope

Yenrun opens a call scope around module instantiation/start and every export
invocation. ABI functions that return a new or borrowed handle create a temporary
reference for that handle; when the call returns (or traps), Yenrun releases all
temporary references. A handle returned by the export itself is retained once for
the host before temporaries are released.
Consequences for module code:

- A handle stored in a local variable is valid for the duration of the current
  exported call even if another operation temporarily releases its only stored
  reference.
- To keep an object across exported calls, store it in an object reachable from a
  host root set or in another rooted object/array. Handles left only in Wasm
  locals or linear memory become dangling and trap if used after the call.
- A module cannot keep an owned reference alive forever without a host root;
  there is no implicit collector to discover unreachable handles.

### Automatic ownership mode

Yenscript files may start with `@AutomaticOwnershipManagment;` (or the
`Management` spelling). Ordinary `string` and `table<T>` values are managed
inside the generated Wasm runtime with reference-counted linear-memory headers;
no AOM imports or package are needed for them. The compiler inserts the header
operations and recursive table cleanup automatically.

For native values whose package type is declared `@managed`, the compiler emits
the following AOM operations instead of requiring manual `release` calls:

- `retain` for copies and parameter prologues;
- `release` for scope exits, reassignment, and discarded results;
- `adopt` for owned results returned by host/user calls (removing the call-scope
  temporary);
- `publish` for returned managed values so `AomSession` can transfer them to the
  host or an internal caller.

The operations are compiler ABI support for `@managed` native handles; app code
normally does not call them directly. The managed AOM package is
`examples/aom/aom-auto.ysp`, with a small module in `examples/aom/auto.ys`.
Automatic ownership is deterministic reference counting with no GC. Strings and
tables may be nested in tables; tables may also contain `@managed` native
handles, whose elements are retained and released through the package ownership
operations. Values returned to the host are retained for host use; host-owned
strings/tables without managed headers are treated as borrowed.

## Host API

```csharp
using var session = new AomSession(
    wasmBytes, fuel: 10_000_000_000, maxMemoryMiB: 256, maxObjects: 10_000,
    TextWriter.Null, TextWriter.Null);

var heap = session.Heap;
var roots = heap.CreateRootSet();

// InvokeHandle returns an owned handle. Add transfers that reference into roots.
var root = session.InvokeHandle("new_object", []);
roots.Add(root);

// Invoke is for plain i32 results (lengths, bytes, kinds).
var length = session.Invoke("array_length", [arrayHandle]);

// InvokeVoid is for void exports.
session.InvokeVoid("set_field", [objectHandle, 0, valueHandle]);

// Take an extra reference before adding a handle to a second root set.
var extra = heap.Retain(shared);
anotherRootSet.Add(extra);

// Removing the last root releases the graph immediately (including children).
roots.Remove(root);
```

API rules:

- `AomHeap.CreateObject`, `CreateArray`, `CreateString`, `Retain`, `GetField`,
  `GetWeakField`, `ArrayGet` return owned references.
- `AomHeap.Release` releases one reference; `AomHeap.Retain` creates one.
- `AomRootSet.Add` **transfers** one owned reference into the set; it does not
  increment the count. `Remove`/`Clear` release the set's references.
- `AomRootSet.Add` on an already-rooted handle throws
  `InvalidOperationException`; adding a destroyed/null handle traps.
- `AomSession.Invoke` takes plain i32 results, `InvokeHandle` takes owned
  handle results, and `InvokeVoid` calls void exports. `Start` invokes `_start`
  under the same call scope.
- `AomSession.PrepareHandleExport0`…`PrepareHandleExport3` return cached typed
  delegates for handle-returning exports. They open the same call scope and
  transfer ownership exactly like `InvokeHandle`, without per-call export lookup
  or argument-array allocation.
- `AomSession.Dispose` releases root sets/heap storage and the Wasmtime instance.
  It is cleanup at instance termination, not the lifetime-management mechanism;
  normal operation destroys objects as soon as their last reference is released.

## Events, coroutines, and instance lifetime

Yenscript does not currently have language-level event handlers or coroutines.
AOM provides host root sets, which are the primitive a host uses to model them:

- An event handler root set keeps its captured objects alive while the handler is
  registered; clearing the set releases them.
- Per-coroutine root sets keep suspended-coroutine state alive; removing a
  coroutine's roots releases its graph, while objects shared with another
  coroutine remain alive through that other root.
- On instance termination, disposing `AomSession` releases all roots and the
  instance. Objects are also destroyed during execution as soon as the last
  strong reference disappears.

## Compatibility and limitations

- Old WASM modules that do not import `aom` run unchanged through `Runtime.run`
  and `yenrun run`/`pack`. Yenrun registers the AOM host definitions for the
  linker, but modules that do not import `aom.*` never call them and are unaffected.
- Modules compiled by Yenscript can call the ABI through an ordinary external
  `.ysp` package (`examples/aom/aom.ysp`). No compiler change is needed.
- Existing Yenscript strings, tables, and JSON values allocated in linear memory
  are **not** managed by AOM and still live until their owner frees them or the
  instance is discarded. Transparently managing those objects would require
  compiler/ABI changes and is deliberately out of scope.
- AOM objects are host-side objects, not Yenscript `table<T>`/string descriptors;
  converting between them requires explicit ABI calls.
- There are no finalizers, weak handles, or automatic strong-cycle collection.
  Cycles must use weak fields; strong cycles trap.
- Misuse of ownership is detected where possible (double release, stale handles,
  invalid root adds). Leaking a host-owned reference by never releasing or
  rooting it leaves that object alive until the heap/session is terminated; the
  ownership contract is the host's responsibility.
- Event handlers and coroutines are host root-set patterns, not new Yenscript
  syntax or scheduler features.
- `yenrun run` runs `_start` once and has no host root API; for host-driven
  long-running/AOM sessions use `Yenrun.Core.AomSession`.

## Implementation optimizations

The hot path avoids the main allocations and repeated lookups:

- Exports are invoked through cached typed Wasmtime delegates (`Func<int,...>` /
  `Action<...>`) instead of looking up a `Function` and building `ValueBox`
  arrays on every call; the last function per arity is cached as well.
- Strong references inside objects/arrays are stored as slot indices; handles
  are resolved only at the ABI boundary. Handles map to slots through a chunked
  table (4096-entry chunks, empty old chunks released) plus a fixed-size
  direct-mapped cache for repeated lookups. Destruction invalidates cache
  entries.
- Object fields and weak fields use retained `int[]` storage with explicit
  counts instead of per-object `ResizeArray` instances; slots and their arrays
  are cleared and reused rather than reallocated.
- Strong-cycle checks reuse a stack and mark array, with a leaf fast path;
  destruction uses a reusable work stack. Neither operation allocates a new
  collection per field write.
- Composite `new_child`/`AomHeap.CreateChild` creates and attaches a child in one
  host call, with no cycle search for the new empty object.
  `new_child_with_weak` also sets the child's weak field.
  `new_linked_child` creates a parent -> first -> second chain with a weak
  back-reference in a single import, eliminating the two-import hot path. It
  releases the old parent graph before creating the second object and transfers
  the internal objects' creation references directly into strong fields, keeping
  the slot peak at four.
- `new_linked_child_void` creates the same graph without returning a handle or
  registering a temporary reference. A Wasm loop can therefore replace the graph
  many times in one exported call without accumulating temporaries.
- The internal first object of `new_linked_child_void` and the internal second
  object of every linked child are created handleless; a handle is assigned
  lazily only if the object is exposed through `get_field`/`array_get` or a
  weak-field read. Weak fields store `(slot, generation)` instead of a handle,
  so unexposed objects skip handle-table work and stale weak references cannot
  alias reused slots. `LiveObjects` is tracked independently from the handle
  table.
- `batch` executes many AOM operations from a Yenscript `table<int>` in one host
  call, with optional result forwarding between commands. `batch_repeat` parses
  such a table once into host arrays and executes non-handle commands many times
  without re-reading/re-validating the table; the batch-repeat benchmark uses a
  64-command table to perform one million graph replacements from one export call.
- `CreateLinkedChildCore` has a zero-index fast path for the common
  `0/0/0` field layout, avoiding the general grow/validation paths.
- Allocation statistics are derived in `Stats` (`TotalAllocated` from live and
  destroyed counts, `SlotsReused` from total and slot counts) rather than
  incremented on every object allocation.
- The host captures the module's `Memory` after instantiation, so `batch` and
  `new_string` do not need the extra `Caller` parameter on their callbacks.
- Prepared handle-export and void-export delegates avoid per-call name lookup,
  argument-array allocation, and intermediate closure allocation.
- A handle returned directly from an export transfers its temporary reference to
  the host instead of doing an extra retain/release pair.
- Temporary-handle tracking and call scopes are reused across invocations.

For the 1,000,000-step AOM benchmark, the batch-repeat path is roughly 13x faster
than the initial reference-counting implementation (~1.53 s -> ~0.12 s in the
stage harness on the development machine), while retaining bounded memory and
immediate destruction semantics.

## Benchmark against the current Yenrun path

Run:

```sh
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- legacy
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-void
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-loop
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-batch-loop8
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-batch-loop16
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-batch-loop64
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-batch-repeat8
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-batch-repeat16
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-batch-repeat64
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-two
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-batch
```

`aom-loop` runs the whole 1,000,000-iteration loop inside one Wasm call using
`new_linked_child_void`; `aom-void` keeps the host loop but uses the void
operation and a prepared void export; `aom` uses the handle-returning
`new_linked_child`. `aom-batch-loop8/16/64` builds a reusable table of that many opcode-17 commands
and calls `batch` in a Wasm loop, performing multiple graph replacements per host
import. `aom-batch-repeat8/16/64` uses the same table with `batch_repeat`, so the
table is parsed once and repeated entirely inside the host call. `aom-batch` uses
the batched `table<int>` ABI for a single two-operation step; `aom-two` uses the
previous two-import `new_child` + `new_child_with_weak` path; `aom-old` uses the
original five-import sequence. `batch-many` and `kind4` compare one four-command
batch against four imports. `batch-noop` measures empty-batch overhead; `alloc`,
`noop`, and `ping` are other diagnostics.

The benchmark uses 1,000,000 iterations. `legacy` runs a Yenscript-compiled loop
that allocates two linear-memory tables per iteration and never frees them until
the instance ends; `aom` runs an `AomSession` loop that creates a two-object
weak/strong cycle under a rooted object on every iteration, releases the returned
handle, and reuses AOM storage.

Measured on the development machine (Windows x64, .NET 10, Wasmtime 50.0.1; the
numbers are machine-dependent and vary with host load):

| Metric | Legacy `Runtime.run` | AOM `AomSession` (batch repeat, 64 commands) |
| --- | --- | --- |
| Iterations | 1,000,000 | 1,000,000 |
| Elapsed | ~108 ms | ~120 ms |
| Peak working set | ~96 MB | ~32 MB |
| AOM live objects / heap | n/a | 3 objects / 112 bytes |
| Objects allocated / destroyed | n/a | 2,000,001 / 1,999,998 |
| Reused slots | n/a | 1,999,997 (4 slots total) |

In the same run, the Wasm-internal loop `aom-loop` is ~153 ms and batch-loop
with 64 commands is ~156 ms. `batch_repeat64` removes the per-batch host import
and the Wasm loop while still performing each graph replacement; `batch_repeat8`
is ~123 ms and `batch_repeat16` ~134 ms in that run. Host-driven paths:
`aom-void` ~200 ms, `aom` (handle-returning `new_linked_child`) ~220 ms,
previous two-import `aom-two` ~272 ms, original five-import `aom-old` ~337 ms.
Moving the loop inside Wasm with the void operation avoids one million export
calls and all result-handle round trips; batch/repeat additionally amortizes the
remaining host imports and table parsing.

Interpretation: AOM deliberately trades throughput for deterministic memory use:
each AOM operation crosses the Wasm host-import boundary, while the legacy loop
keeps allocations inside Wasm. The legacy linear-memory workload grows with the
loop; AOM memory stays bounded (4 slots, 3 live objects, 112 heap bytes) after
two million creations. These numbers are a microbenchmark, not a general-purpose
runtime or memory-manager comparison.

## Historical stage benchmark

Run:

```sh
pwsh benchmarks/AomBenchmark/compare-stages.ps1 -Runs 3
```

The harness creates detached `git worktree`s for each benchmarked commit, builds
that commit's benchmark, runs the modes in round-robin rounds, and writes
[stage-results.md](../benchmarks/AomBenchmark/stage-results.md) with medians and
per-run values. It compares:

- the default AOM path at each optimization stage;
- the original five-import workload across the later stages;
- the batched ABI against individual imports;
- the legacy `Runtime.run` baseline.

Summary of the checked-in run (1,000,000 iterations, median of 3, machine-dependent):

| Stage | Commit | Change | Median |
| --- | --- | --- | ---: |
| 1 | `17b77b7` | Initial AOM reference counting | 1,533.7 ms |
| 2 | `ca530c5` | Typed delegates/caches | 710.1 ms |
| 3 | `1fe983f` | Heap map/fields and cycle fast path | 500.5 ms |
| 4 | `775de7c` | Composite `new_child`, chunked handle table | 470.4 ms |
| 5 | `568c6a3` | Two imports + prepared exports | 323.1 ms |
| 6 | `1e57381` | Batched ABI added; 2-import composite fastest | 320.9 ms |

The same five-import workload drops from ~545 ms (stage 4) to ~415–419 ms
(stages 5–6) thanks to prepared exports and heap improvements. A two-command
batch is slower than the two-import composite (~336 ms vs ~321 ms) because of
fixed table-read overhead; a four-command batch is roughly equal to four imports
(~302 ms vs ~304 ms). The legacy baseline is ~141 ms in the same run.

## Tests

`tests/Yenrun.Tests/AomTests.cs` covers:

- immediate recursive destruction and slot reuse;
- multiple root sets, shared references, and event/coroutine-style roots;
- weak cycles, rejection of strong cycles, and dead weak targets;
- nested objects, arrays, strings, invalid handles/kinds/bounds;
- sparse fields, reused slots, and stale-value isolation;
- composite `new_child` creation in the AOM ABI;
- `new_child_with_weak` weak back-references and prepared handle exports;
- `new_linked_child` two-level chain/back-reference creation in one import;
- `new_linked_child_void`, prepared void exports, and an internal Wasm loop with
  bounded live objects/slots;
- weak-field generation checks against reused slots and lazy handles for
  unexposed internal objects;
- batched loop with reused 64-command command tables, prepared `batch_repeat`
  parsing, zero-index creation fast path, and derived allocation statistics;
- batched ABI commands, result forwarding, strings, and Yenscript `table<int>`
  command buffers;
- long-running Wasm calls with bounded live objects/slots;
- a Yenscript-compiled module using `examples/aom/aom.ysp` without compiler changes;
- instance disposal and legacy runner compatibility.

Existing `RuntimeTests` and `PayloadTests` continue to cover the original Yenrun
paths.
