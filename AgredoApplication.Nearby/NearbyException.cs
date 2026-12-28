namespace AgredoApplication.Nearby;

public enum NearbyError
{
    /// <summary>The device is off, in another network, or something in between keeps the devices apart.</summary>
    NotReachable,

    /// <summary>One of the two devices does not know the other any more. They have to be paired again.</summary>
    NotPaired,

    /// <summary>Somebody said no, or the other device does not accept anything right now.</summary>
    Refused,

    /// <summary>Another device answers than the one that was paired or invited.</summary>
    WrongDevice,

    /// <summary>The invitation was used, is too old, or never existed.</summary>
    InvitationInvalid,

    /// <summary>The other device uses a version of this library that does not fit.</summary>
    Incompatible,

    /// <summary>The user did not allow access to the local network.</summary>
    PermissionDenied,

    /// <summary>This system cannot search, or its service for that does not run. Invitations still work.</summary>
    DiscoveryUnavailable,

    /// <summary>The connection broke off or sent something that makes no sense.</summary>
    ConnectionLost,
}

public sealed class NearbyException(NearbyError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public NearbyError Error { get; } = error;
}
