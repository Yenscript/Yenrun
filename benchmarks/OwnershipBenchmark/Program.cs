using System.Diagnostics;
using System.Globalization;
using Yenrun.Core;

var runs = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 5;
var fixtureDirectory = Path.Combine(AppContext.BaseDirectory, "fixtures");
var modes = new[] { "legacy", "maom", "aaom" };
var workloads = new (string Name, int Count)[]
{
    ("tables", 1_000_000),
    ("strings", 1_000_000),
    ("nested", 1_000_000),
    ("records", 200_000),
    ("recordTables", 200_000),
    ("aos", 1_000_000),
    ("soa", 1_000_000),
};

foreach (var mode in modes)
{
    var bytes = File.ReadAllBytes(Path.Combine(fixtureDirectory, mode + ".wasm"));

    foreach (var (name, count) in workloads)
    {
        var times = new List<double>();
        var result = 0;

        for (var run = 0; run < runs; run++)
        {
            using var session = new AomSession(
                bytes,
                20_000_000_000,
                1024,
                1_000,
                TextWriter.Null,
                TextWriter.Null);
            var stopwatch = Stopwatch.StartNew();
            result = session.Invoke(name, [count]);
            stopwatch.Stop();
            times.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{mode}\t{name}\tcount={count}\tmedianMs={times[times.Count / 2]:F1}\tresult={result}"));
    }
}
