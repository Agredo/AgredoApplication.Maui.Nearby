using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AgredoApplication.Nearby.Discovery;

/// <summary>
/// Bonjour on iOS and macOS through dnssd.h. This asks the service of the system, so it needs no multicast
/// entitlement, only <c>NSBonjourServices</c> and <c>NSLocalNetworkUsageDescription</c> in Info.plist.
/// </summary>
[SupportedOSPlatform("ios")]
[SupportedOSPlatform("macos")]
[SupportedOSPlatform("maccatalyst")]
internal sealed unsafe class AppleDiscovery : IServiceDiscovery
{
    private const string SystemLibrary = "/usr/lib/libSystem.dylib";
    private const string Domain = "local.";
    private const uint FlagAdd = 0x2;
    private const int PolicyDenied = -65570;
    private const int AddressFamily4 = 2;
    private const int AddressFamily6 = 30;

    private readonly Lock gate = new();
    private Session? session;

    public event Action<DiscoveredService>? Found;
    public event Action<string>? Lost;
    public event Action<NearbyException>? Failed;

    public Task StartAsync(ServiceAnnouncement announcement, CancellationToken cancellation)
    {
        lock (gate)
        {
            if (session is not null)
            {
                return Task.CompletedTask;
            }

            var next = new Session(this, announcement.Type);
            try
            {
                next.Start(announcement);
            }
            catch
            {
                next.Stop();
                throw;
            }

            session = next;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        Session? last;
        lock (gate)
        {
            last = session;
            session = null;
        }

        // Waits for callbacks that are running, so it must not block the caller.
        return last is null ? Task.CompletedTask : Task.Run(last.Stop);
    }

    private static NearbyException ErrorOf(int code) => code == PolicyDenied
        ? new NearbyException(NearbyError.PermissionDenied, "Access to the local network is not allowed.")
        : new NearbyException(NearbyError.DiscoveryUnavailable, $"Bonjour answered with error {code}.");

    /// <summary>
    /// All callbacks and changes run on one serial queue. That is what makes it safe to end a request: none of its
    /// callbacks can be running then.
    /// </summary>
    private sealed class Session(AppleDiscovery owner, string type)
    {
        private readonly nint queue = dispatch_queue_create("nearby.discovery", 0);
        private readonly List<Request> requests = [];
        private readonly Dictionary<string, Service> services = [];
        private bool isStopped;

        public void Start(ServiceAnnouncement announcement)
        {
            var text = TextRecord.Write(announcement.Text);
            Add(null, (request, context) =>
            {
                fixed (byte* record = text)
                {
                    return DNSServiceRegister(&request->Value, 0, 0, announcement.Name, type, Domain, null, BinaryPrimitives.ReverseEndianness((ushort)announcement.Port), (ushort)text.Length, record, &OnRegistered, context);
                }
            });
            Add(null, (request, context) => DNSServiceBrowse(&request->Value, 0, 0, type, Domain, &OnBrowsed, context));
        }

        public void Stop() => Run(() =>
        {
            isStopped = true;
            lock (requests)
            {
                requests.ForEach(request => request.End());
                requests.Clear();
            }

            services.Clear();
        });

        private delegate int Begin(Slot* request, nint context);

        private Request Add(Service? service, Begin begin)
        {
            var request = new Request(this, service);
            var error = begin(request.Reference, request.Context);
            if (error == 0)
            {
                error = DNSServiceSetDispatchQueue(request.Reference->Value, queue);
            }

            if (error != 0)
            {
                request.End();
                throw ErrorOf(error);
            }

            // Start runs on another thread than the callbacks.
            lock (requests)
            {
                requests.Add(request);
            }

            return request;
        }

        private void Remove(Request request)
        {
            lock (requests)
            {
                requests.Remove(request);
            }

            request.End();
        }

        private void Fail(int error)
        {
            if (!isStopped)
            {
                owner.Failed?.Invoke(ErrorOf(error));
            }
        }

        private void Browsed(uint flags, uint network, string name)
        {
            if (isStopped)
            {
                return;
            }

            // The same device is reported once for every network that both are in.
            if ((flags & FlagAdd) == 0)
            {
                if (services.TryGetValue(name, out var gone) && gone.Networks.Remove(network, out var ended))
                {
                    ended.ForEach(Remove);
                    gone.EndPoints.RemoveAll(entry => entry.Network == network);
                    if (gone.Networks.Count == 0)
                    {
                        services.Remove(name);
                        owner.Lost?.Invoke(name);
                    }
                }

                return;
            }

            if (!services.TryGetValue(name, out var service))
            {
                services[name] = service = new Service(name);
            }

            if (service.Networks.ContainsKey(network))
            {
                return;
            }

            var open = service.Networks[network] = [];
            Try(() => open.Add(Add(service, (request, context) => DNSServiceResolve(&request->Value, 0, network, name, type, Domain, &OnResolved, context))));
        }

        private void Resolved(Service service, uint network, string host, ushort port, Dictionary<string, string> text)
        {
            if (isStopped || !service.Networks.TryGetValue(network, out var open))
            {
                return;
            }

            service.Port = port;
            service.Text = text;

            // Resolve goes on and reports changes. One question for the address per network is enough.
            if (open.Count == 1)
            {
                Try(() => open.Add(Add(service, (request, context) => DNSServiceGetAddrInfo(&request->Value, 0, network, 0, host, &OnAddress, context))));
            }

            Report(service);
        }

        private void Addressed(Service service, uint flags, uint network, IPAddress address)
        {
            if (isStopped)
            {
                return;
            }

            if ((flags & FlagAdd) == 0)
            {
                service.EndPoints.Remove((network, address));
            }
            else if (!service.EndPoints.Contains((network, address)))
            {
                service.EndPoints.Add((network, address));
            }

            Report(service);
        }

        private void Report(Service service)
        {
            if (service.EndPoints.Count > 0 && service.Port != 0)
            {
                owner.Found?.Invoke(new DiscoveredService(service.Name, service.EndPoints.Select(entry => new IPEndPoint(entry.Address, service.Port)).Distinct().ToList(), service.Text));
            }
        }

        private void Try(Action action)
        {
            try
            {
                action();
            }
            catch (NearbyException exception)
            {
                owner.Failed?.Invoke(exception);
            }
        }

        private void Run(Action action)
        {
            var handle = GCHandle.Alloc(action);
            try
            {
                dispatch_sync_f(queue, GCHandle.ToIntPtr(handle), &OnRun);
            }
            finally
            {
                handle.Free();
            }
        }

        // An exception must never leave a callback, that would end the app.
        private static void React(nint context, int error, Action<Request> action)
        {
            try
            {
                if (GCHandle.FromIntPtr(context).Target is Request request)
                {
                    if (error != 0)
                    {
                        request.Session.Fail(error);
                    }
                    else
                    {
                        action(request);
                    }
                }
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceError($"Nearby: {exception}");
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnRun(nint context) => ((Action)GCHandle.FromIntPtr(context).Target!)();

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnRegistered(nint reference, uint flags, int error, byte* name, byte* type, byte* domain, nint context) =>
            React(context, error, _ => { });

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnBrowsed(nint reference, uint flags, uint network, int error, byte* name, byte* type, byte* domain, nint context)
        {
            var text = Marshal.PtrToStringUTF8((nint)name) ?? string.Empty;
            React(context, error, request => request.Session.Browsed(flags, network, text));
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnResolved(nint reference, uint flags, uint network, int error, byte* fullName, byte* host, ushort port, ushort textLength, byte* text, nint context)
        {
            var hostName = Marshal.PtrToStringUTF8((nint)host) ?? string.Empty;
            var values = error == 0 ? TextRecord.Read(new ReadOnlySpan<byte>(text, textLength)) : [];
            React(context, error, request => request.Session.Resolved(request.Service!, network, hostName, BinaryPrimitives.ReverseEndianness(port), values));
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnAddress(nint reference, uint flags, uint network, int error, byte* host, byte* address, uint lifetime, nint context)
        {
            // Some devices only have an address of one kind, and the missing one is reported as an error.
            if (error == 0 && AddressOf(address) is { } found)
            {
                React(context, 0, request => request.Session.Addressed(request.Service!, flags, network, found));
            }
        }

        private static IPAddress? AddressOf(byte* address) => address == null ? null : address[1] switch
        {
            AddressFamily4 => new IPAddress(new ReadOnlySpan<byte>(address + 4, 4)),
            AddressFamily6 => new IPAddress(new ReadOnlySpan<byte>(address + 8, 16), *(uint*)(address + 24)),
            _ => null,
        };

        private sealed class Request
        {
            private GCHandle self;

            public Request(Session session, Service? service)
            {
                Session = session;
                Service = service;
                self = GCHandle.Alloc(this);
                Reference = (Slot*)NativeMemory.AllocZeroed((nuint)sizeof(Slot));
            }

            public Session Session { get; }

            public Service? Service { get; }

            public Slot* Reference { get; private set; }

            public nint Context => GCHandle.ToIntPtr(self);

            /// <summary>Only on the queue, or before the queue knows the request.</summary>
            public void End()
            {
                if (Reference == null)
                {
                    return;
                }

                if (Reference->Value != 0)
                {
                    DNSServiceRefDeallocate(Reference->Value);
                }

                NativeMemory.Free(Reference);
                Reference = null;
                self.Free();
            }
        }

        private struct Slot
        {
            public nint Value;
        }

        private sealed class Service(string name)
        {
            public string Name { get; } = name;
            public ushort Port { get; set; }
            public Dictionary<string, string> Text { get; set; } = [];
            public Dictionary<uint, List<Request>> Networks { get; } = [];
            public List<(uint Network, IPAddress Address)> EndPoints { get; } = [];
        }

        [DllImport(SystemLibrary)]
        private static extern int DNSServiceRegister(nint* reference, uint flags, uint network, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string type, [MarshalAs(UnmanagedType.LPUTF8Str)] string domain, [MarshalAs(UnmanagedType.LPUTF8Str)] string? host, ushort port, ushort textLength, byte* text, delegate* unmanaged[Cdecl]<nint, uint, int, byte*, byte*, byte*, nint, void> callback, nint context);

        [DllImport(SystemLibrary)]
        private static extern int DNSServiceBrowse(nint* reference, uint flags, uint network, [MarshalAs(UnmanagedType.LPUTF8Str)] string type, [MarshalAs(UnmanagedType.LPUTF8Str)] string domain, delegate* unmanaged[Cdecl]<nint, uint, uint, int, byte*, byte*, byte*, nint, void> callback, nint context);

        [DllImport(SystemLibrary)]
        private static extern int DNSServiceResolve(nint* reference, uint flags, uint network, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string type, [MarshalAs(UnmanagedType.LPUTF8Str)] string domain, delegate* unmanaged[Cdecl]<nint, uint, uint, int, byte*, byte*, ushort, ushort, byte*, nint, void> callback, nint context);

        [DllImport(SystemLibrary)]
        private static extern int DNSServiceGetAddrInfo(nint* reference, uint flags, uint network, uint protocol, [MarshalAs(UnmanagedType.LPUTF8Str)] string host, delegate* unmanaged[Cdecl]<nint, uint, uint, int, byte*, byte*, uint, nint, void> callback, nint context);

        [DllImport(SystemLibrary)]
        private static extern int DNSServiceSetDispatchQueue(nint reference, nint queue);

        [DllImport(SystemLibrary)]
        private static extern void DNSServiceRefDeallocate(nint reference);

        [DllImport(SystemLibrary)]
        private static extern nint dispatch_queue_create([MarshalAs(UnmanagedType.LPUTF8Str)] string label, nint attributes);

        [DllImport(SystemLibrary)]
        private static extern void dispatch_sync_f(nint queue, nint context, delegate* unmanaged[Cdecl]<nint, void> work);
    }
}
