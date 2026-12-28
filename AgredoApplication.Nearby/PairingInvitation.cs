using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace AgredoApplication.Nearby;

/// <summary>
/// Everything a device needs to find this one and to be sure that it is the right one. <see cref="ToString"/> gives
/// the text for a QR code, <see cref="TryParse"/> reads it.
/// </summary>
public sealed class PairingInvitation
{
    internal const int TokenBytes = 16;
    internal const int FingerprintBytes = 32;

    private const string Prefix = "nearby:1?";
    private const int MaximumLength = 1200;
    private const int MaximumAddresses = 8;

    internal PairingInvitation(string serviceType, Guid deviceId, string deviceName, byte[] fingerprint, byte[] token, IReadOnlyList<IPEndPoint> endPoints)
    {
        ServiceType = serviceType;
        DeviceId = deviceId;
        DeviceName = deviceName;
        Fingerprint = fingerprint;
        Token = token;
        EndPoints = endPoints;
    }

    public Guid DeviceId { get; }

    public string DeviceName { get; }

    internal string ServiceType { get; }

    internal byte[] Fingerprint { get; }

    internal byte[] Token { get; }

    internal IReadOnlyList<IPEndPoint> EndPoints { get; }

    public override string ToString() =>
        $"{Prefix}s={ServiceType}&i={DeviceId:N}&n={Uri.EscapeDataString(DeviceName)}&f={Base64Url.EncodeToString(Fingerprint)}&t={Base64Url.EncodeToString(Token)}&a={string.Join(',', EndPoints)}";

    /// <summary>Reads a text from a camera or an input field. Anything else than an invitation gives false.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out PairingInvitation? invitation)
    {
        invitation = null;
        text = text?.Trim();
        if (text is null || text.Length > MaximumLength || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var values = new Dictionary<string, string>();
        foreach (var part in text[Prefix.Length..].Split('&'))
        {
            var separator = part.IndexOf('=');
            if (separator < 1 || !values.TryAdd(part[..separator], part[(separator + 1)..]))
            {
                return false;
            }
        }

        if (!values.TryGetValue("s", out var type)
            || !values.TryGetValue("i", out var id) || !Guid.TryParseExact(id, "N", out var device)
            || !values.TryGetValue("n", out var name)
            || !TryDecode(values, "f", FingerprintBytes, out var fingerprint)
            || !TryDecode(values, "t", TokenBytes, out var token)
            || !values.TryGetValue("a", out var addresses))
        {
            return false;
        }

        var endPoints = new List<IPEndPoint>();
        foreach (var address in addresses.Split(',', StringSplitOptions.RemoveEmptyEntries).Take(MaximumAddresses))
        {
            if (!IPEndPoint.TryParse(address, out var endPoint) || endPoint.Port == 0)
            {
                return false;
            }

            endPoints.Add(endPoint);
        }

        invitation = new PairingInvitation(type, device, Names.Clean(Uri.UnescapeDataString(name)), fingerprint, token, endPoints);
        return true;
    }

    private static bool TryDecode(Dictionary<string, string> values, string key, int length, [NotNullWhen(true)] out byte[]? bytes)
    {
        bytes = null;
        if (!values.TryGetValue(key, out var text) || !Base64Url.IsValid(text, out var decoded) || decoded != length)
        {
            return false;
        }

        bytes = Base64Url.DecodeFromChars(text);
        return true;
    }
}
