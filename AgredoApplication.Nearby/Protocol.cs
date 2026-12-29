using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgredoApplication.Nearby;

internal enum PacketKind
{
    /// <summary>A paired device wants to talk.</summary>
    Connect,

    /// <summary>A new device brings the token of an invitation.</summary>
    Accept,

    /// <summary>A new device wants to compare numbers.</summary>
    Compare,

    /// <summary>Every answer after the first packet.</summary>
    Answer,
}

/// <summary>What the devices say to each other before the app takes over. Always inside of TLS.</summary>
internal sealed class Packet
{
    public int Version { get; set; } = Protocol.Version;
    public PacketKind Kind { get; set; } = PacketKind.Answer;
    public NearbyError? Error { get; set; }
    public string? Service { get; set; }
    public Guid? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public byte[]? Fingerprint { get; set; }
    public byte[]? Token { get; set; }
    public byte[]? Nonce { get; set; }
    public byte[]? Commitment { get; set; }
    public byte[]? Proof { get; set; }
    public byte[]? Key { get; set; }
    public bool? Accepted { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Packet))]
internal sealed partial class PacketJsonContext : JsonSerializerContext;

internal static class Protocol
{
    public const int Version = 1;
    public const int SecretBytes = 32;

    private const int MaximumPacketBytes = 8 * 1024;
    private const int CodeRange = 1_000_000;

    public static async Task WriteAsync(Stream stream, Packet packet, CancellationToken cancellation)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(packet, PacketJsonContext.Default.Packet);
        var frame = new byte[sizeof(int) + content.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, content.Length);
        content.CopyTo(frame, sizeof(int));
        await stream.WriteAsync(frame, cancellation).ConfigureAwait(false);
        await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>Reads the next packet. An error of the other side becomes an exception here.</summary>
    public static async Task<Packet> ReadAsync(Stream stream, CancellationToken cancellation)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaximumPacketBytes)
        {
            throw Broken();
        }

        var content = new byte[length];
        await stream.ReadExactlyAsync(content, cancellation).ConfigureAwait(false);
        Packet packet;
        try
        {
            packet = JsonSerializer.Deserialize(content, PacketJsonContext.Default.Packet) ?? throw Broken();
        }
        catch (JsonException exception)
        {
            throw Broken(exception);
        }

        if (packet.Error is { } error)
        {
            throw new NearbyException(error, $"The other device answered: {error}.");
        }

        return packet.Version == Version ? packet : throw new NearbyException(NearbyError.Incompatible, "The other device uses another version.");
    }

    /// <summary>Proves that the connecting device has the key. Bound to this server and this connection's nonce.</summary>
    public static byte[] ProofOf(byte[] key, byte[] serverFingerprint, byte[] nonce) =>
        HMACSHA256.HashData(key, (byte[])[.. "nearby connect 1"u8, .. serverFingerprint, .. nonce]);

    /// <summary>
    /// The number to compare. It contains the certificate that the client really saw. With somebody in between that
    /// is another one than the server has, and the numbers differ. The server fixes its nonce with a commitment
    /// before it sees the one of the client, so nobody can search for nonces that lead to the same number.
    /// </summary>
    public static string CodeOf(byte[] serverFingerprint, Guid client, byte[] clientFingerprint, byte[] clientNonce, byte[] serverNonce)
    {
        var hash = SHA256.HashData((byte[])[.. "nearby compare 1"u8, .. serverFingerprint, .. client.ToByteArray(), .. clientFingerprint, .. clientNonce, .. serverNonce]);
        var number = BinaryPrimitives.ReadUInt64BigEndian(hash) % CodeRange;
        return number.ToString("000 000", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static bool IsSecret(byte[]? bytes, int length = SecretBytes) => bytes?.Length == length;

    public static NearbyException Broken(Exception? inner = null) =>
        new(NearbyError.ConnectionLost, "The other device sent something unexpected.", inner);
}
