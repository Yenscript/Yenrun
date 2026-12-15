using System.Diagnostics;
using System.Globalization;
using Yenrun.Core;

const int Iterations = 1_000_000;

var mode = args.Length > 0 ? args[0] : "aom";
var fixtureDirectory = Path.Combine(AppContext.BaseDirectory, "fixtures");
var process = Process.GetCurrentProcess();
var workingSetBefore = process.WorkingSet64;

if (mode == "aom")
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
    var stopwatch = Stopwatch.StartNew();

    for (var i = 0; i < Iterations; i++)
    {
        var result = session.InvokeHandle("step", [root]);
        heap.Release(result);
    }

    stopwatch.Stop();
    var stats = heap.Stats;
    process.Refresh();

    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"mode=aom iterations={Iterations} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} " +
        $"live={stats.LiveObjects} slots={stats.SlotsAllocated} free={stats.FreeSlots} " +
        $"reused={stats.SlotsReused} allocated={stats.TotalAllocated} destroyed={stats.TotalDestroyed} " +
        $"heapBytes={stats.HeapBytes} workingSetBefore={workingSetBefore} " +
        $"workingSetAfter={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}"));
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
    Console.Error.WriteLine("usage: aom-benchmark [aom|legacy]");
    return 2;
}

return 0;
