using System.Buffers.Binary;
using System.Security.Principal;
using System.Text.Json;

namespace LingoCaption.BrowserProtocol;

public static class BrowserWire
{
    public const int Version = 1;
    public const int MaximumMessageBytes = 256 * 1024;
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);
    public static string PipeName => "LingoCaption.Browser." + WindowsIdentity.GetCurrent().User!.Value;

    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (await stream.ReadAsync(header.AsMemory(0, 1), cancellationToken) == 0)
        {
            return null;
        }
        await stream.ReadExactlyAsync(header.AsMemory(1), cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaximumMessageBytes)
        {
            throw new InvalidDataException("浏览器消息长度超出限制。");
        }
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return payload;
    }

    public static async Task WriteAsync(Stream stream, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length is <= 0 or > MaximumMessageBytes)
        {
            throw new InvalidDataException("浏览器消息长度超出限制。");
        }
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}
