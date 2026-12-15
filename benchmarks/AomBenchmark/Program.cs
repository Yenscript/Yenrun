using System.Diagnostics;
using System.Globalization;
using Yenrun.Core;

const int Iterations = 1_000_000;

var mode = args.Length > 0 ? args[0] : "aom";
var fixtureDirectory = Path.Combine(AppContext.BaseDirectory, "fixtures");
var process = Process.GetCurrentProcess();
var workingSetBefore = process.WorkingSet64;

if (mode == "aom" || mode == "aom-two" || mode == "aom-old" || mode == "aom-batch")
{
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var heap = session.Heap;
    var roots = heap.CreateRootSet();
    var root = session.InvokeHandle("new_object", []);
    roots.Add(root);
    var export = mode switch
    {
        "aom" => "step_linked",
        "aom-two" => "step_child",
        "aom-batch" => "step_batch",
        _ => "step",
    };
    var step = session.PrepareHandleExport1(export);
    var stopwatch = Stopwatch.StartNew();

    for (var i = 0; i < Iterations; i++)
    {
        var result = step(root);
        heap.Release(result);
    }

    stopwatch.Stop();
    var stats = heap.Stats;
    process.Refresh();

    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode={mode} iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"live={stats.LiveObjects} slots={stats.SlotsAllocated} free={stats.FreeSlots} " +
        $"reused={stats.SlotsReused} allocated={stats.TotalAllocated} destroyed={stats.TotalDestroyed} " +
        $"heapBytes={stats.HeapBytes} workingSetBefore={workingSetBefore} " +
        $"workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "aom-void")
{
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var heap = session.Heap;
    var roots = heap.CreateRootSet();
    var root = session.InvokeHandle("new_object", []);
    roots.Add(root);
    var step = session.PrepareVoidExport1("step_linked_void");
    var stopwatch = Stopwatch.StartNew();

    for (var i = 0; i < Iterations; i++)
        step(root);

    stopwatch.Stop();
    var stats = heap.Stats;
    process.Refresh();
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode=aom-void iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"live={stats.LiveObjects} slots={stats.SlotsAllocated} free={stats.FreeSlots} " +
        $"reused={stats.SlotsReused} allocated={stats.TotalAllocated} destroyed={stats.TotalDestroyed} " +
        $"heapBytes={stats.HeapBytes} workingSetBefore={workingSetBefore} " +
        $"workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "aom-loop")
{
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var heap = session.Heap;
    var roots = heap.CreateRootSet();
    var root = session.InvokeHandle("new_object", []);
    roots.Add(root);
    var run = session.PrepareVoidExport2("run_linked_many");
    var stopwatch = Stopwatch.StartNew();

    run(root, Iterations);

    stopwatch.Stop();
    var stats = heap.Stats;
    process.Refresh();
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode=aom-loop iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"live={stats.LiveObjects} slots={stats.SlotsAllocated} free={stats.FreeSlots} " +
        $"reused={stats.SlotsReused} allocated={stats.TotalAllocated} destroyed={stats.TotalDestroyed} " +
        $"heapBytes={stats.HeapBytes} workingSetBefore={workingSetBefore} " +
        $"workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "aom-batch-loop8" || mode == "aom-batch-loop16" || mode == "aom-batch-loop64" ||
         mode == "aom-batch-repeat8" || mode == "aom-batch-repeat16" || mode == "aom-batch-repeat64")
{
    var batchSize = mode switch
    {
        "aom-batch-loop8" or "aom-batch-repeat8" => 8,
        "aom-batch-loop16" or "aom-batch-repeat16" => 16,
        _ => 64,
    };
    var exportName = mode.Contains("repeat", StringComparison.Ordinal)
        ? "run_linked_batch_repeat"
        : "run_linked_batch";
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var heap = session.Heap;
    var roots = heap.CreateRootSet();
    var root = session.InvokeHandle("new_object", []);
    roots.Add(root);
    var run = session.PrepareVoidExport3(exportName);
    var stopwatch = Stopwatch.StartNew();

    run(root, Iterations, batchSize);

    stopwatch.Stop();
    var stats = heap.Stats;
    process.Refresh();
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode={mode} batchSize={batchSize} iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"live={stats.LiveObjects} slots={stats.SlotsAllocated} free={stats.FreeSlots} " +
        $"reused={stats.SlotsReused} allocated={stats.TotalAllocated} destroyed={stats.TotalDestroyed} " +
        $"heapBytes={stats.HeapBytes} workingSetBefore={workingSetBefore} " +
        $"workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "batch-many" || mode == "kind4")
{
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var root = session.InvokeHandle("new_object", []);
    var stopwatch = Stopwatch.StartNew();

    for (var i = 0; i < Iterations; i++)
        session.Invoke(mode == "batch-many" ? "batch_kinds4" : "kind4", [root]);

    stopwatch.Stop();
    session.Heap.Release(root);
    process.Refresh();
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode={mode} iterations={Iterations} ops={Iterations * 4} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"workingSetBefore={workingSetBefore} workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "batch-noop")
{
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var stopwatch = Stopwatch.StartNew();

    for (var i = 0; i < Iterations; i++)
        session.Invoke("batch_noop", []);

    stopwatch.Stop();
    process.Refresh();
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode=batch-noop iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"workingSetBefore={workingSetBefore} workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "noop")
{
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var stopwatch = Stopwatch.StartNew();

    for (var i = 0; i < Iterations; i++)
        session.Invoke("noop", []);

    stopwatch.Stop();
    process.Refresh();
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode=noop iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"workingSetBefore={workingSetBefore} workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "ping")
{
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var root = session.InvokeHandle("new_object", []);
    var stopwatch = Stopwatch.StartNew();

    for (var i = 0; i < Iterations; i++)
        session.Invoke("ping5", [root]);

    stopwatch.Stop();
    session.Heap.Release(root);
    process.Refresh();
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode=ping iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"workingSetBefore={workingSetBefore} workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "alloc")
{
    using var session = new AomSession(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "aom-api.wasm")),
        10_000_000_000,
        256,
        10_000,
        TextWriter.Null,
        TextWriter.Null);
    var heap = session.Heap;
    var stopwatch = Stopwatch.StartNew();

    for (var i = 0; i < Iterations; i++)
    {
        var handle = session.InvokeHandle("new_object", []);
        heap.Release(handle);
    }

    stopwatch.Stop();
    var stats = heap.Stats;
    process.Refresh();
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode=alloc iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"live={stats.LiveObjects} slots={stats.SlotsAllocated} reused={stats.SlotsReused} " +
        $"workingSetBefore={workingSetBefore} workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else if (mode == "legacy")
{
    var stopwatch = Stopwatch.StartNew();
    var error = Runtime.runWith(
        File.ReadAllBytes(Path.Combine(fixtureDirectory, "legacy.wasm")),
        10_000_000_000,
        256,
        TextWriter.Null,
        TextWriter.Null);
    stopwatch.Stop();
    process.Refresh();

    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode=legacy iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"error={error ?? "none"} workingSetBefore={workingSetBefore} " +
        $"workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
}
else
{
    Console.Error.WriteLine("usage: aom-benchmark [aom|aom-void|aom-loop|aom-batch-loop8|aom-batch-loop16|aom-batch-loop64|aom-batch-repeat8|aom-batch-repeat16|aom-batch-repeat64|aom-two|aom-old|aom-batch|batch-many|kind4|legacy|alloc|noop|batch-noop|ping]");
    return 2;
}

return 0;
