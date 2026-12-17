# Ownership / DOD benchmark

Compares the three Yenscript ownership modes on allocation-heavy and
data-oriented workloads.

- `legacy.ys`, `maom.ys`, `aaom.ys`: the three source variants, differing only
  by the ownership directive (legacy has none);
- `fixtures/*.wasm`: precompiled modules used by the benchmark;
- `dotnet run -c Release --project benchmarks/OwnershipBenchmark -- 5`: run
  each workload five times and print the median.

Workloads:

- `tables`, `strings`, `nested`: allocation-heavy ownership workloads from
  `docs/ownership-benchmark.md`;
- `records`: record construction, copying, argument passing, return and field
  mutation;
- `recordTables`: flat `table<Record>` construction, `Get`, `Set` and field
  access;
- `aos`: repeated `table<Record>` Get/new-value/Set updates on a fixed table;
- `soa`: repeated updates of parallel primitive `table<float>` fields.

The current results are recorded in Yenscript's
`docs/ownership-benchmark.md`.
