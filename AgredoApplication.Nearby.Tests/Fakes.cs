using System.Net;
using AgredoApplication.Nearby.Discovery;

namespace AgredoApplication.Nearby.Tests;

internal sealed class MemoryStore : INearbyStore
{
    public string? Content { get; set; }

    public Task<string?> ReadAsync() => Task.FromResult(Content);

    public Task WriteAsync(string content)
    {
        Content = content;
        return Task.CompletedTask;
    }
}

/// <summary>A network inside of the test.</summary>
internal sealed class FakeNetwork
{
    private readonly List<Member> members = [];

    /// <summary>Changes what others are told, like somebody who wants to be in between.</summary>
    public Func<DiscoveredService, DiscoveredService> Redirect { get; set; } = service => service;

    public IServiceDiscovery Join() => new Member(this);

    private sealed class Member(FakeNetwork network) : IServiceDiscovery
    {
        private DiscoveredService? own;

        public event Action<DiscoveredService>? Found;
        public event Action<string>? Lost;
        public event Action<NearbyException>? Failed { add { } remove { } }

        public Task StartAsync(ServiceAnnouncement announcement, CancellationToken cancellation)
        {
            own = new DiscoveredService(announcement.Name, [new IPEndPoint(IPAddress.Loopback, announcement.Port)], announcement.Text);
            foreach (var other in network.members)
            {
                other.Found?.Invoke(network.Redirect(own));
                Found?.Invoke(network.Redirect(other.own!));
            }

            network.members.Add(this);
            Found?.Invoke(own);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            network.members.Remove(this);
            network.members.ForEach(other => other.Lost?.Invoke(own!.Name));
            return Task.CompletedTask;
        }
    }
}

internal sealed class FakeTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => Now;
}
