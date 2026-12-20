using Yenrun.Core;
using Xunit;

namespace Yenrun.Tests;

public sealed class RuntimeTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    [Fact]
    public void RunsHelloModule()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var error = Runtime.runWith(File.ReadAllBytes(Fixture("hello.wasm")), 1_000_000, 64, stdout, stderr);
        Assert.Null(error);
        Assert.Contains("Hello, world!", stdout.ToString());
        Assert.Contains("warning: This is a warning", stderr.ToString());
        Assert.Contains("error: This message does not abort execution", stderr.ToString());
    }

    [Fact]
    public void ReportsTraps()
    {
        var error = Runtime.runWith(File.ReadAllBytes(Fixture("trap.wasm")), 1_000_000, 64,
            new StringWriter(), new StringWriter());
        Assert.NotNull(error);
        Assert.Contains("trap", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReportsFuelExhaustion()
    {
        var error = Runtime.runWith(File.ReadAllBytes(Fixture("loop.wasm")), 1_000, 64,
            new StringWriter(), new StringWriter());
        Assert.NotNull(error);
        Assert.Contains("out of fuel", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadsConsoleInput()
    {
        var previous = Console.In;

        try
        {
            Console.SetIn(new StringReader("hello from stdin\n"));
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var error = Runtime.runWith(File.ReadAllBytes(Fixture("console-read.wasm")), 1_000_000, 64,
                stdout, stderr);
            Assert.Null(error);
            Assert.Equal("you said: hello from stdin" + Environment.NewLine, stdout.ToString());
            Assert.Equal("", stderr.ToString());
        }
        finally
        {
            Console.SetIn(previous);
        }
    }

    [Fact]
    public void RunsAutomaticRecordsAndFlatTables()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var error = Runtime.runWith(File.ReadAllBytes(Fixture("records-auto.wasm")), 5_000_000, 2,
            stdout, stderr);
        Assert.Null(error);
        Assert.Equal(
            string.Join(Environment.NewLine, ["ab", "field-ok", "var-copy-ok", "get-copy-ok", "set-copy-ok",
                "string-copy-ok", "loop-ok", "null-ok", "return-copy-ok"]) + Environment.NewLine,
            stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public void ReclaimsAutomaticRecordTablesDuringChurn()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var error = Runtime.runWith(File.ReadAllBytes(Fixture("records-churn.wasm")), 100_000_000, 2,
            stdout, stderr);
        Assert.Null(error);
        Assert.Equal("churn-ok" + Environment.NewLine, stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public void CompletesThousandFrameRenderUnderMemoryCeiling()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var error = Runtime.runWith(
            File.ReadAllBytes(Fixture(Path.Combine("long-render", "long-render.wasm"))),
            20_000_000_000,
            64,
            stdout,
            stderr);
        Assert.Null(error);
        Assert.Equal("ok render" + Environment.NewLine, stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }
}
