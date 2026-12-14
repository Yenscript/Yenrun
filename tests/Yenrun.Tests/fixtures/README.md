# Fixtures

These modules were compiled with the Yenscript compiler and WABT 1.0.42:

- `hello.wasm` — the Yenscript `examples/hello.ys` program
  (`console:print`, `console:warning`, `console:error`);
- `trap.wasm` — the Yenscript integer-division trap fixture;
- `loop.wasm` — `fn main() { while (true) {} }`, used to test the fuel limit.

They are committed as prebuilt binaries so the host tests do not need the
Yenscript compiler or WABT.
