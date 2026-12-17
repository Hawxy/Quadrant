using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.NetworkManagement.Dns;

namespace Quadrant.Transport.Discovery;

/// <summary>
/// A host advertising itself on the local network. Nothing here is authenticated: connecting still checks the
/// host's certificate against the paired fingerprint, or asks for a PIN.
/// </summary>
/// <param name="Instance">The DNS-SD instance name, unique per host.</param>
/// <param name="Address">The connect address, "ip:port".</param>
public sealed record DiscoveredHost(string Instance, string Name, string Fingerprint, bool PairingOpen, int Version, string Address);

/// <summary>
/// Finds hosts on the local network over multicast DNS. One browse runs for the browser's lifetime (started again
/// only if Windows ends it), and every <see cref="RefreshInterval"/> each known host is resolved again: a host that
/// stops answering drops out after <see cref="ExpireAfter"/>. Events are raised on thread-pool threads.
/// </summary>
/// <remarks>
/// Windows answers each browse notification on a thread-pool thread that calls the DNS Client service, and a
/// browse that is cancelled can leave those calls waiting for good, so the browse is not restarted on a schedule.
/// No call into Windows is made while holding the lock, which <see cref="Hosts"/> takes on the UI thread.
/// </remarks>
public sealed unsafe class HostBrowser : IDisposable
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ExpireAfter = TimeSpan.FromSeconds(16);

    private const int TypePtr = 12;
    private const int ErrorCancelled = 1223;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (DiscoveredHost Host, long Seen)> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _resolving = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _timer;
    private Operation? _browse;
    private bool _browseEnded;
    private bool _disposed;

    /// <summary>1 while a refresh runs, so a slow one makes the next tick skip rather than wait.</summary>
    private int _refreshing;

    public HostBrowser()
    {
        _timer = new Timer(_ => Refresh(), null, TimeSpan.Zero, RefreshInterval);
    }

    /// <summary>A host appeared, or its advertisement changed.</summary>
    public event Action<DiscoveredHost>? Found;

    /// <summary>A host withdrew its advertisement or stopped answering; the argument is its instance name.</summary>
    public event Action<string>? Lost;

    public IReadOnlyList<DiscoveredHost> Hosts
    {
        get
        {
            lock (_lock)
                return [.. _hosts.Values.Select(h => h.Host)];
        }
    }

    public void Dispose()
    {
        Operation? browse;
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            browse = _browse;
            _browse = null;
        }

        _timer.Dispose();
        browse?.CancelBrowse();
    }

    private void Refresh()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) != 0)
            return;

        try
        {
            RestartBrowseIfEnded();

            var lost = new List<string>();
            var recheck = new List<string>();
            lock (_lock)
            {
                if (_disposed)
                    return;

                var now = Environment.TickCount64;
                foreach (var (instance, entry) in _hosts)
                {
                    if (now - entry.Seen > (long)ExpireAfter.TotalMilliseconds)
                        lost.Add(instance);
                    else if (_resolving.Add(instance))
                        recheck.Add(instance);
                }

                foreach (var instance in lost)
                    _hosts.Remove(instance);
            }

            foreach (var instance in recheck)
                Resolve(instance);

            foreach (var instance in lost)
                Lost?.Invoke(instance);
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    /// <summary>Starts the browse the first time, and again when Windows ended it with an error.</summary>
    private void RestartBrowseIfEnded()
    {
        Operation? ended;
        lock (_lock)
        {
            if (_disposed || (_browse is not null && !_browseEnded))
                return;

            ended = _browse;
            _browse = null;
            _browseEnded = false;
        }

        ended?.CancelBrowse();
        var browse = Operation.Browse(this);
        lock (_lock)
        {
            if (!_disposed)
            {
                _browse = browse;
                return;
            }
        }

        browse?.CancelBrowse();
    }

    private void OnBrowseEnded(Operation operation)
    {
        lock (_lock)
        {
            if (_browse == operation)
                _browseEnded = true;
        }
    }

    /// <summary>Resolves a host the caller added to <see cref="_resolving"/>, and takes it out again if the call fails.</summary>
    private void Resolve(string fullName)
    {
        if (Operation.Resolve(this, fullName))
            return;

        lock (_lock)
            _resolving.Remove(fullName);
    }

    /// <summary>Browse and resolve calls Windows has not finished with yet, for tests.</summary>
    internal static int PendingOperations => Volatile.Read(ref Operation.Pending);

    private void OnBrowsed(DNS_RECORDW* records)
    {
        if (Volatile.Read(ref _disposed))
            return;

        for (var record = records; record is not null; record = record->pNext)
        {
            if (record->wType != TypePtr || record->Data.PTR.pNameHost.Value is null)
                continue;

            var fullName = record->Data.PTR.pNameHost.ToString();
            if (record->dwTtl == 0)
            {
                bool removed;
                lock (_lock)
                    removed = _hosts.Remove(fullName);

                if (removed)
                    Lost?.Invoke(fullName);

                continue;
            }

            lock (_lock)
            {
                if (_disposed || !_resolving.Add(fullName))
                    continue;

                if (_hosts.TryGetValue(fullName, out var known))
                    _hosts[fullName] = known with { Seen = Environment.TickCount64 };
            }

            Resolve(fullName);
        }
    }

    private void OnResolved(string fullName, DNS_SERVICE_INSTANCE* instance)
    {
        DiscoveredHost? host = null;
        if (instance is not null)
            host = Read(fullName, instance);

        var changed = false;
        lock (_lock)
        {
            _resolving.Remove(fullName);
            if (host is null || _disposed)
                return;

            changed = !_hosts.TryGetValue(fullName, out var known) || known.Host != host;
            _hosts[fullName] = (host, Environment.TickCount64);
        }

        if (changed)
            Found?.Invoke(host);
    }

    private static DiscoveredHost? Read(string fullName, DNS_SERVICE_INSTANCE* instance)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < instance->dwPropertyCount; i++)
            properties[instance->keys[i].ToString()] = instance->values[i].Value is null ? "" : instance->values[i].ToString();

        if (!properties.TryGetValue(ServiceDiscovery.FingerprintKey, out var fingerprint) || fingerprint.Length != 64)
            return null;

        IPAddress address;
        if (instance->ip4Address is not null)
        {
            address = new IPAddress(*instance->ip4Address);
        }
        else if (instance->ip6Address is not null)
        {
            address = new IPAddress(new ReadOnlySpan<byte>(instance->ip6Address, 16), instance->dwInterfaceIndex);
        }
        else
        {
            return null;
        }

        var name = properties.GetValueOrDefault(ServiceDiscovery.NameKey) ?? fullName.Split('.')[0];
        int.TryParse(properties.GetValueOrDefault(ServiceDiscovery.VersionKey), NumberStyles.None, CultureInfo.InvariantCulture, out var version);
        var endPoint = new IPEndPoint(address.AddressFamily == AddressFamily.InterNetworkV6 ? address : address.MapToIPv4(), instance->wPort);
        return new DiscoveredHost(fullName, name, fingerprint.ToUpperInvariant(), properties.GetValueOrDefault(ServiceDiscovery.PairingKey) == "1", version, endPoint.ToString());
    }

    /// <summary>
    /// One browse or resolve call, with the native memory it needs. The memory is released when Windows reports the
    /// call finished or cancelled; until then the operation keeps the browser alive, and callbacks after
    /// <see cref="Dispose"/> are ignored.
    /// </summary>
    /// <remarks>
    /// Windows may make the final callback on the calling thread, before <c>DnsServiceResolve</c> or
    /// <c>DnsServiceBrowseCancel</c> returns (it does on Arm64), and that call still uses the memory afterwards. So
    /// the memory has two owners, the call and the final callback, and is freed when both have let go.
    /// </remarks>
    private sealed class Operation
    {
        internal static int Pending;

        private readonly HostBrowser _browser;
        private readonly string _query;
        private readonly char* _name;
        private readonly DNS_SERVICE_CANCEL* _cancel;
        private void* _request;
        private GCHandle _handle;
        private int _owners = 2;

        private Operation(HostBrowser browser, string name)
        {
            _browser = browser;
            _query = name;
            _name = (char*)NativeMemory.Alloc((nuint)(name.Length + 1), sizeof(char));
            name.CopyTo(new Span<char>(_name, name.Length));
            _name[name.Length] = '\0';
            _cancel = (DNS_SERVICE_CANCEL*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_CANCEL));
            _handle = GCHandle.Alloc(this);
            Interlocked.Increment(ref Pending);
        }

        public static Operation? Browse(HostBrowser browser)
        {
            var operation = new Operation(browser, ServiceDiscovery.ServiceType);
            var request = (DNS_SERVICE_BROWSE_REQUEST*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_BROWSE_REQUEST));
            request->Version = (uint)DNS_QUERY_OPTIONS.DNS_QUERY_REQUEST_VERSION1;
            request->QueryName = operation._name;
            request->Anonymous.pBrowseCallback = &OnBrowse;
            request->pQueryContext = (void*)GCHandle.ToIntPtr(operation._handle);
            operation._request = request;
            if (PInvoke.DnsServiceBrowse(request, operation._cancel) == ServiceDiscovery.RequestPending)
                return operation;

            operation.Free();
            return null;
        }

        public static bool Resolve(HostBrowser browser, string fullName)
        {
            var operation = new Operation(browser, fullName);
            var request = (DNS_SERVICE_RESOLVE_REQUEST*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_RESOLVE_REQUEST));
            request->Version = (uint)DNS_QUERY_OPTIONS.DNS_QUERY_REQUEST_VERSION1;
            request->QueryName = operation._name;
            request->pResolveCompletionCallback = &OnResolve;
            request->pQueryContext = (void*)GCHandle.ToIntPtr(operation._handle);
            operation._request = request;
            if (PInvoke.DnsServiceResolve(request, operation._cancel) == ServiceDiscovery.RequestPending)
            {
                operation.Release();
                return true;
            }

            operation.Free();
            return false;
        }

        /// <summary>
        /// Stops the browse; Windows then calls back once more with ERROR_CANCELLED. The memory is freed once both
        /// this call and that callback are done, in whichever order they finish.
        /// </summary>
        public void CancelBrowse()
        {
            if (PInvoke.DnsServiceBrowseCancel(_cancel) != 0)
                Release(); // No callback will come.

            Release();
        }

        private void Release()
        {
            if (Interlocked.Decrement(ref _owners) == 0)
                Free();
        }

        private void Free()
        {
            NativeMemory.Free(_request);
            NativeMemory.Free(_cancel);
            NativeMemory.Free(_name);
            _handle.Free();
            Interlocked.Decrement(ref Pending);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static void OnBrowse(uint status, void* context, DNS_RECORDW* records)
        {
            var operation = (Operation)GCHandle.FromIntPtr((nint)context).Target!;
            try
            {
                if (status == 0 && records is not null)
                    operation._browser.OnBrowsed(records);
                else if (status is not 0 and not ErrorCancelled)
                    operation._browser.OnBrowseEnded(operation);
            }
            finally
            {
                if (records is not null)
                    PInvoke.DnsFree(records, DNS_FREE_TYPE.DnsFreeRecordList);

                if (status == ErrorCancelled)
                    operation.Release();
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static void OnResolve(uint status, void* context, DNS_SERVICE_INSTANCE* instance)
        {
            var operation = (Operation)GCHandle.FromIntPtr((nint)context).Target!;
            try
            {
                operation._browser.OnResolved(operation._query, status == 0 ? instance : null);
            }
            finally
            {
                if (instance is not null)
                    PInvoke.DnsServiceFreeInstance(instance);

                operation.Release();
            }
        }
    }
}
