using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AgredoApplication.Nearby.Discovery;

/// <summary>Bonjour on Windows 10 1809 and newer through windns.h. Needs no installation and no administrator.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsDiscovery : IServiceDiscovery
{
    private const string Library = "dnsapi.dll";
    private const uint RequestVersion = 1;
    private const int Pending = 9506;
    private const int Cancelled = 1223;
    private const int NothingFound = 9701;
    private const ushort PointerRecord = 12;
    private const int FreeRecordList = 1;

    private readonly Lock gate = new();
    private Session? session;

    public event Action<DiscoveredService>? Found;
    public event Action<string>? Lost;
    public event Action<NearbyException>? Failed;

    public async Task StartAsync(ServiceAnnouncement announcement, CancellationToken cancellation)
    {
        Session next;
        lock (gate)
        {
            if (session is not null)
            {
                return;
            }

            session = next = new Session(this, announcement);
        }

        try
        {
            await next.StartAsync(cancellation).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync()
    {
        Session? last;
        lock (gate)
        {
            last = session;
            session = null;
        }

        if (last is not null)
        {
            await last.StopAsync().ConfigureAwait(false);
        }
    }

    private static NearbyException ErrorOf(int code) => new(NearbyError.DiscoveryUnavailable, $"The DNS service of Windows answered with error {code}.");

    /// <summary>
    /// Windows calls back on threads of its own, and the last call can come after a request was cancelled. So every
    /// request keeps its memory until its last call. What can no longer be waited for stays allocated: a few hundred
    /// bytes are better than a crash.
    /// </summary>
    private sealed class Session(WindowsDiscovery owner, ServiceAnnouncement announcement)
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

        private readonly Lock gate = new();
        private readonly HashSet<string> resolving = [];
        private readonly Dictionary<string, HashSet<IPEndPoint>> services = [];
        private readonly string suffix = $".{announcement.Type}.local";
        private Registration? registration;
        private Browsing? browsing;
        private bool isStopped;

        public async Task StartAsync(CancellationToken cancellation)
        {
            registration = new Registration(announcement, suffix);
            await registration.StartAsync().WaitAsync(Patience, cancellation).ConfigureAwait(false);
            browsing = new Browsing(this, $"{announcement.Type}.local");
            browsing.Start();
        }

        public async Task StopAsync()
        {
            lock (gate)
            {
                isStopped = true;
                services.Clear();
            }

            if (browsing is not null)
            {
                await browsing.StopAsync(Patience).ConfigureAwait(false);
            }

            if (registration is not null)
            {
                await registration.StopAsync(Patience).ConfigureAwait(false);
            }
        }

        private unsafe void Browsed(int status, Record* records)
        {
            if (status is Cancelled or NothingFound)
            {
                return;
            }

            if (status != 0)
            {
                if (!isStopped)
                {
                    owner.Failed?.Invoke(ErrorOf(status));
                }

                return;
            }

            for (var record = records; record != null; record = record->Next)
            {
                if (record->Type != PointerRecord || Marshal.PtrToStringUni(record->Target) is not { } full || !full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (record->Lifetime == 0)
                {
                    Disappeared(full);
                }
                else
                {
                    Resolve(full);
                }
            }
        }

        private void Disappeared(string full)
        {
            lock (gate)
            {
                if (!services.Remove(full))
                {
                    return;
                }
            }

            owner.Lost?.Invoke(full[..^suffix.Length]);
        }

        private void Resolve(string full)
        {
            lock (gate)
            {
                if (isStopped || !resolving.Add(full))
                {
                    return;
                }
            }

            new Resolution(this, full).Start();
        }

        private unsafe void Resolved(string full, Instance* instance)
        {
            DiscoveredService? service = null;
            lock (gate)
            {
                resolving.Remove(full);
                if (instance == null || isStopped)
                {
                    return;
                }

                if (!services.TryGetValue(full, out var endPoints))
                {
                    services[full] = endPoints = [];
                }

                // A device that started again has the same name and another port.
                endPoints.RemoveWhere(endPoint => endPoint.Port != instance->Port);
                if (instance->Address4 != null)
                {
                    endPoints.Add(new IPEndPoint(new IPAddress(new ReadOnlySpan<byte>(instance->Address4, 4)), instance->Port));
                }

                if (instance->Address6 != null)
                {
                    var address = new IPAddress(new ReadOnlySpan<byte>(instance->Address6, 16));
                    if (address.IsIPv6LinkLocal)
                    {
                        address.ScopeId = instance->Network;
                    }

                    endPoints.Add(new IPEndPoint(address, instance->Port));
                }

                if (endPoints.Count > 0)
                {
                    var text = new Dictionary<string, string>();
                    for (var i = 0; i < instance->PropertyCount; i++)
                    {
                        if (Marshal.PtrToStringUni(instance->Keys[i]) is { } key)
                        {
                            text[key] = Marshal.PtrToStringUni(instance->Values[i]) ?? string.Empty;
                        }
                    }

                    service = new DiscoveredService(full[..^suffix.Length], [.. endPoints], text);
                }
            }

            if (service is not null)
            {
                owner.Found?.Invoke(service);
            }
        }

        private static void Guard(Action action)
        {
            // An exception must never leave a callback, that would end the app.
            try
            {
                action();
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceError($"Nearby: {exception}");
            }
        }

        private static T? TargetOf<T>(nint context) where T : class => GCHandle.FromIntPtr(context).Target as T;

        private sealed class Registration
        {
            private readonly Memory memory = new();
            private readonly unsafe RegisterRequest* request;
            private readonly unsafe Cancellation* cancellation;
            private TaskCompletionSource<int> answer = NewAnswer();
            private GCHandle self;

            public unsafe Registration(ServiceAnnouncement announcement, string suffix)
            {
                var instance = memory.Allocate<Instance>();
                instance->Name = memory.Text(announcement.Name + suffix);
                instance->Host = memory.Text($"{Dns.GetHostName()}.local");
                instance->Port = (ushort)announcement.Port;
                instance->PropertyCount = (uint)announcement.Text.Count;
                instance->Keys = (nint*)memory.Allocate(announcement.Text.Count * sizeof(nint));
                instance->Values = (nint*)memory.Allocate(announcement.Text.Count * sizeof(nint));
                var index = 0;
                foreach (var (key, value) in announcement.Text)
                {
                    instance->Keys[index] = memory.Text(key);
                    instance->Values[index++] = memory.Text(value);
                }

                self = GCHandle.Alloc(this);
                cancellation = memory.Allocate<Cancellation>();
                request = memory.Allocate<RegisterRequest>();
                request->Version = RequestVersion;
                request->Instance = instance;
                request->Callback = &OnRegistered;
                request->Context = GCHandle.ToIntPtr(self);
            }

            public async Task StartAsync()
            {
                var status = Register();
                if (status == Pending)
                {
                    status = await answer.Task.ConfigureAwait(false);
                }

                if (status != 0)
                {
                    throw ErrorOf(status);
                }
            }

            public async Task StopAsync(TimeSpan patience)
            {
                answer = NewAnswer();
                if (Deregister() == Pending)
                {
                    try
                    {
                        await answer.Task.WaitAsync(patience).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        return;
                    }
                }

                self.Free();
                memory.Free();
            }

            private unsafe int Register() => DnsServiceRegister(request, cancellation);

            private unsafe int Deregister() => DnsServiceDeRegister(request, null);

            private static TaskCompletionSource<int> NewAnswer() => new(TaskCreationOptions.RunContinuationsAsynchronously);

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static unsafe void OnRegistered(int status, nint context, Instance* instance)
            {
                if (instance != null)
                {
                    DnsServiceFreeInstance(instance);
                }

                Guard(() => TargetOf<Registration>(context)?.answer.TrySetResult(status));
            }
        }

        private sealed class Browsing
        {
            private readonly Memory memory = new();
            private readonly Session session;
            private readonly unsafe BrowseRequest* request;
            private readonly unsafe Cancellation* cancellation;
            private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private GCHandle self;
            private bool isRunning;

            public unsafe Browsing(Session session, string query)
            {
                this.session = session;
                self = GCHandle.Alloc(this);
                cancellation = memory.Allocate<Cancellation>();
                request = memory.Allocate<BrowseRequest>();
                request->Version = RequestVersion;
                request->Query = memory.Text(query);
                request->Callback = &OnBrowsed;
                request->Context = GCHandle.ToIntPtr(self);
            }

            public unsafe void Start()
            {
                var status = DnsServiceBrowse(request, cancellation);
                if (status != Pending)
                {
                    throw ErrorOf(status);
                }

                isRunning = true;
            }

            public async Task StopAsync(TimeSpan patience)
            {
                if (isRunning && Cancel() == 0)
                {
                    try
                    {
                        await ended.Task.WaitAsync(patience).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        return;
                    }
                }

                self.Free();
                memory.Free();
            }

            private unsafe int Cancel() => DnsServiceBrowseCancel(cancellation);

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static unsafe void OnBrowsed(int status, nint context, Record* records)
            {
                Guard(() =>
                {
                    if (TargetOf<Browsing>(context) is { } browsing)
                    {
                        browsing.session.Browsed(status, records);
                        if (status == Cancelled)
                        {
                            browsing.ended.TrySetResult();
                        }
                    }
                });
                if (records != null)
                {
                    DnsFree(records, FreeRecordList);
                }
            }
        }

        /// <summary>Answers once, also when nothing was found, and cleans up after itself then.</summary>
        private sealed unsafe class Resolution
        {
            private readonly Memory memory = new();
            private readonly Session session;
            private readonly string name;
            private readonly ResolveRequest* request;
            private readonly unsafe Cancellation* cancellation;
            private GCHandle self;

            public Resolution(Session session, string name)
            {
                this.session = session;
                this.name = name;
                self = GCHandle.Alloc(this);
                cancellation = memory.Allocate<Cancellation>();
                request = memory.Allocate<ResolveRequest>();
                request->Version = RequestVersion;
                request->Query = memory.Text(name);
                request->Callback = &OnResolved;
                request->Context = GCHandle.ToIntPtr(self);
            }

            public void Start()
            {
                if (DnsServiceResolve(request, cancellation) != Pending)
                {
                    End(null);
                }
            }

            private void End(Instance* instance)
            {
                session.Resolved(name, instance);
                self.Free();
                memory.Free();
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static void OnResolved(int status, nint context, Instance* instance)
            {
                Guard(() => TargetOf<Resolution>(context)?.End(status == 0 ? instance : null));
                if (instance != null)
                {
                    DnsServiceFreeInstance(instance);
                }
            }
        }
    }

    /// <summary>Unmanaged memory that is given back in one go.</summary>
    private sealed unsafe class Memory
    {
        private readonly List<nint> blocks = [];

        public T* Allocate<T>() where T : unmanaged => (T*)Allocate(sizeof(T));

        public void* Allocate(int bytes)
        {
            var block = NativeMemory.AllocZeroed((nuint)Math.Max(bytes, 1));
            blocks.Add((nint)block);
            return block;
        }

        public nint Text(string text)
        {
            var block = (char*)Allocate((text.Length + 1) * sizeof(char));
            text.CopyTo(new Span<char>(block, text.Length));
            return (nint)block;
        }

        public void Free()
        {
            blocks.ForEach(block => NativeMemory.Free((void*)block));
            blocks.Clear();
        }
    }

#pragma warning disable CS0649 // Windows fills in the fields, or they have to be 0.
    private unsafe struct Cancellation
    {
        public nint Reserved;
    }

    private unsafe struct Instance
    {
        public nint Name;
        public nint Host;
        public byte* Address4;
        public byte* Address6;
        public ushort Port;
        public ushort Priority;
        public ushort Weight;
        public uint PropertyCount;
        public nint* Keys;
        public nint* Values;
        public uint Network;
    }

    private unsafe struct RegisterRequest
    {
        public uint Version;
        public uint Network;
        public Instance* Instance;
        public delegate* unmanaged[Stdcall]<int, nint, Instance*, void> Callback;
        public nint Context;
        public nint Credentials;
        public int IsUnicast;
    }

    private unsafe struct BrowseRequest
    {
        public uint Version;
        public uint Network;
        public nint Query;
        public delegate* unmanaged[Stdcall]<int, nint, Record*, void> Callback;
        public nint Context;
    }

    private unsafe struct ResolveRequest
    {
        public uint Version;
        public uint Network;
        public nint Query;
        public delegate* unmanaged[Stdcall]<int, nint, Instance*, void> Callback;
        public nint Context;
    }

    /// <summary>The start of DNS_RECORD, with the data of a PTR record.</summary>
    private unsafe struct Record
    {
        public Record* Next;
        public nint Name;
        public ushort Type;
        public ushort DataLength;
        public uint Flags;
        public uint Lifetime;
        public uint Reserved;
        public nint Target;
    }
#pragma warning restore CS0649

    [DllImport(Library)]
    private static extern unsafe int DnsServiceRegister(RegisterRequest* request, Cancellation* cancellation);

    [DllImport(Library)]
    private static extern unsafe int DnsServiceDeRegister(RegisterRequest* request, Cancellation* cancellation);

    [DllImport(Library)]
    private static extern unsafe int DnsServiceBrowse(BrowseRequest* request, Cancellation* cancellation);

    [DllImport(Library)]
    private static extern unsafe int DnsServiceBrowseCancel(Cancellation* cancellation);

    [DllImport(Library)]
    private static extern unsafe int DnsServiceResolve(ResolveRequest* request, Cancellation* cancellation);

    [DllImport(Library)]
    private static extern unsafe void DnsServiceFreeInstance(Instance* instance);

    [DllImport(Library)]
    private static extern unsafe void DnsFree(void* data, int type);
}
