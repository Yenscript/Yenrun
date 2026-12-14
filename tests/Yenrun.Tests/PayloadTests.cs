using System.Text;
using Yenrun.Core;
using Xunit;

namespace Yenrun.Tests;

public sealed class PayloadTests
{
    private static readonly byte[] Header = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00];

    [Fact]
    public void AppendAndReadRoundTrip()
    {
        var host = Encoding.ASCII.GetBytes("fake host executable");
        var wasm = Header.Concat(new byte[] { 0x00 }).ToArray();
        var packed = Payload.append(host, wasm);
        var payload = Payload.tryReadPayload(packed);
        Assert.NotNull(payload);
        Assert.True(wasm.AsSpan().SequenceEqual(payload!));
        Assert.True(host.AsSpan().SequenceEqual(Payload.stripPayload(packed)));
        Assert.True(Payload.hasPayload(packed));
    }

    [Fact]
    public void RepackingReplacesThePreviousPayload()
    {
        var first = Header.Concat(new byte[] { 0x01 }).ToArray();
        var second = Header.Concat(new byte[] { 0x02, 0x03 }).ToArray();
        var host = Encoding.ASCII.GetBytes("host");
        var once = Payload.append(host, first);
        var twice = Payload.append(once, second);
        var payload = Payload.tryReadPayload(twice);
        Assert.NotNull(payload);
        Assert.True(second.AsSpan().SequenceEqual(payload!));
        Assert.True(host.AsSpan().SequenceEqual(Payload.stripPayload(twice)));
    }

    [Fact]
    public void NonWasmPayloadIsRejected()
    {
        Assert.Throws<ArgumentException>(() => Payload.append([1, 2, 3], [4, 5, 6]));
    }

    [Fact]
    public void PlainFileHasNoPayload()
    {
        Assert.Null(Payload.tryReadPayload(Header));
        Assert.False(Payload.hasPayload(Header));
    }
}
