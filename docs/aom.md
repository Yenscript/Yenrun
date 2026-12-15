# AOM: host-side object lifetime management

AOM is Yenrun's optional host-side object manager. It is **not a garbage
collector**: there is no mark/sweep, no tracing, no background collector, and no
`collect` operation. Object lifetime is deterministic and is governed by
reference counts, strong/weak fields, and host root sets. An object is destroyed
immediately when its last strong reference is released.

AOM is implemented in `Yenrun.Core` only. It does not require changes to the
Yenscript language, compiler, or existing user source. Legacy modules keep their
current linear-memory allocation behavior and remain compatible.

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
- Handles returned by `new_object`, `new_child`, `new_child_with_weak`, `new_array`, `new_string`, `get_field`,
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
| `new_array` | `() -> i32` | New empty array/table; returns an owned handle |
| `new_string` | `(ptr: i32, len: i32) -> i32` | Copy strict UTF-8 bytes from module memory (range-checked); returns an owned handle |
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
  `new_child_with_weak` also sets the child's weak field, so the benchmark's hot
  path drops from five host imports to two.
- Prepared handle-export delegates avoid per-call name lookup, argument-array
  allocation, and intermediate closure allocation. The benchmark hot loop calls
  the prepared delegate and releases the returned handle.
- A handle returned directly from an export transfers its temporary reference to
  the host instead of doing an extra retain/release pair.
- Temporary-handle tracking and call scopes are reused across invocations.

For the 1,000,000-step AOM benchmark, the optimized implementation is roughly
4.9× faster than the initial reference-counting implementation (~1.29 s → ~0.26 s
on the development machine), while retaining bounded memory and immediate
destruction semantics.

## Benchmark against the current Yenrun path

Run:

```sh
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- legacy
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom
dotnet run --project benchmarks/AomBenchmark/AomBenchmark.csproj -c Release -- aom-old
```

`aom-old` runs the same workload with the original five-import
`new_object`/`set_field` sequence, using prepared exports as well. `alloc`,
`noop`, and `ping` are optional diagnostic modes that measure one-handle
allocation, bare export-invocation overhead, and five `kind` host imports with
minimal heap work.

The benchmark uses 1,000,000 iterations. `legacy` runs a Yenscript-compiled loop
that allocates two linear-memory tables per iteration and never frees them until
the instance ends; `aom` runs an `AomSession` loop that creates a two-object
weak/strong cycle under a rooted object on every iteration, releases the returned
handle, and reuses AOM storage.

Measured on the development machine (Windows x64, .NET 10, Wasmtime 50.0.1; the
numbers are machine-dependent; elapsed is a median of three runs):

| Metric | Legacy `Runtime.run` | AOM `AomSession` (prepared export, 2 imports) |
| --- | --- | --- |
| Iterations | 1,000,000 | 1,000,000 |
| Elapsed | ~94 ms | ~265 ms |
| Peak working set | ~95 MB | ~43.8 MB |
| Working set after | ~32.4 MB | ~43.6 MB |
| AOM live objects / heap | n/a | 3 objects / 108 bytes |
| Allocated handles / destroyed | n/a | 2,000,001 / 1,999,998 |
| Reused slots | n/a | 1,999,997 (4 slots total) |

The original five-import sequence (`aom-old`, also with prepared exports)
measures ~330 ms on the same machine, so the composite two-import path saves
roughly 20%.

For reference, the optimized diagnostic modes measure ~95 ms for 1,000,000
bare (`noop`) export invocations, ~192 ms for 1,000,000 `new_object`+release
round trips, and ~272 ms for 1,000,000 five-import `kind` calls with minimal
heap work.

Interpretation: AOM deliberately trades throughput for deterministic memory use:
each AOM operation crosses the Wasm host-import boundary, while the legacy loop
keeps allocations inside Wasm. The legacy linear-memory workload grows with the
loop; AOM memory stays bounded (4 slots, 3 live objects, 108 heap bytes) after
two million creations. These numbers are a microbenchmark, not a general-purpose
runtime or memory-manager comparison.

## Tests

`tests/Yenrun.Tests/AomTests.cs` covers:

- immediate recursive destruction and slot reuse;
- multiple root sets, shared references, and event/coroutine-style roots;
- weak cycles, rejection of strong cycles, and dead weak targets;
- nested objects, arrays, strings, invalid handles/kinds/bounds;
- sparse fields, reused slots, and stale-value isolation;
- composite `new_child` creation in the AOM ABI;
- `new_child_with_weak` weak back-references and prepared handle exports;
- long-running Wasm calls with bounded live objects/slots;
- a Yenscript-compiled module using `examples/aom/aom.ysp` without compiler changes;
- instance disposal and legacy runner compatibility.

Existing `RuntimeTests` and `PayloadTests` continue to cover the original Yenrun
paths.
