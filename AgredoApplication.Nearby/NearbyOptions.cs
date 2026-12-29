using System.Text.RegularExpressions;

namespace AgredoApplication.Nearby;

public sealed partial class NearbyOptions
{
    /// <summary>
    /// The Bonjour type of the app, such as <c>_myapp._tcp</c>. Only devices with the same type find each other.
    /// At most 15 letters, digits and hyphens. iOS and macOS want the same value in <c>NSBonjourServices</c>.
    /// </summary>
    public string ServiceType { get; set; } = string.Empty;

    /// <summary>The name other people see. Without one it is the name of the computer.</summary>
    public string? DeviceName { get; set; }

    /// <summary>The port to listen on. 0 takes any free one, which is right unless a firewall needs a fixed one.</summary>
    public int Port { get; set; }

    /// <summary>For everything that needs no person: connecting, encrypting, checking.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long people have to compare the numbers.</summary>
    public TimeSpan ConfirmationTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long an invitation is valid. It also ends with the first device that uses it.</summary>
    public TimeSpan InvitationLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Runs the events, for example on the UI thread. Without it they come on any thread.</summary>
    public Action<Action>? Post { get; set; }

    internal void Validate()
    {
        if (!TypePattern().IsMatch(ServiceType))
        {
            throw new ArgumentException($"'{ServiceType}' is not a service type such as _myapp._tcp, with at most 15 lower case letters, digits and hyphens.");
        }
    }

    [GeneratedRegex(@"^_(?=[a-z0-9-]{1,15}\._tcp$)(?=[0-9-]*[a-z])[a-z0-9]+(-[a-z0-9]+)*\._tcp$")]
    private static partial Regex TypePattern();
}
