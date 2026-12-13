using System.ComponentModel;
using System.Diagnostics;
using Quadrant.Interop;
using Quadrant.Transport.Hosting;

namespace Quadrant.Host.Service;

/// <summary>
/// <c>allow-pairing</c>: asks the running service to open pairing. The app runs it elevated, since the service lets
/// only administrators open pairing.
/// </summary>
internal static class PairingCommand
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);

    public static int Execute()
    {
        try
        {
            Send();
            return 0;
        }
        catch (Exception e) when (e is HostServiceException or Win32Exception)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    /// <summary>Waits while the service starts, since its pipe appears a moment after it does.</summary>
    /// <exception cref="Win32Exception">The service is not installed.</exception>
    public static void Send()
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                var info = WindowsService.Query(HostService.ServiceName);
                if (info.State != ServiceState.Running)
                    throw new HostServiceException("The Quadrant service is not running.", unreachable: true);

                HostService.AllowPairingAsync(info.ProcessId).GetAwaiter().GetResult();
                return;
            }
            catch (HostServiceException e) when (e.Unreachable && Stopwatch.GetElapsedTime(started) < StartTimeout)
            {
                Thread.Sleep(250);
            }
        }
    }
}
