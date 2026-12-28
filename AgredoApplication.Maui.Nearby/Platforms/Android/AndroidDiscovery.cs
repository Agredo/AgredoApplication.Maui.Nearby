using System.Net;
using System.Text;
using AgredoApplication.Nearby;
using AgredoApplication.Nearby.Discovery;
using Android.Content;
using Android.Net.Nsd;

namespace AgredoApplication.Maui.Nearby;

/// <summary>Bonjour on Android through NsdManager.</summary>
internal sealed class AndroidDiscovery : IServiceDiscovery
{
    private readonly Lock gate = new();
    private Session? session;

    public event Action<DiscoveredService>? Found;
    public event Action<string>? Lost;
    public event Action<NearbyException>? Failed;

    public async Task StartAsync(ServiceAnnouncement announcement, CancellationToken cancellation)
    {
        if (!await LocalNetworkPermission.RequestAsync().ConfigureAwait(false))
        {
            throw new NearbyException(NearbyError.PermissionDenied, "Access to the local network is not allowed.");
        }

        if (Android.App.Application.Context.GetSystemService(Context.NsdService) is not NsdManager manager)
        {
            throw new NearbyException(NearbyError.DiscoveryUnavailable, "This device has no service for the search.");
        }

        lock (gate)
        {
            if (session is null)
            {
                session = new Session(this, manager);
                session.Start(announcement);
            }
        }
    }

    public Task StopAsync()
    {
        lock (gate)
        {
            session?.Stop();
            session = null;
        }

        return Task.CompletedTask;
    }

    private sealed class Session(AndroidDiscovery owner, NsdManager manager)
    {
        private const int MaximumAttempts = 4;

        private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(400);

        // Before Android 14 only one address can be looked up at a time, a second request fails.
        private readonly SemaphoreSlim resolving = new(1, 1);
        private readonly HashSet<string> present = [];
        private RegistrationListener? registration;
        private DiscoveryListener? discovery;
        private volatile bool isStopped;

        public void Start(ServiceAnnouncement announcement)
        {
            var service = new NsdServiceInfo { ServiceName = announcement.Name, ServiceType = announcement.Type, Port = announcement.Port };
            foreach (var (key, value) in announcement.Text)
            {
                service.SetAttribute(key, value);
            }

            registration = new RegistrationListener(this);
            manager.RegisterService(service, NsdProtocol.DnsSd, registration);
            discovery = new DiscoveryListener(this);
            manager.DiscoverServices(announcement.Type, NsdProtocol.DnsSd, discovery);
        }

        public void Stop()
        {
            isStopped = true;
            End(() => manager.StopServiceDiscovery(discovery));
            End(() => manager.UnregisterService(registration));
        }

        // Android refuses to end what never really started.
        private static void End(Action action)
        {
            try
            {
                action();
            }
            catch (Java.Lang.Exception exception)
            {
                System.Diagnostics.Trace.TraceInformation($"Nearby: {exception.Message}");
            }
        }

        private void Fail(NsdFailure error)
        {
            if (!isStopped)
            {
                owner.Failed?.Invoke(new NearbyException(NearbyError.DiscoveryUnavailable, $"The search of Android failed: {error}."));
            }
        }

        private async Task ResolveAsync(NsdServiceInfo service)
        {
            var name = service.ServiceName ?? string.Empty;
            lock (present)
            {
                present.Add(name);
            }

            await resolving.WaitAsync().ConfigureAwait(false);
            try
            {
                for (var attempt = 0; attempt < MaximumAttempts && !isStopped && IsPresent(name); attempt++)
                {
                    var listener = new ResolveListener();
#pragma warning disable CA1422 // The replacement needs Android 14.
                    manager.ResolveService(service, listener);
#pragma warning restore CA1422
                    if (await listener.Result.ConfigureAwait(false) is { } resolved)
                    {
                        if (!isStopped && IsPresent(name) && ToService(name, resolved) is { } found)
                        {
                            owner.Found?.Invoke(found);
                        }

                        return;
                    }

                    await Task.Delay(Pause).ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceWarning($"Nearby: {exception}");
            }
            finally
            {
                resolving.Release();
            }
        }

        private bool IsPresent(string name)
        {
            lock (present)
            {
                return present.Contains(name);
            }
        }

        private void Disappeared(string name)
        {
            lock (present)
            {
                present.Remove(name);
            }

            if (!isStopped)
            {
                owner.Lost?.Invoke(name);
            }
        }

        private static DiscoveredService? ToService(string name, NsdServiceInfo service)
        {
            IEnumerable<Java.Net.InetAddress?> hosts;
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
            {
                hosts = service.HostAddresses;
            }
            else
            {
#pragma warning disable CA1422
                hosts = [service.Host];
#pragma warning restore CA1422
            }

            var endPoints = hosts.Select(ToAddress).OfType<IPAddress>().Select(address => new IPEndPoint(address, service.Port)).ToList();
            var text = service.Attributes?.ToDictionary(entry => entry.Key, entry => entry.Value is { } value ? Encoding.UTF8.GetString(value) : string.Empty) ?? [];
            return endPoints.Count == 0 ? null : new DiscoveredService(name, endPoints, text);
        }

        private static IPAddress? ToAddress(Java.Net.InetAddress? host)
        {
            if (host?.GetAddress() is not { } bytes)
            {
                return null;
            }

            var address = new IPAddress(bytes);
            if (address.IsIPv6LinkLocal && host is Java.Net.Inet6Address { ScopeId: > 0 } scoped)
            {
                address.ScopeId = scoped.ScopeId;
            }

            return address;
        }

        private sealed class RegistrationListener(Session session) : Java.Lang.Object, NsdManager.IRegistrationListener
        {
            public void OnRegistrationFailed(NsdServiceInfo? serviceInfo, NsdFailure errorCode) => session.Fail(errorCode);

            public void OnServiceRegistered(NsdServiceInfo? serviceInfo)
            {
            }

            public void OnServiceUnregistered(NsdServiceInfo? serviceInfo)
            {
            }

            public void OnUnregistrationFailed(NsdServiceInfo? serviceInfo, NsdFailure errorCode)
            {
            }
        }

        private sealed class DiscoveryListener(Session session) : Java.Lang.Object, NsdManager.IDiscoveryListener
        {
            public void OnDiscoveryStarted(string? serviceType)
            {
            }

            public void OnDiscoveryStopped(string? serviceType)
            {
            }

            public void OnServiceFound(NsdServiceInfo? serviceInfo)
            {
                if (serviceInfo is not null)
                {
                    _ = session.ResolveAsync(serviceInfo);
                }
            }

            public void OnServiceLost(NsdServiceInfo? serviceInfo) => session.Disappeared(serviceInfo?.ServiceName ?? string.Empty);

            public void OnStartDiscoveryFailed(string? serviceType, NsdFailure errorCode) => session.Fail(errorCode);

            public void OnStopDiscoveryFailed(string? serviceType, NsdFailure errorCode)
            {
            }
        }

        private sealed class ResolveListener : Java.Lang.Object, NsdManager.IResolveListener
        {
            private readonly TaskCompletionSource<NsdServiceInfo?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<NsdServiceInfo?> Result => result.Task;

            public void OnResolveFailed(NsdServiceInfo? serviceInfo, NsdFailure errorCode) => result.TrySetResult(null);

            public void OnServiceResolved(NsdServiceInfo? serviceInfo) => result.TrySetResult(serviceInfo);
        }
    }
}
