using Yenrun.Core;
using Xunit;

namespace Yenrun.Tests;

public sealed class TerminalTests
{
    [Fact]
    public void RawModeDisablesLineAndEchoButKeepsCtrlC()
    {
        const uint originalProcessedLineEcho = 0x0007;

        Assert.Equal(0x0001u, Terminal.windowsInputModeAfter(originalProcessedLineEcho, true, false));
        Assert.Equal(0x0005u, Terminal.windowsInputModeAfter(originalProcessedLineEcho, true, true));
        Assert.Equal(0x0003u, Terminal.windowsInputModeAfter(originalProcessedLineEcho, false, false));
        Assert.Equal(originalProcessedLineEcho,
            Terminal.windowsInputModeAfter(originalProcessedLineEcho, false, true));
    }

    [Fact]
    public void LinuxRawModeKeepsIsigAndRestoresCanonicalAndEchoFlags()
    {
        var flags = Terminal.unixFlags(false);
        const ulong original = 0x1UL | 0x2UL | 0x8UL | 0x40UL | 0x8000UL;

        Assert.Equal(0x1UL, Terminal.unixLFlagAfter(flags, original, true, false));
        Assert.Equal(0x1UL | 0x8UL, Terminal.unixLFlagAfter(flags, original, true, true));
        Assert.Equal(0x1UL | 0x2UL | 0x8000UL, Terminal.unixLFlagAfter(flags, original, false, false));
        Assert.Equal(original, Terminal.unixLFlagAfter(flags, original, false, true));
    }

    [Fact]
    public void DarwinRawModeKeepsIsigAndRestoresCanonicalAndEchoFlags()
    {
        var flags = Terminal.unixFlags(true);
        const ulong original = 0x80UL | 0x100UL | 0x8UL | 0x40UL | 0x400UL;

        Assert.Equal(0x80UL, Terminal.unixLFlagAfter(flags, original, true, false));
        Assert.Equal(0x80UL | 0x8UL, Terminal.unixLFlagAfter(flags, original, true, true));
        Assert.Equal(0x80UL | 0x100UL | 0x400UL, Terminal.unixLFlagAfter(flags, original, false, false));
        Assert.Equal(original, Terminal.unixLFlagAfter(flags, original, false, true));
    }

    [Fact]
    public void UnixRawModeDisablesInputTranslationsButKeepsUnrelatedFlags()
    {
        var linux = Terminal.unixFlags(false);
        const ulong linuxOriginal = 0x100UL | 0x40UL | 0x80UL | 0x400UL | 0x4000UL;
        Assert.Equal(0x4000UL, Terminal.unixIFlagAfter(linux, linuxOriginal, true));
        Assert.Equal(linuxOriginal, Terminal.unixIFlagAfter(linux, linuxOriginal, false));

        var darwin = Terminal.unixFlags(true);
        const ulong darwinOriginal = 0x100UL | 0x40UL | 0x80UL | 0x200UL | 0x2000UL;
        Assert.Equal(0x2000UL, Terminal.unixIFlagAfter(darwin, darwinOriginal, true));
        Assert.Equal(darwinOriginal, Terminal.unixIFlagAfter(darwin, darwinOriginal, false));
    }
}
