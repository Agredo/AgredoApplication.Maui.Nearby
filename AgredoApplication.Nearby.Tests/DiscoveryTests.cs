using System.Collections.Concurrent;
using AgredoApplication.Nearby.Discovery;
using Xunit;

namespace AgredoApplication.Nearby.Tests;

/// <summary>Uses the real Bonjour service of Windows and macOS. Linux has none.</summary>
public class DiscoveryTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_service_appears_with_address_and_text_and_disappears_again()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "No Bonjour.");
        var type = $"_nearby{Random.Shared.Next(10000, 99999)}._tcp";
        var first = ServiceDiscovery.CreateDefault();
        var second = ServiceDiscovery.CreateDefault();
        var found = new ConcurrentDictionary<string, DiscoveredService>();
        var errors = new ConcurrentQueue<string>();
        first.Found += service => found[service.Name] = service;
        first.Lost += name => found.TryRemove(name, out _);
        first.Failed += error => errors.Enqueue(error.Message);

        await first.StartAsync(new ServiceAnnouncement(type, "one", 4711, new Dictionary<string, string> { ["n"] = "One" }), Cancellation);
        await second.StartAsync(new ServiceAnnouncement(type, "two", 4712, new Dictionary<string, string> { ["n"] = "Zwei ü", ["id"] = "2" }), Cancellation);
        await UntilAsync(() => found.ContainsKey("two"), errors);
        Assert.All(found["two"].EndPoints, endPoint => Assert.Equal(4712, endPoint.Port));
        Assert.NotEmpty(found["two"].EndPoints);
        Assert.Equal(("Zwei ü", "2"), (found["two"].Text["n"], found["two"].Text["id"]));

        await second.StopAsync();
        await UntilAsync(() => !found.ContainsKey("two"), errors);
        await first.StopAsync();
    }

    [Fact]
    public async Task Starting_and_stopping_often_is_harmless()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "No Bonjour.");
        var discovery = ServiceDiscovery.CreateDefault();
        for (var i = 0; i < 10; i++)
        {
            await discovery.StartAsync(new ServiceAnnouncement("_nearbytest._tcp", "again", 4000 + i, new Dictionary<string, string>()), Cancellation);
            await discovery.StopAsync();
        }
    }

    [Fact]
    public async Task Two_devices_find_each_other_and_talk()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "No Bonjour.");
        var type = $"_nearby{Random.Shared.Next(10000, 99999)}._tcp";
        await using var one = new NearbyService(new NearbyOptions { ServiceType = type, DeviceName = "One" }, new MemoryStore());
        await using var two = new NearbyService(new NearbyOptions { ServiceType = type, DeviceName = "Two" }, new MemoryStore());
        await one.StartAsync(Cancellation);
        await two.StartAsync(Cancellation);
        await UntilAsync(() => one.Devices.Count == 1, []);
        two.PairingRequested = (_, _) => Task.FromResult(true);
        two.Connected = (connection, cancellation) => connection.SendAsync("hello", "Hi"u8.ToArray(), cancellation);

        var device = await one.PairAsync(one.Devices[0], (_, _) => Task.FromResult(true), Cancellation);
        await using var connection = await one.ConnectAsync(device, Cancellation);
        var message = await connection.ReceiveAsync(Cancellation);
        Assert.Equal(("hello", 2), (message!.Topic, message.Length));
    }

    [Fact]
    public void Text_records_survive_the_way()
    {
        var text = new Dictionary<string, string> { ["n"] = "Ünï = 1", ["v"] = "1", ["empty"] = "" };
        Assert.Equal(text, TextRecord.Read(TextRecord.Write(text)));
        Assert.Empty(TextRecord.Read([200, 1, 2]));
    }

    private static async Task UntilAsync(Func<bool> condition, IReadOnlyCollection<string> errors)
    {
        var end = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, $"Nothing happened. {string.Join(' ', errors)}");
            await Task.Delay(100, Cancellation);
        }
    }
}
