using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgredoApplication.Nearby;

/// <summary>Who this device is, and whom it trusts. This is what <see cref="INearbyStore"/> keeps.</summary>
internal sealed class NearbyState
{
    public Guid DeviceId { get; set; }
    public byte[] Certificate { get; set; } = [];
    public string CertificatePassword { get; set; } = string.Empty;
    public List<Pairing> Pairings { get; set; } = [];
}

internal sealed class Pairing
{
    public Guid DeviceId { get; set; }
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>SHA-256 of the other device's certificate. Nobody else can answer in its place.</summary>
    public byte[] Fingerprint { get; set; } = [];

    /// <summary>Known to both devices only. The one that connects proves with it who it is.</summary>
    public byte[] Key { get; set; } = [];
}

[JsonSerializable(typeof(NearbyState))]
internal sealed partial class StateJsonContext : JsonSerializerContext;

internal sealed class Identity : IDisposable
{
    private Identity(NearbyState state, X509Certificate2 certificate)
    {
        State = state;
        Certificate = certificate;
        Fingerprint = FingerprintOf(certificate);
    }

    public NearbyState State { get; }

    public X509Certificate2 Certificate { get; }

    public byte[] Fingerprint { get; }

    public static byte[] FingerprintOf(X509Certificate certificate) => SHA256.HashData(certificate.GetRawCertData());

    /// <summary>Reads the identity, or creates one on the first start.</summary>
    public static async Task<Identity> LoadAsync(INearbyStore store)
    {
        if (await store.ReadAsync().ConfigureAwait(false) is { Length: > 0 } text)
        {
            try
            {
                if (JsonSerializer.Deserialize(text, StateJsonContext.Default.NearbyState) is { } saved && saved.DeviceId != Guid.Empty)
                {
                    return new Identity(saved, Open(saved));
                }
            }
            catch (Exception exception) when (exception is JsonException or CryptographicException)
            {
                // Damaged. A new identity means pairing again, which is better than never working again.
            }
        }

        var state = Create();
        var identity = new Identity(state, Open(state));
        await identity.SaveAsync(store).ConfigureAwait(false);
        return identity;
    }

    public Task SaveAsync(INearbyStore store) => store.WriteAsync(JsonSerializer.Serialize(State, StateJsonContext.Default.NearbyState));

    public void Dispose() => Certificate.Dispose();

    // Self-signed, because no authority could vouch for a phone. What counts is the fingerprint.
    private static NearbyState Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=nearby", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        using var certificate = request.CreateSelfSigned(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2049, 12, 31, 0, 0, 0, TimeSpan.Zero));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return new NearbyState { DeviceId = Guid.NewGuid(), Certificate = certificate.Export(X509ContentType.Pfx, password), CertificatePassword = password };
    }

    // Always from the file format: Windows cannot use a key that only exists in memory for a server.
    private static X509Certificate2 Open(NearbyState state) => X509CertificateLoader.LoadPkcs12(state.Certificate, state.CertificatePassword);
}
