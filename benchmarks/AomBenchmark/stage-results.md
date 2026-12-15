# AOM stage benchmark

- Repository: `E:\Repos\Yenrun`
- Latest benchmarked stage: `1e57381`
- Generated: 2026-12-15 18:18:09 +04:00
- Runs per row: 3; median reported
- Workload: 1,000,000 iterations per run.
- Elapsed times are machine-dependent; run on a quiet machine for cleaner numbers.

## Default AOM path at each stage

| Stage | Commit | Path | ABI | Median ms | Runs ms | Live objects | Slots | Heap bytes | Peak WS MB |
| --- | --- | --- | --- | ---: | --- | ---: | ---: | ---: | ---: |
| 1 | `17b77b7` | Initial AOM reference counting, 5 imports, InvokeHandle | 5 imports, InvokeHandle | 1533.7 | 1389.3, 1637.2, 1533.7 | 3 | 5 | 104 | 41.2 |
| 2 | `ca530c5` | Typed delegates/caches, 5 imports, InvokeHandle | 5 imports, InvokeHandle | 710.1 | 710.1, 764.0, 665.0 | 3 | 5 | 108 | 41.3 |
| 3 | `1fe983f` | Heap map/fields, cycle fast path, 5 imports, InvokeHandle | 5 imports, InvokeHandle | 500.5 | 515.2, 497.5, 500.5 | 3 | 5 | 108 | 41.7 |
| 4 | `775de7c` | Composite new_child, 3 imports, InvokeHandle | 3 imports, InvokeHandle | 470.4 | 411.2, 631.4, 470.4 | 3 | 4 | 108 | 42.1 |
| 5 | `568c6a3` | Two-import new_child_with_weak + prepared exports | 2 imports, prepared | 323.1 | 331.9, 319.5, 323.1 | 3 | 4 | 108 | 41.9 |
| 6 | `1e57381` | Batched ABI added; fastest remains 2-import composite | 2 imports, prepared | 320.9 | 323.9, 318.4, 320.9 | 3 | 4 | 108 | 42.5 |

## Same 5-import workload across later stages

| Stage | Commit | Path | ABI | Median ms | Runs ms | Live objects | Slots | Heap bytes | Peak WS MB |
| --- | --- | --- | --- | ---: | --- | ---: | ---: | ---: | ---: |
| 4 | `775de7c` | Original 5-import step | 5 imports, InvokeHandle | 545.4 | 545.4, 553.7, 514.4 | 3 | 5 | 108 | 42.3 |
| 5 | `568c6a3` | Original 5-import step | 5 imports, prepared | 414.7 | 414.7, 478.9, 411.9 | 3 | 5 | 108 | 42.2 |
| 6 | `1e57381` | Original 5-import step | 5 imports, prepared | 418.9 | 389.6, 425.4, 418.9 | 3 | 5 | 108 | 42.6 |

## Batch comparison (stage 6)

| Stage | Commit | Path | ABI | Median ms | Runs ms | Live objects | Slots | Heap bytes | Peak WS MB |
| --- | --- | --- | --- | ---: | --- | ---: | ---: | ---: | ---: |
| 6 | `1e57381` | Two-command table batch | 1 batch import | 335.9 | 335.9, 340.5, 334.8 | 3 | 4 | 108 | 42.7 |
| 6 | `1e57381` | Four kind operations in one table batch | 1 batch import, 4 ops | 302.2 | 310.6, 302.2, 285.6 | n/a | n/a | n/a | 40.4 |
| 6 | `1e57381` | Four separate kind imports | 4 imports, 4 ops | 304.3 | 307.1, 304.3, 297.3 | n/a | n/a | n/a | 40.8 |

## Legacy baseline

| Stage | Commit | Path | ABI | Median ms | Runs ms | Live objects | Slots | Heap bytes | Peak WS MB |
| --- | --- | --- | --- | ---: | --- | ---: | ---: | ---: | ---: |
| 0 | `1e57381` | Legacy Runtime.run linear-memory workload | no AOM | 140.6 | 140.6, 127.9, 200.8 | n/a | n/a | n/a | 91.5 |
