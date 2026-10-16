using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Quadrant.Protocol;
using Windows.Win32;
using Windows.Win32.NetworkManagement.Dns;

namespace Quadrant.Transport.Discovery;

/// <summary>
/// Advertises the host on the local network as a DNS-SD service over multicast DNS, through the Windows mDNS
/// responder, so no extra port or firewall rule is needed. Windows answers only on networks whose firewall profile
/// allows mDNS (private networks by default).
/// </summary>
public sealed unsafe class HostAdvertiser : IDisposable
{
    private readonly Lock _lock = new();
    private Registration? _current;

    /// <summary>An asynchronous registration failed, with the Win32 error.</summary>
    public event Action<int>? Failed;

    /// <summary>Registers the host, replacing any earlier registration (to change whether pairing is open).</summary>
    /// <exception cref="Win32Exception">Windows refused the registration.</exception>
    public void Advertise(string hostName, string fingerprint, ushort port, bool pairingOpen)
    {
        lock (_lock)
        {
            _current?.Deregister();
            _current = new Registration(this, ServiceDiscovery.InstanceName(hostName, fingerprint), port, new Dictionary<string, string>
            {
                [ServiceDiscovery.VersionKey] = ControlMessage.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [ServiceDiscovery.NameKey] = hostName,
                [ServiceDiscovery.FingerprintKey] = fingerprint,
                [ServiceDiscovery.PairingKey] = pairingOpen ? "1" : "0",
            });
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _current?.Deregister();
            _current = null;
        }
    }

    /// <summary>One registration. Its native memory lives until Windows confirms the deregistration.</summary>
    private sealed class Registration
    {
        private readonly HostAdvertiser _owner;
        private readonly Lock _lock = new();
        private readonly DNS_SERVICE_REGISTER_REQUEST* _request;
        private GCHandle _handle;
        private State _state;
        private bool _withdraw;

        public Registration(HostAdvertiser owner, string instance, ushort port, Dictionary<string, string> properties)
        {
            _owner = owner;
            var service = PInvoke.DnsServiceConstructInstance(
                $"{instance}.{ServiceDiscovery.ServiceType}", $"{Environment.MachineName}.local", null, null, port, 0, 0, [.. properties.Keys], [.. properties.Values]);
            if (service is null)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            _handle = GCHandle.Alloc(this);
            _request = (DNS_SERVICE_REGISTER_REQUEST*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_REGISTER_REQUEST));
            _request->Version = (uint)DNS_QUERY_OPTIONS.DNS_QUERY_REQUEST_VERSION1;
            _request->pServiceInstance = service;
            _request->pRegisterCompletionCallback = &OnComplete;
            _request->pQueryContext = (void*)GCHandle.ToIntPtr(_handle);

            var result = PInvoke.DnsServiceRegister(_request, null);
            if (result != ServiceDiscovery.RequestPending)
            {
                Free();
                throw new Win32Exception((int)result);
            }
        }

        private enum State
        {
            Registering,
            Registered,
            Deregistering,
            Done,
        }

        public void Deregister()
        {
            lock (_lock)
            {
                if (_state == State.Registering)
                    _withdraw = true;
                else if (_state == State.Registered)
                    StartDeregister();
            }
        }

        private void Completed(uint status)
        {
            lock (_lock)
            {
                switch (_state)
                {
                    case State.Registering when status != 0:
                        Free();
                        _owner.Failed?.Invoke((int)status);
                        break;
                    case State.Registering when _withdraw:
                        StartDeregister();
                        break;
                    case State.Registering:
                        _state = State.Registered;
                        break;
                    case State.Deregistering:
                        Free();
                        break;
                }
            }
        }

        private void StartDeregister()
        {
            _state = State.Deregistering;
            if (PInvoke.DnsServiceDeRegister(_request, null) != ServiceDiscovery.RequestPending)
                Free();
        }

        private void Free()
        {
            _state = State.Done;
            PInvoke.DnsServiceFreeInstance(_request->pServiceInstance);
            NativeMemory.Free(_request);
            _handle.Free();
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static void OnComplete(uint status, void* context, DNS_SERVICE_INSTANCE* instance)
        {
            var registration = (Registration)GCHandle.FromIntPtr((nint)context).Target!;
            if (instance is not null && instance != registration._request->pServiceInstance)
                PInvoke.DnsServiceFreeInstance(instance);

            registration.Completed(status);
        }
    }
}
