using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

namespace Synth.Core;

public static class Protocol
{
    public const string ExtensionId = "lnlonlcklhohmjinlokajdidffgjodlo";
    public const string Origin = "chrome-extension://" + ExtensionId + "/";
    public const string Host = "com.synth.bridge";
    public const string SessionVariable = "SYNTH_SESSION";
    public static readonly string Instance = "Synth." + Process.GetCurrentProcess().SessionId;
    public static readonly string CommandPipe = Instance + ".Control";
    public static string BrowserPipe(string session) => Instance + ".Chrome." + session;

    // The private pipe uses Chrome's native framing in both directions.
    public static async Task<byte[]> Read(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > 1_048_576) throw new InvalidDataException("Invalid message length.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        return body;
    }

    public static async Task Write(Stream stream, object message, CancellationToken ct = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        if (body.Length > 1_048_576) throw new InvalidDataException("Message too large.");
        await stream.WriteAsync(BitConverter.GetBytes(body.Length), ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }
}
