# Long render regression fixture

`long-render.wasm` is the 1000-frame Yen3D software-render loop from
`long-render.ys` and its `yen3d/` modules. The main file uses automatic ownership;
the modules have no ownership directive and inherit the program mode.

Rebuild from this directory with a Yenscript compiler that supports ownership
inheritance:

```text
yenscriptc build long-render.ys -o long-render.wasm
```

The Yenrun test `CompletesThousandFrameRenderUnderMemoryCeiling` runs it with
20,000,000,000 fuel and a 64 MiB memory ceiling. Manual ownership is not used
here because manual mode intentionally does not reclaim record allocations.
