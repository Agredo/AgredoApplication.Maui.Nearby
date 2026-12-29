using System.Net;

namespace AgredoApplication.Nearby.Discovery;

/// <summary>What this device tells the network.</summary>
/// <param name="Type">Such as <c>_myapp._tcp</c>.</param>
/// <param name="Name">Has to be unique in the network, at most 63 bytes.</param>
public sealed record ServiceAnnouncement(string Type, string Name, int Port, IReadOnlyDictionary<string, string> Text);

/// <summary>What another device told the network.</summary>
public sealed record DiscoveredService(string Name, IReadOnlyList<IPEndPoint> EndPoints, IReadOnlyDictionary<string, string> Text);

/// <summary>Bonjour, through the service of the operating system. The events come on any thread.</summary>
public interface IServiceDiscovery
{
    /// <summary>A service appeared, or has new addresses. It may also be the own one.</summary>
    event Action<DiscoveredService>? Found;

    /// <summary>A service disappeared. Carries the name.</summary>
    event Action<string>? Lost;

    /// <summary>The search has ended without being asked to.</summary>
    event Action<NearbyException>? Failed;

    /// <exception cref="NearbyException">The system does not allow it or cannot do it.</exception>
    Task StartAsync(ServiceAnnouncement announcement, CancellationToken cancellation);

    Task StopAsync();
}

public static class ServiceDiscovery
{
    /// <summary>
    /// Windows, iOS and macOS are built in. Android needs its own classes, which are in AgredoApplication.Maui.Nearby.
    /// </summary>
    public static IServiceDiscovery CreateDefault() =>
        OperatingSystem.IsWindows() ? new WindowsDiscovery()
        : OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS() ? new AppleDiscovery()
        : new NoDiscovery();

    private sealed class NoDiscovery : IServiceDiscovery
    {
        public event Action<DiscoveredService>? Found { add { } remove { } }
        public event Action<string>? Lost { add { } remove { } }
        public event Action<NearbyException>? Failed { add { } remove { } }

        public Task StartAsync(ServiceAnnouncement announcement, CancellationToken cancellation) =>
            throw new NearbyException(NearbyError.DiscoveryUnavailable, "This system has no built-in search.");

        public Task StopAsync() => Task.CompletedTask;
    }
}
