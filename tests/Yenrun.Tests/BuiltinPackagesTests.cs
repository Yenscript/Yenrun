using Xunit;
using Yenrun.Core;

namespace Yenrun.Tests;

public sealed class BuiltinPackagesTests
{
    [Fact]
    public void AomManifestIsEmbedded()
    {
        var text = BuiltinPackages.tryRead("aom");
        Assert.NotNull(text);
        Assert.Contains("package aom;", text.Value);
        Assert.Contains("@host \"aom\" \"new_object\"", text.Value);
    }

    [Fact]
    public void AomAutoManifestIsEmbedded()
    {
        var text = BuiltinPackages.tryRead("aom-auto");
        Assert.NotNull(text);
        Assert.Contains("package aomauto;", text.Value);
        Assert.Contains("native type AomHandle @managed", text.Value);
    }

    [Fact]
    public void UnknownEmbeddedPackageIsMissing()
    {
        Assert.Null(BuiltinPackages.tryRead("missing"));
    }
}
