namespace AgredoApplication.Nearby;

/// <summary>A device in the same network that runs the same app.</summary>
/// <param name="Id">Stays the same as long as the app is installed.</param>
/// <param name="Name">Chosen by the other device. Two devices can have the same.</param>
/// <param name="IsPaired">Whether <see cref="INearby.ConnectAsync"/> works without asking anybody.</param>
public sealed record NearbyDevice(Guid Id, string Name, bool IsPaired);

/// <summary>Another device wants to be paired. The people compare the number on both screens.</summary>
/// <param name="DeviceName">What the other device calls itself. Anybody can choose any name, only the number proves something.</param>
/// <param name="Code">Six digits. The same on both devices, unless somebody listens in between.</param>
public sealed record PairingRequest(string DeviceName, string Code);

/// <summary>Shows the number and asks. The token ends the question when the other side has already said no.</summary>
/// <returns>True when both numbers are the same.</returns>
public delegate Task<bool> ConfirmPairing(PairingRequest request, CancellationToken cancellation);

/// <summary>Handles a connection that a paired device opened. The connection closes when the task ends.</summary>
public delegate Task HandleConnection(NearbyConnection connection, CancellationToken cancellation);

/// <summary>Finds devices, pairs with them and connects to them. What the devices tell each other is up to the app.</summary>
public interface INearby : IAsyncDisposable
{
    /// <summary>Raised when <see cref="Devices"/> or <see cref="DiscoveryError"/> changed.</summary>
    event EventHandler? DevicesChanged;

    /// <summary>The devices that can be reached right now, by name.</summary>
    IReadOnlyList<NearbyDevice> Devices { get; }

    /// <summary>Why no devices are found, or null while the search works. Invitations work in spite of it.</summary>
    NearbyException? DiscoveryError { get; }

    bool IsRunning { get; }

    /// <summary>Answers other devices that want to be paired by comparing numbers. While it is null they are refused.</summary>
    ConfirmPairing? PairingRequested { get; set; }

    /// <summary>Answers paired devices that connect. While it is null they are refused.</summary>
    HandleConnection? Connected { get; set; }

    /// <summary>
    /// Becomes visible and searches. Call it on the page that needs it, not at the start of the app: the system may
    /// ask for permission.
    /// </summary>
    Task StartAsync(CancellationToken cancellation = default);

    /// <summary>Disappears and closes what other devices opened. Also right before the app goes to the background.</summary>
    Task StopAsync();

    /// <summary>All devices this one is paired with, also those that are not here right now.</summary>
    Task<IReadOnlyList<NearbyDevice>> GetPairedAsync();

    /// <summary>Pairs with a device from <see cref="Devices"/>. Both people have to confirm the same number.</summary>
    Task<NearbyDevice> PairAsync(NearbyDevice device, ConfirmPairing confirm, CancellationToken cancellation = default);

    /// <summary>
    /// Creates an invitation for one device, to show as a QR code. It also works where the network does not let
    /// devices find each other. Whoever sees it can use it, so do not send it around.
    /// </summary>
    PairingInvitation Invite();

    /// <summary>Pairs with the device that shows the invitation.</summary>
    Task<NearbyDevice> AcceptAsync(PairingInvitation invitation, CancellationToken cancellation = default);

    /// <summary>Connects to a paired device. Close the connection when everything is said.</summary>
    Task<NearbyConnection> ConnectAsync(NearbyDevice device, CancellationToken cancellation = default);

    /// <summary>Ends the pairing on this device. The other one notices at its next attempt.</summary>
    Task ForgetAsync(NearbyDevice device);
}

/// <summary>
/// Keeps the secret key of this device and the list of paired devices. It has to be a safe place: whoever has this
/// text can pretend to be this device.
/// </summary>
public interface INearbyStore
{
    Task<string?> ReadAsync();
    Task WriteAsync(string content);
}
