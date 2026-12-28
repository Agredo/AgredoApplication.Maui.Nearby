using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AgredoApplication.Nearby.Discovery;

namespace AgredoApplication.Nearby;

public sealed class NearbyService : INearby
{
    // Strangers in the network must not be able to use up the memory with connections that never say anything.
    private const int MaximumOpenHandshakes = 8;
    private const int MaximumWaiting = 64;
    private const int MaximumWrongTokens = 5;

    private static readonly TimeSpan NextAddress = TimeSpan.FromMilliseconds(300);

    private readonly NearbyOptions options;
    private readonly INearbyStore store;
    private readonly IServiceDiscovery discovery;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim life = new(1, 1);
    private readonly SemaphoreSlim identityGate = new(1, 1);
    private readonly SemaphoreSlim handshakes = new(MaximumOpenHandshakes, MaximumOpenHandshakes);
    private readonly SemaphoreSlim asking = new(1, 1);
    private readonly Lock gate = new();
    private readonly Dictionary<string, Found> found = [];
    private readonly Dictionary<Guid, IReadOnlyList<IPEndPoint>> invited = [];
    private Identity? identity;
    private TcpListener? listener;
    private CancellationTokenSource? running;
    private Task accepting = Task.CompletedTask;
    private Invitation? invitation;
    private int waiting;

    public NearbyService(NearbyOptions options, INearbyStore store, IServiceDiscovery? discovery = null, TimeProvider? time = null)
    {
        options.Validate();
        this.options = options;
        this.store = store;
        this.discovery = discovery ?? ServiceDiscovery.CreateDefault();
        this.time = time ?? TimeProvider.System;
        this.discovery.Found += OnFound;
        this.discovery.Lost += OnLost;
        this.discovery.Failed += OnFailed;
    }

    private sealed record Found(Guid Id, string Name, IReadOnlyList<IPEndPoint> EndPoints);

    private sealed record Invitation(byte[] Token, DateTimeOffset Until)
    {
        public int WrongTokens { get; set; }
    }

    public event EventHandler? DevicesChanged;

    public IReadOnlyList<NearbyDevice> Devices
    {
        get
        {
            lock (gate)
            {
                return found.Values.DistinctBy(device => device.Id)
                    .Select(device => new NearbyDevice(device.Id, device.Name, PairingOf(device.Id) is not null))
                    .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
        }
    }

    public NearbyException? DiscoveryError { get; private set; }

    public bool IsRunning => running is not null;

    public ConfirmPairing? PairingRequested { get; set; }

    public HandleConnection? Connected { get; set; }

    private string OwnName => Names.Clean(options.DeviceName ?? Environment.MachineName);

    public async Task StartAsync(CancellationToken cancellation = default)
    {
        await life.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (running is not null)
            {
                return;
            }

            var self = await IdentityAsync().ConfigureAwait(false);
            listener = Listen(options.Port);
            running = new CancellationTokenSource();
            accepting = AcceptAsync(listener, running.Token);
            DiscoveryError = null;
            try
            {
                var text = new Dictionary<string, string> { ["v"] = $"{Protocol.Version}", ["id"] = $"{self.State.DeviceId:N}", ["n"] = OwnName };
                await discovery.StartAsync(new ServiceAnnouncement(options.ServiceType, $"{self.State.DeviceId:N}", OwnPort, text), cancellation).ConfigureAwait(false);
            }
            catch (NearbyException exception)
            {
                // Devices can still be invited, so this is no reason to give up.
                OnFailed(exception);
            }
        }
        finally
        {
            life.Release();
        }
    }

    public async Task StopAsync()
    {
        await life.WaitAsync().ConfigureAwait(false);
        try
        {
            if (running is null)
            {
                return;
            }

            await discovery.StopAsync().ConfigureAwait(false);
            await running.CancelAsync().ConfigureAwait(false);
            listener!.Stop();
            await accepting.ConfigureAwait(false);
            running.Dispose();
            running = null;
            listener = null;
            lock (gate)
            {
                found.Clear();
                invitation = null;
            }
        }
        finally
        {
            life.Release();
        }

        RaiseDevicesChanged();
    }

    public async Task<IReadOnlyList<NearbyDevice>> GetPairedAsync()
    {
        await IdentityAsync().ConfigureAwait(false);
        lock (gate)
        {
            return identity!.State.Pairings
                .Select(pairing => new NearbyDevice(pairing.DeviceId, pairing.DeviceName, true))
                .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    public PairingInvitation Invite()
    {
        if (listener is null || identity is null)
        {
            throw new InvalidOperationException("Call StartAsync first.");
        }

        var token = RandomNumberGenerator.GetBytes(PairingInvitation.TokenBytes);
        lock (gate)
        {
            invitation = new Invitation(token, time.GetUtcNow() + options.InvitationLifetime);
        }

        var endPoints = OwnAddresses().Select(address => new IPEndPoint(address, OwnPort)).ToList();
        return new PairingInvitation(options.ServiceType, identity.State.DeviceId, OwnName, identity.Fingerprint, token, endPoints);
    }

    public async Task<NearbyDevice> AcceptAsync(PairingInvitation invitation, CancellationToken cancellation = default)
    {
        if (invitation.ServiceType != options.ServiceType)
        {
            throw new NearbyException(NearbyError.InvitationInvalid, "The invitation belongs to another app.");
        }

        var self = await IdentityAsync().ConfigureAwait(false);
        using var limit = Limit(options.Timeout, cancellation);
        return await GuardAsync(async () =>
        {
            var (tls, socket) = await OpenAsync(EndPointsOf(invitation.DeviceId, invitation.EndPoints), invitation.Fingerprint, limit.Token).ConfigureAwait(false);
            using var _ = socket;
            await using var __ = tls.ConfigureAwait(false);
            var hello = Hello(PacketKind.Accept, self);
            hello.Token = invitation.Token;
            await Protocol.WriteAsync(tls, hello, limit.Token).ConfigureAwait(false);
            var device = await TakeKeyAsync(tls, invitation.DeviceId, invitation.DeviceName, invitation.Fingerprint, limit.Token).ConfigureAwait(false);
            lock (gate)
            {
                // Where the search does not work, this address is the only one there is.
                invited[device.Id] = invitation.EndPoints;
            }

            return device;
        }, limit, cancellation).ConfigureAwait(false);
    }

    public async Task<NearbyDevice> PairAsync(NearbyDevice device, ConfirmPairing confirm, CancellationToken cancellation = default)
    {
        var self = await IdentityAsync().ConfigureAwait(false);
        using var limit = Limit(options.Timeout, cancellation);
        return await GuardAsync(async () =>
        {
            var (tls, socket) = await OpenAsync(EndPointsOf(device.Id), null, limit.Token).ConfigureAwait(false);
            using var _ = socket;
            await using var __ = tls.ConfigureAwait(false);
            var server = Identity.FingerprintOf(tls.RemoteCertificate!);

            await Protocol.WriteAsync(tls, Hello(PacketKind.Compare, self), limit.Token).ConfigureAwait(false);
            var promise = await Protocol.ReadAsync(tls, limit.Token).ConfigureAwait(false);
            var nonce = RandomNumberGenerator.GetBytes(Protocol.SecretBytes);
            await Protocol.WriteAsync(tls, new Packet { Nonce = nonce }, limit.Token).ConfigureAwait(false);
            var answer = await Protocol.ReadAsync(tls, limit.Token).ConfigureAwait(false);
            if (!Protocol.IsSecret(answer.Nonce) || !Protocol.IsSecret(promise.Commitment) || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(answer.Nonce!), promise.Commitment))
            {
                throw Protocol.Broken();
            }

            var code = Protocol.CodeOf(server, self.State.DeviceId, self.Fingerprint, nonce, answer.Nonce!);
            limit.CancelAfter(options.ConfirmationTimeout);
            await AgreeAsync(tls, confirm, new PairingRequest(device.Name, code), limit.Token).ConfigureAwait(false);
            limit.CancelAfter(options.Timeout);
            return await TakeKeyAsync(tls, device.Id, device.Name, server, limit.Token).ConfigureAwait(false);
        }, limit, cancellation).ConfigureAwait(false);
    }

    public async Task<NearbyConnection> ConnectAsync(NearbyDevice device, CancellationToken cancellation = default)
    {
        var self = await IdentityAsync().ConfigureAwait(false);
        var pairing = PairingOf(device.Id) ?? throw new NearbyException(NearbyError.NotPaired, "The devices are not paired.");
        using var limit = Limit(options.Timeout, cancellation);
        return await GuardAsync(async () =>
        {
            var (tls, socket) = await OpenAsync(EndPointsOf(device.Id), pairing.Fingerprint, limit.Token).ConfigureAwait(false);
            try
            {
                await Protocol.WriteAsync(tls, Hello(PacketKind.Connect, self), limit.Token).ConfigureAwait(false);
                var challenge = await Protocol.ReadAsync(tls, limit.Token).ConfigureAwait(false);
                if (!Protocol.IsSecret(challenge.Nonce))
                {
                    throw Protocol.Broken();
                }

                await Protocol.WriteAsync(tls, new Packet { Proof = Protocol.ProofOf(pairing.Key, pairing.Fingerprint, challenge.Nonce!) }, limit.Token).ConfigureAwait(false);
                await Protocol.ReadAsync(tls, limit.Token).ConfigureAwait(false);
                return new NearbyConnection(new NearbyDevice(pairing.DeviceId, pairing.DeviceName, true), tls, socket);
            }
            catch
            {
                await tls.DisposeAsync().ConfigureAwait(false);
                socket.Dispose();
                throw;
            }
        }, limit, cancellation).ConfigureAwait(false);
    }

    public async Task ForgetAsync(NearbyDevice device)
    {
        await IdentityAsync().ConfigureAwait(false);
        await ChangePairingsAsync(pairings => pairings.RemoveAll(pairing => pairing.DeviceId == device.Id)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        discovery.Found -= OnFound;
        discovery.Lost -= OnLost;
        discovery.Failed -= OnFailed;
        identity?.Dispose();
        identity = null;
    }

    private int OwnPort => ((IPEndPoint)listener!.LocalEndpoint).Port;

    // ---------------------------------------------------------------- the side that connects

    private static async Task<(SslStream Tls, Socket Socket)> OpenAsync(IReadOnlyList<IPEndPoint> endPoints, byte[]? fingerprint, CancellationToken cancellation)
    {
        if (endPoints.Count == 0)
        {
            throw NotReachable();
        }

        // A device often has several addresses, and only some of them work. The first one that answers wins, and the
        // others start a little later instead of waiting for a timeout.
        using var others = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var attempts = endPoints.Select((endPoint, index) => TryAsync(endPoint, fingerprint, NextAddress * index, others.Token)).ToList();
        Exception? wrongDevice = null;
        Exception? last = null;
        while (attempts.Count > 0)
        {
            var finished = await Task.WhenAny(attempts).ConfigureAwait(false);
            attempts.Remove(finished);
            try
            {
                var result = await finished.ConfigureAwait(false);
                await others.CancelAsync().ConfigureAwait(false);
                _ = DiscardAsync(attempts);
                return result;
            }
            catch (AuthenticationException exception)
            {
                wrongDevice = exception;
            }
            catch (Exception exception) when (exception is SocketException or IOException)
            {
                last = exception;
            }
        }

        cancellation.ThrowIfCancellationRequested();
        throw wrongDevice is null ? NotReachable(last) : new NearbyException(NearbyError.WrongDevice, "Another device answered.", wrongDevice);
    }

    private static async Task<(SslStream, Socket)> TryAsync(IPEndPoint endPoint, byte[]? fingerprint, TimeSpan delay, CancellationToken cancellation)
    {
        await Task.Delay(delay, cancellation).ConfigureAwait(false);
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        SslStream? tls = null;
        try
        {
            await socket.ConnectAsync(endPoint, cancellation).ConfigureAwait(false);
            tls = new SslStream(new NetworkStream(socket, ownsSocket: true));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "nearby",
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // No authority has signed these certificates. What counts is that it is exactly the known one. When
                // comparing numbers there is none yet, the number then covers the one that is seen here.
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null
                    && (fingerprint is null || CryptographicOperations.FixedTimeEquals(Identity.FingerprintOf(certificate), fingerprint)),
            }, cancellation).ConfigureAwait(false);
            CheckProtocol(tls);
            return (tls, socket);
        }
        catch
        {
            if (tls is not null)
            {
                await tls.DisposeAsync().ConfigureAwait(false);
            }

            socket.Dispose();
            throw;
        }
    }

    private static async Task DiscardAsync(List<Task<(SslStream Tls, Socket Socket)>> attempts)
    {
        foreach (var attempt in attempts)
        {
            try
            {
                var (tls, socket) = await attempt.ConfigureAwait(false);
                await tls.DisposeAsync().ConfigureAwait(false);
                socket.Dispose();
            }
            catch (Exception exception) when (exception is SocketException or IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
            {
                // Expected, another address was faster.
            }
        }
    }

    private async Task<NearbyDevice> TakeKeyAsync(Stream tls, Guid id, string name, byte[] fingerprint, CancellationToken cancellation)
    {
        var packet = await Protocol.ReadAsync(tls, cancellation).ConfigureAwait(false);
        if (!Protocol.IsSecret(packet.Key) || packet.DeviceId != id)
        {
            throw Protocol.Broken();
        }

        var device = await RememberAsync(id, packet.DeviceName ?? name, fingerprint, packet.Key!).ConfigureAwait(false);
        await Protocol.WriteAsync(tls, new Packet { Accepted = true }, cancellation).ConfigureAwait(false);

        // Wait until the other side has saved it too. Otherwise connecting right away could come too early.
        await Protocol.ReadAsync(tls, cancellation).ConfigureAwait(false);
        return device;
    }

    // ---------------------------------------------------------------- the side that answers

    private async Task AcceptAsync(TcpListener source, CancellationToken cancellation)
    {
        var open = new List<Task>();
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                var socket = await source.AcceptSocketAsync(cancellation).ConfigureAwait(false);
                open.RemoveAll(task => task.IsCompleted);
                open.Add(ServeAsync(socket, cancellation));
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                // One caller hung up again. The next one is not to blame.
                if (cancellation.IsCancellationRequested)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None).ConfigureAwait(false);
            }
        }

        await Task.WhenAll(open).ConfigureAwait(false);
    }

    private async Task ServeAsync(Socket socket, CancellationToken cancellation)
    {
        await Task.Yield();
        using var _ = socket;
        if (!await WaitForTurnAsync(cancellation).ConfigureAwait(false))
        {
            return;
        }

        var isHandshaking = true;
        void EndHandshake()
        {
            if (isHandshaking)
            {
                isHandshaking = false;
                handshakes.Release();
            }
        }

        try
        {
            socket.NoDelay = true;
            var self = await IdentityAsync().ConfigureAwait(false);
            var tls = new SslStream(new NetworkStream(socket, ownsSocket: true));
            await using var __ = tls.ConfigureAwait(false);
            using var limit = Limit(options.Timeout, cancellation);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = self.Certificate,
                ClientCertificateRequired = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, limit.Token).ConfigureAwait(false);
            CheckProtocol(tls);

            Pairing? pairing = null;
            try
            {
                var hello = await Protocol.ReadAsync(tls, limit.Token).ConfigureAwait(false);
                if (hello.Service != options.ServiceType || hello.DeviceId is not { } id || id == Guid.Empty || !Protocol.IsSecret(hello.Fingerprint, PairingInvitation.FingerprintBytes))
                {
                    throw new NearbyException(NearbyError.Incompatible, "Another app.");
                }

                switch (hello.Kind)
                {
                    case PacketKind.Connect:
                        pairing = await CheckKeyAsync(tls, self, id, limit.Token).ConfigureAwait(false);
                        break;
                    case PacketKind.Accept:
                        UseInvitation(hello.Token);
                        await GiveKeyAsync(tls, self, hello, limit.Token).ConfigureAwait(false);
                        break;
                    case PacketKind.Compare:
                        await CompareAsync(tls, self, hello, limit).ConfigureAwait(false);
                        break;
                    default:
                        throw Protocol.Broken();
                }
            }
            catch (NearbyException exception) when (exception.Error != NearbyError.ConnectionLost)
            {
                await Protocol.WriteAsync(tls, new Packet { Error = exception.Error }, limit.Token).ConfigureAwait(false);
                return;
            }

            EndHandshake();
            if (pairing is not null && Connected is { } handle)
            {
                var connection = new NearbyConnection(new NearbyDevice(pairing.DeviceId, pairing.DeviceName, true), tls, socket);
                await using var ___ = connection.ConfigureAwait(false);
                await handle(connection, cancellation).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            // Whatever one caller does or the app's handler throws, the others must still get an answer.
            System.Diagnostics.Trace.TraceInformation($"Nearby: a connection ended: {exception.Message}");
        }
        finally
        {
            EndHandshake();
        }
    }

    // When strangers take all places, a real device waits for a moment instead of being sent away.
    private async Task<bool> WaitForTurnAsync(CancellationToken cancellation)
    {
        if (Interlocked.Increment(ref waiting) > MaximumWaiting)
        {
            Interlocked.Decrement(ref waiting);
            return false;
        }

        try
        {
            return await handshakes.WaitAsync(options.Timeout, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            Interlocked.Decrement(ref waiting);
        }
    }

    private async Task<Pairing> CheckKeyAsync(Stream tls, Identity self, Guid id, CancellationToken cancellation)
    {
        var nonce = RandomNumberGenerator.GetBytes(Protocol.SecretBytes);
        await Protocol.WriteAsync(tls, new Packet { Nonce = nonce }, cancellation).ConfigureAwait(false);
        var answer = await Protocol.ReadAsync(tls, cancellation).ConfigureAwait(false);
        var pairing = PairingOf(id);
        if (pairing is null || !Protocol.IsSecret(answer.Proof) || !CryptographicOperations.FixedTimeEquals(Protocol.ProofOf(pairing.Key, self.Fingerprint, nonce), answer.Proof))
        {
            throw new NearbyException(NearbyError.NotPaired, "The other device is not paired.");
        }

        if (Connected is null)
        {
            throw new NearbyException(NearbyError.Refused, "The app does not accept connections right now.");
        }

        await Protocol.WriteAsync(tls, new Packet { Accepted = true }, cancellation).ConfigureAwait(false);
        return pairing;
    }

    private void UseInvitation(byte[]? token)
    {
        lock (gate)
        {
            var open = invitation;
            if (open is not null && time.GetUtcNow() <= open.Until && Protocol.IsSecret(token, PairingInvitation.TokenBytes) && CryptographicOperations.FixedTimeEquals(open.Token, token))
            {
                invitation = null;
                return;
            }

            if (open is not null && ++open.WrongTokens >= MaximumWrongTokens)
            {
                invitation = null;
            }
        }

        throw new NearbyException(NearbyError.InvitationInvalid, "The invitation is not valid any more.");
    }

    private async Task CompareAsync(Stream tls, Identity self, Packet hello, CancellationTokenSource limit)
    {
        // Only one question at a time, or a stranger could cover the screen with them.
        if (PairingRequested is not { } confirm || !await asking.WaitAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false))
        {
            throw new NearbyException(NearbyError.Refused, "The device cannot be paired right now.");
        }

        try
        {
            var nonce = RandomNumberGenerator.GetBytes(Protocol.SecretBytes);
            await Protocol.WriteAsync(tls, new Packet { Commitment = SHA256.HashData(nonce) }, limit.Token).ConfigureAwait(false);
            var answer = await Protocol.ReadAsync(tls, limit.Token).ConfigureAwait(false);
            if (!Protocol.IsSecret(answer.Nonce))
            {
                throw Protocol.Broken();
            }

            await Protocol.WriteAsync(tls, new Packet { Nonce = nonce }, limit.Token).ConfigureAwait(false);
            var code = Protocol.CodeOf(self.Fingerprint, hello.DeviceId!.Value, hello.Fingerprint!, answer.Nonce!, nonce);
            limit.CancelAfter(options.ConfirmationTimeout);
            await AgreeAsync(tls, confirm, new PairingRequest(Names.Clean(hello.DeviceName), code), limit.Token).ConfigureAwait(false);
            limit.CancelAfter(options.Timeout);
            await GiveKeyAsync(tls, self, hello, limit.Token).ConfigureAwait(false);
        }
        finally
        {
            asking.Release();
        }
    }

    private async Task GiveKeyAsync(Stream tls, Identity self, Packet hello, CancellationToken cancellation)
    {
        var key = RandomNumberGenerator.GetBytes(Protocol.SecretBytes);
        await Protocol.WriteAsync(tls, new Packet { DeviceId = self.State.DeviceId, DeviceName = OwnName, Key = key }, cancellation).ConfigureAwait(false);
        await Protocol.ReadAsync(tls, cancellation).ConfigureAwait(false);
        await RememberAsync(hello.DeviceId!.Value, hello.DeviceName, hello.Fingerprint!, key).ConfigureAwait(false);
        await Protocol.WriteAsync(tls, new Packet { Accepted = true }, cancellation).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- both sides

    /// <summary>Asks the person here and waits for the one there. Ends as soon as one of them says no.</summary>
    private async Task AgreeAsync(Stream tls, ConfirmPairing confirm, PairingRequest request, CancellationToken cancellation)
    {
        using var question = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var there = Protocol.ReadAsync(tls, cancellation);
        var here = AskAsync(confirm, request, question.Token);
        if (await Task.WhenAny(there, here).ConfigureAwait(false) == there && !(there.IsCompletedSuccessfully && there.Result.Accepted == true))
        {
            await question.CancelAsync().ConfigureAwait(false);
            await there.ConfigureAwait(false);
            throw Refused();
        }

        var agrees = await here.ConfigureAwait(false);
        await Protocol.WriteAsync(tls, new Packet { Accepted = agrees }, cancellation).ConfigureAwait(false);
        if (!agrees || (await there.ConfigureAwait(false)).Accepted != true)
        {
            throw Refused();
        }

        static NearbyException Refused() => new(NearbyError.Refused, "The numbers were not confirmed on both devices.");
    }

    private Task<bool> AskAsync(ConfirmPairing confirm, PairingRequest request, CancellationToken cancellation)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellation.Register(() => answer.TrySetResult(false));
        Post(async () =>
        {
            try
            {
                answer.TrySetResult(await confirm(request, cancellation).ConfigureAwait(false));
            }
            catch (Exception)
            {
                answer.TrySetResult(false);
            }
            finally
            {
                await registration.DisposeAsync().ConfigureAwait(false);
            }
        });
        return answer.Task;
    }

    private Packet Hello(PacketKind kind, Identity self) => new()
    {
        Kind = kind,
        Service = options.ServiceType,
        DeviceId = self.State.DeviceId,
        DeviceName = OwnName,
        Fingerprint = self.Fingerprint,
    };

    private Task<NearbyDevice> RememberAsync(Guid id, string? name, byte[] fingerprint, byte[] key)
    {
        var pairing = new Pairing { DeviceId = id, DeviceName = Names.Clean(name), Fingerprint = fingerprint, Key = key };
        return ChangePairingsAsync(pairings =>
        {
            pairings.RemoveAll(known => known.DeviceId == id);
            pairings.Add(pairing);
            return new NearbyDevice(id, pairing.DeviceName, true);
        });
    }

    private async Task<T> ChangePairingsAsync<T>(Func<List<Pairing>, T> change)
    {
        T result;
        await identityGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                result = change(identity!.State.Pairings);
            }

            await identity.SaveAsync(store).ConfigureAwait(false);
        }
        finally
        {
            identityGate.Release();
        }

        RaiseDevicesChanged();
        return result;
    }

    private async Task<Identity> IdentityAsync()
    {
        if (identity is { } known)
        {
            return known;
        }

        await identityGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return identity ??= await Identity.LoadAsync(store).ConfigureAwait(false);
        }
        finally
        {
            identityGate.Release();
        }
    }

    private Pairing? PairingOf(Guid id)
    {
        lock (gate)
        {
            return identity?.State.Pairings.Find(pairing => pairing.DeviceId == id);
        }
    }

    private List<IPEndPoint> EndPointsOf(Guid id, IReadOnlyList<IPEndPoint>? more = null)
    {
        lock (gate)
        {
            return found.Values.Where(device => device.Id == id).SelectMany(device => device.EndPoints)
                .Concat(more ?? [])
                .Concat(invited.GetValueOrDefault(id) ?? [])
                .Distinct()
                .ToList();
        }
    }

    private static void CheckProtocol(SslStream tls)
    {
        if (tls.SslProtocol < SslProtocols.Tls12)
        {
            throw new AuthenticationException($"{tls.SslProtocol} is not safe.");
        }
    }

    private static TcpListener Listen(int port)
    {
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                var both = new TcpListener(IPAddress.IPv6Any, port);
                both.Server.DualMode = true;
                both.Start();
                return both;
            }
            catch (SocketException)
            {
                // IPv6 is switched off.
            }
        }

        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        return listener;
    }

    private static List<IPAddress> OwnAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up && network.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            // A network with a router first: the others are often virtual ones that nobody else can reach.
            .OrderByDescending(network => HasGateway(network))
            .SelectMany(network => network.GetIPProperties().UnicastAddresses.Select(unicast => unicast.Address))
            .Where(address => !IPAddress.IsLoopback(address) && !address.IsIPv6LinkLocal && !address.IsIPv6Teredo)
            .OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .Take(4)
            .ToList();

    private static bool HasGateway(NetworkInterface network)
    {
        try
        {
            return network.GetIPProperties().GatewayAddresses.Count > 0;
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or NetworkInformationException)
        {
            return false;
        }
    }

    private static CancellationTokenSource Limit(TimeSpan timeout, CancellationToken cancellation)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        return limit;
    }

    /// <summary>Turns everything that can go wrong on the way into a <see cref="NearbyException"/>.</summary>
    private static async Task<T> GuardAsync<T>(Func<Task<T>> action, CancellationTokenSource limit, CancellationToken cancellation)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (limit.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw NotReachable(exception);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            throw new NearbyException(NearbyError.ConnectionLost, "The connection to the other device broke off.", exception);
        }
    }

    private static NearbyException NotReachable(Exception? inner = null) => new(NearbyError.NotReachable, "The other device does not answer.", inner);

    private void OnFound(DiscoveredService service)
    {
        if (!service.Text.TryGetValue("id", out var text) || !Guid.TryParseExact(text, "N", out var id) || id == identity?.State.DeviceId)
        {
            return;
        }

        var name = Names.Clean(service.Text.GetValueOrDefault("n"));
        lock (gate)
        {
            found[service.Name] = new Found(id, name, service.EndPoints);
        }

        RaiseDevicesChanged();
    }

    private void OnLost(string name)
    {
        bool isKnown;
        lock (gate)
        {
            isKnown = found.Remove(name);
        }

        if (isKnown)
        {
            RaiseDevicesChanged();
        }
    }

    private void OnFailed(NearbyException error)
    {
        DiscoveryError = error;
        RaiseDevicesChanged();
    }

    private void RaiseDevicesChanged() => Post(() => DevicesChanged?.Invoke(this, EventArgs.Empty));

    private void Post(Action action)
    {
        if (options.Post is { } post)
        {
            post(action);
        }
        else
        {
            action();
        }
    }
}
