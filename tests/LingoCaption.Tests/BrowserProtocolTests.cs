using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using LingoCaption.BrowserProtocol;

namespace LingoCaption.Tests;

public sealed class BrowserProtocolTests
{
    [Fact]
    public async Task Framing_RoundTripsUnicodeAndConsecutiveMessages()
    {
        using var stream = new MemoryStream();
        var payload = JsonSerializer.SerializeToUtf8Bytes(TestBrowserSource.Snapshot(0,
            new BrowserCue("a", 0, "中文与🎬", 0, 3)), BrowserWire.JsonOptions);
        await BrowserWire.WriteAsync(stream, payload, default);
        await BrowserWire.WriteAsync(stream, payload, default);
        stream.Position = 0;
        for (var i = 0; i < 2; i++) Assert.Equal(payload, await BrowserWire.ReadAsync(stream, default));
        Assert.Null(await BrowserWire.ReadAsync(stream, default));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(BrowserWire.MaximumMessageBytes + 1)]
    public async Task InvalidLength_IsRejectedBeforeAllocation(int length)
    {
        var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, length);
        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => BrowserWire.ReadAsync(stream, default));
    }

    [Fact]
    public async Task TruncatedFrame_DoesNotBecomeASnapshot()
    {
        using var stream = new MemoryStream([5, 0, 0, 0, 1]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => BrowserWire.ReadAsync(stream, default));
    }

    [Fact]
    public void Validation_RejectsVersionNonfiniteTimeAndDuplicateCueIds()
    {
        var valid = TestBrowserSource.Snapshot(0, new BrowserCue("a", 0, "hello", 0, 3));
        valid.Validate();
        Assert.Throws<InvalidDataException>(() => (valid with { Version = 2 }).Validate());
        Assert.Throws<InvalidDataException>(() => (valid with { Position = double.NaN }).Validate());
        Assert.Throws<InvalidDataException>(() => (valid with { PlaybackRate = 0 }).Validate());
        Assert.Throws<InvalidDataException>(() => (valid with { Cues = [valid.Cues[0], valid.Cues[0]] }).Validate());
        Assert.Throws<InvalidDataException>(() => (valid with { Cues = [valid.Cues[0] with { End = 0 }] }).Validate());
    }
}
