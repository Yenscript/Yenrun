# Fixtures

These modules were compiled with the Yenscript compiler and WABT 1.0.42:

- `hello.wasm` â€” the Yenscript `examples/hello.ys` program
  (`console:print`, `console:warning`, `console:error`);
- `trap.wasm` â€” the Yenscript integer-division trap fixture;
- `loop.wasm` â€” `fn main() { while (true) {} }`, used to test the fuel limit;
- `aom-api.wasm` — hand-written AOM ABI fixture, built from `aom-api.wat`;
- `aom-yenscript.wasm` — compiled from `examples/aom/main.ys` using the built-in `mom`/`aom` namespaces, exercising `aom.*` imports from Yenscript code.

They are committed as prebuilt binaries so the host tests do not need the
Yenscript compiler or WABT.
