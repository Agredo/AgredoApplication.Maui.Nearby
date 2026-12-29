using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace AgredoApplication.Nearby.Tests;

public sealed class NearbyTests : IAsyncDisposable
{
    private readonly FakeNetwork network = new();
    private readonly FakeTime time = new();
    private readonly MemoryStore phoneStore = new();
    private readonly NearbyService phone;
    private readonly NearbyService tablet;

    public NearbyTests()
    {
        phone = Create("Phone", phoneStore);
        tablet = Create("Tablet");
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await phone.DisposeAsync();
        await tablet.DisposeAsync();
    }

    [Fact]
    public async Task Devices_see_each_other_but_not_themselves()
    {
        await StartAsync();
        Assert.Equal(("Tablet", false), (Assert.Single(phone.Devices).Name, phone.Devices[0].IsPaired));
        Assert.Equal("Phone", Assert.Single(tablet.Devices).Name);

        await tablet.StopAsync();
        Assert.Empty(phone.Devices);
    }

    [Fact]
    public async Task Both_people_see_the_same_number_and_are_paired_then()
    {
        await StartAsync();
        PairingRequest? there = null;
        tablet.PairingRequested = (request, _) =>
        {
            there = request;
            return Task.FromResult(true);
        };
        PairingRequest? here = null;
        var paired = await phone.PairAsync(phone.Devices[0], (request, _) =>
        {
            here = request;
            return Task.FromResult(true);
        }, Cancellation);

        Assert.Matches(@"^\d{3} \d{3}$", here!.Code);
        Assert.Equal(here.Code, there!.Code);
        Assert.Equal(("Tablet", "Phone"), (here.DeviceName, there.DeviceName));
        Assert.True(paired.IsPaired);
        Assert.True(Assert.Single(phone.Devices).IsPaired);
        Assert.True(Assert.Single(tablet.Devices).IsPaired);
        await TalkAsync(phone, tablet);
        await TalkAsync(tablet, phone);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task One_no_is_enough(bool here, bool there)
    {
        await StartAsync();
        tablet.PairingRequested = (_, _) => Task.FromResult(there);
        var error = await Assert.ThrowsAsync<NearbyException>(() => phone.PairAsync(phone.Devices[0], (_, _) => Task.FromResult(here), Cancellation));
        Assert.Equal(NearbyError.Refused, error.Error);
        Assert.Empty(await phone.GetPairedAsync());
        Assert.Empty(await tablet.GetPairedAsync());
    }

    [Fact]
    public async Task A_no_there_closes_the_question_here()
    {
        await StartAsync();
        tablet.PairingRequested = (_, _) => Task.FromResult(false);
        var isClosed = new TaskCompletionSource();
        var pairing = phone.PairAsync(phone.Devices[0], async (_, cancellation) =>
        {
            cancellation.Register(isClosed.SetResult);
            await Task.Delay(Timeout.Infinite, cancellation);
            return true;
        }, Cancellation);
        await isClosed.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.Equal(NearbyError.Refused, (await Assert.ThrowsAsync<NearbyException>(() => pairing)).Error);
    }

    [Fact]
    public async Task Nobody_is_asked_unless_the_app_wants_it()
    {
        await StartAsync();
        var error = await Assert.ThrowsAsync<NearbyException>(() => phone.PairAsync(phone.Devices[0], (_, _) => Task.FromResult(true), Cancellation));
        Assert.Equal(NearbyError.Refused, error.Error);
    }

    /// <summary>The attacker answers both sides and passes everything on. The numbers must give it away.</summary>
    [Fact]
    public async Task Somebody_in_between_changes_the_number()
    {
        await tablet.StartAsync(Cancellation);
        using var attacker = await Identity.LoadAsync(new MemoryStore());
        using var trap = new TcpListener(IPAddress.Loopback, 0);
        trap.Start();
        IPEndPoint? real = null;
        network.Redirect = service =>
        {
            if (service.Text["n"] != "Tablet")
            {
                return service;
            }

            real = service.EndPoints[0];
            return service with { EndPoints = [(IPEndPoint)trap.LocalEndpoint] };
        };
        await phone.StartAsync(Cancellation);
        var passing = PassOnAsync();

        string? here = null, there = null;
        tablet.PairingRequested = (request, _) =>
        {
            there = request.Code;
            return Task.FromResult(false);
        };
        await Assert.ThrowsAsync<NearbyException>(() => phone.PairAsync(phone.Devices[0], (request, _) =>
        {
            here = request.Code;
            return Task.FromResult(false);
        }, Cancellation));
        await passing;
        Assert.NotNull(here);
        Assert.NotEqual(here, there);

        async Task PassOnAsync()
        {
            using var caller = await trap.AcceptTcpClientAsync(Cancellation);
            await using var toPhone = new SslStream(caller.GetStream());
            await toPhone.AuthenticateAsServerAsync(attacker.Certificate);
            using var client = new TcpClient();
            await client.ConnectAsync(real!, Cancellation);
            await using var toTablet = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await toTablet.AuthenticateAsClientAsync("nearby");
            try
            {
                await Task.WhenAny(toPhone.CopyToAsync(toTablet, Cancellation), toTablet.CopyToAsync(toPhone, Cancellation));
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task An_invitation_pairs_without_a_search_and_only_once()
    {
        await using var lonely = new NearbyService(new NearbyOptions { ServiceType = "_test._tcp", DeviceName = "Lonely" }, new MemoryStore(), new FakeNetwork().Join());
        await tablet.StartAsync(Cancellation);
        var text = tablet.Invite().ToString();
        Assert.True(PairingInvitation.TryParse(text, out var invitation));
        Assert.Equal("Tablet", invitation.DeviceName);

        var paired = await lonely.AcceptAsync(OnThisComputer(invitation), Cancellation);
        Assert.Equal("Tablet", paired.Name);
        await TalkAsync(lonely, tablet);

        var error = await Assert.ThrowsAsync<NearbyException>(() => phone.AcceptAsync(OnThisComputer(invitation), Cancellation));
        Assert.Equal(NearbyError.InvitationInvalid, error.Error);
    }

    [Fact]
    public async Task An_old_invitation_is_worthless()
    {
        await StartAsync();
        var invitation = OnThisComputer(tablet.Invite());
        time.Now += TimeSpan.FromMinutes(6);
        Assert.Equal(NearbyError.InvitationInvalid, (await Assert.ThrowsAsync<NearbyException>(() => phone.AcceptAsync(invitation, Cancellation))).Error);
    }

    [Fact]
    public async Task Guessing_ends_the_invitation()
    {
        await StartAsync();
        var invitation = OnThisComputer(tablet.Invite());
        var wrong = new PairingInvitation(invitation.ServiceType, invitation.DeviceId, "x", invitation.Fingerprint, new byte[PairingInvitation.TokenBytes], invitation.EndPoints);
        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<NearbyException>(() => phone.AcceptAsync(wrong, Cancellation));
        }

        await Assert.ThrowsAsync<NearbyException>(() => phone.AcceptAsync(invitation, Cancellation));
    }

    [Fact]
    public async Task Another_device_at_the_same_address_is_noticed()
    {
        await StartAsync();
        var invitation = OnThisComputer(tablet.Invite());
        var other = new PairingInvitation(invitation.ServiceType, invitation.DeviceId, "x", RandomNumberGenerator.GetBytes(32), invitation.Token, invitation.EndPoints);
        Assert.Equal(NearbyError.WrongDevice, (await Assert.ThrowsAsync<NearbyException>(() => phone.AcceptAsync(other, Cancellation))).Error);
    }

    [Fact]
    public async Task Strangers_and_forgotten_devices_do_not_get_in()
    {
        await StartAsync();
        Assert.Equal(NearbyError.NotPaired, (await Assert.ThrowsAsync<NearbyException>(() => phone.ConnectAsync(phone.Devices[0], Cancellation))).Error);

        await PairAsync();
        await tablet.ForgetAsync(tablet.Devices[0]);
        tablet.Connected = (_, _) => throw new InvalidOperationException("Must not happen.");
        Assert.Equal(NearbyError.NotPaired, (await Assert.ThrowsAsync<NearbyException>(() => phone.ConnectAsync(phone.Devices[0], Cancellation))).Error);
    }

    [Fact]
    public async Task A_pairing_survives_a_restart()
    {
        await StartAsync();
        await PairAsync();
        await phone.StopAsync();
        await using var again = Create("Phone", phoneStore);
        await again.StartAsync(Cancellation);
        Assert.True(Assert.Single(again.Devices).IsPaired);
        await TalkAsync(again, tablet);
    }

    [Fact]
    public async Task Large_content_arrives_unchanged_and_the_rest_of_it_is_skipped()
    {
        await StartAsync();
        await PairAsync();
        var content = RandomNumberGenerator.GetBytes(5_000_000);
        var received = new TaskCompletionSource<(string, byte[], string)>();
        tablet.Connected = async (connection, cancellation) =>
        {
            var first = await connection.ReceiveAsync(cancellation);
            var hash = await SHA256.HashDataAsync(first!.Content, cancellation);
            var second = await connection.ReceiveAsync(cancellation);
            Assert.Equal(content.Length, second!.Length);
            var third = await connection.ReceiveAsync(cancellation);
            var text = Encoding.UTF8.GetString(await third!.ReadAllAsync(cancellation: cancellation));
            Assert.Null(await connection.ReceiveAsync(cancellation));
            received.SetResult((first.Topic, hash, text));
        };

        long reported = 0;
        await using (var connection = await phone.ConnectAsync(phone.Devices[0], Cancellation))
        {
            await connection.SendAsync("größe", new MemoryStream(content), new Reporter(bytes => reported = bytes), Cancellation);
            await connection.SendAsync("skipped", content, Cancellation);
            await connection.SendAsync("text", "end"u8.ToArray(), Cancellation);
        }

        var result = await received.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        Assert.Equal(("größe", "end"), (result.Item1, result.Item3));
        Assert.Equal(SHA256.HashData(content), result.Item2);
        Assert.Equal(content.Length, reported);
    }

    [Fact]
    public async Task Noise_from_the_network_does_not_stop_the_service()
    {
        await StartAsync();
        var invitation = tablet.Invite();
        for (var i = 0; i < 20; i++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, invitation.EndPoints.Count > 0 ? invitation.EndPoints[0].Port : 0, Cancellation);
            await client.GetStream().WriteAsync("GET / HTTP/1.1\r\n\r\n"u8.ToArray(), Cancellation);
        }

        await PairAsync();
        await TalkAsync(phone, tablet);
    }

    [Fact]
    public async Task A_device_that_is_gone_is_reported_soon()
    {
        await StartAsync();
        await PairAsync();
        var device = phone.Devices[0];
        await tablet.StopAsync();
        Assert.Equal(NearbyError.NotReachable, (await Assert.ThrowsAsync<NearbyException>(() => phone.ConnectAsync(device, Cancellation))).Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://example.com")]
    [InlineData("nearby:1?s=_test._tcp")]
    [InlineData("nearby:1?s=_test._tcp&i=1&n=x&f=x&t=x&a=1.2.3.4:5")]
    public void Other_texts_are_no_invitation(string text) => Assert.False(PairingInvitation.TryParse(text, out _));

    [Theory]
    [InlineData("_myapp._tcp", true)]
    [InlineData("_my-app2._tcp", true)]
    [InlineData("myapp", false)]
    [InlineData("_MyApp._tcp", false)]
    [InlineData("_a-very-long-name-here._tcp", false)]
    [InlineData("_123._tcp", false)]
    public void Service_types_are_checked(string type, bool isValid)
    {
        var error = Record.Exception(() => new NearbyOptions { ServiceType = type }.Validate());
        Assert.Equal(isValid, error is null);
    }

    [Theory]
    [InlineData("Christian's Handy 📱", "Christian's Handy 📱")]
    [InlineData("a\nb\u202Ec", "abc")]
    [InlineData("  ", "?")]
    public void Names_are_safe_to_show(string name, string expected) => Assert.Equal(expected, Names.Clean(name));

    private NearbyService Create(string name, MemoryStore? store = null) =>
        new(new NearbyOptions { ServiceType = "_test._tcp", DeviceName = name }, store ?? new MemoryStore(), network.Join(), time);

    private async Task StartAsync()
    {
        await phone.StartAsync(Cancellation);
        await tablet.StartAsync(Cancellation);
    }

    private Task<NearbyDevice> PairAsync()
    {
        tablet.PairingRequested = (_, _) => Task.FromResult(true);
        return phone.PairAsync(phone.Devices[0], (_, _) => Task.FromResult(true), Cancellation);
    }

    // The build server may not be able to reach itself through its own network.
    private static PairingInvitation OnThisComputer(PairingInvitation invitation) =>
        new(invitation.ServiceType, invitation.DeviceId, invitation.DeviceName, invitation.Fingerprint, invitation.Token, [new IPEndPoint(IPAddress.Loopback, invitation.EndPoints[0].Port)]);

    private static async Task TalkAsync(NearbyService from, NearbyService to)
    {
        to.Connected = async (connection, cancellation) =>
        {
            var question = await connection.ReceiveAsync(cancellation);
            var text = Encoding.UTF8.GetString(await question!.ReadAllAsync(cancellation: cancellation));
            await connection.SendAsync("answer", Encoding.UTF8.GetBytes($"{text}, {connection.Device.Name}"), cancellation);
        };
        var device = (await from.GetPairedAsync()).Single();
        await using var connection = await from.ConnectAsync(device, Cancellation);
        await connection.SendAsync("question", "Hello"u8.ToArray(), Cancellation);
        var answer = await connection.ReceiveAsync(Cancellation);
        Assert.StartsWith("Hello, ", Encoding.UTF8.GetString(await answer!.ReadAllAsync(cancellation: Cancellation)));
    }

    private sealed class Reporter(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
