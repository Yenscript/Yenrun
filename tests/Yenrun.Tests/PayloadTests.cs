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

    [Fact]
    public void ConfigRoundTrip()
    {
        var host = Encoding.ASCII.GetBytes("fake host executable");
        var wasm = Header.Concat(new byte[] { 0x00 }).ToArray();
        var packed = Payload.appendWithConfig(host, wasm, 4_000_000_000, 128);
        var module = Payload.tryReadPacked(packed);
        Assert.NotNull(module);
        Assert.True(wasm.AsSpan().SequenceEqual(module!.Wasm));
        Assert.Equal(4_000_000_000, module.Fuel);
        Assert.Equal(128, module.MaxMemoryMiB);
        Assert.True(host.AsSpan().SequenceEqual(Payload.stripPayload(packed)));
        Assert.True(wasm.AsSpan().SequenceEqual(Payload.tryReadPayload(packed)!));
    }

    [Fact]
    public void ZeroConfigWritesV1()
    {
        var host = Encoding.ASCII.GetBytes("host");
        var wasm = Header.Concat(new byte[] { 0x00 }).ToArray();
        var packed = Payload.appendWithConfig(host, wasm, 0, 0);
        var trailer = Encoding.ASCII.GetString(packed.AsSpan(packed.Length - 8));
        Assert.Equal("YENRUN01", trailer);
        var module = Payload.tryReadPacked(packed);
        Assert.NotNull(module);
        Assert.Equal(0, module!.Fuel);
        Assert.Equal(0, module.MaxMemoryMiB);
    }

    [Fact]
    public void V1ReadsWithZeroConfig()
    {
        var host = Encoding.ASCII.GetBytes("host");
        var wasm = Header.Concat(new byte[] { 0x00 }).ToArray();
        var module = Payload.tryReadPacked(Payload.append(host, wasm));
        Assert.NotNull(module);
        Assert.Equal(0, module!.Fuel);
        Assert.Equal(0, module.MaxMemoryMiB);
    }

    [Fact]
    public void RepackingV2ReplacesThePreviousPayload()
    {
        var host = Encoding.ASCII.GetBytes("host");
        var first = Header.Concat(new byte[] { 0x01 }).ToArray();
        var second = Header.Concat(new byte[] { 0x02, 0x03 }).ToArray();
        var once = Payload.appendWithConfig(host, first, 100, 32);
        var twice = Payload.appendWithConfig(once, second, 200, 64);
        var module = Payload.tryReadPacked(twice);
        Assert.NotNull(module);
        Assert.True(second.AsSpan().SequenceEqual(module!.Wasm));
        Assert.Equal(200, module.Fuel);
        Assert.Equal(64, module.MaxMemoryMiB);
        Assert.True(host.AsSpan().SequenceEqual(Payload.stripPayload(twice)));
    }

    [Fact]
    public void NegativeConfigIsRejected()
    {
        var wasm = Header.Concat(new byte[] { 0x00 }).ToArray();
        Assert.Throws<ArgumentException>(() => Payload.appendWithConfig([1], wasm, -1, 0));
        Assert.Throws<ArgumentException>(() => Payload.appendWithConfig([1], wasm, 0, -1));
    }
}
