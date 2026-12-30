using System.Reflection;
using Yenrun.Cli;
using Xunit;

namespace Yenrun.Tests;

public sealed class HostVersionTests
{
    [Fact]
    public void VersionReportsSourceRevisionMetadata()
    {
        var assembly = typeof(Program).Assembly;
        var informational =
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        Assert.False(string.IsNullOrWhiteSpace(informational));
        Assert.Contains("+", informational!);
        Assert.Equal(informational, Program.HostVersion());
    }
}
