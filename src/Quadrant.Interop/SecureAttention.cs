using Microsoft.Win32;
using Windows.Win32;

namespace Quadrant.Interop;

/// <summary>Ctrl+Alt+Del, which applications cannot inject as keys.</summary>
public static class SecureAttention
{
    // The "Disable or enable software Secure Attention Sequence" policy: SoftwareSASGeneration is 1 (services) or 3 (services and Ease of Access apps).
    private const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string PolicyValue = "SoftwareSASGeneration";
    private const int Services = 1;

    /// <summary>The policy lets services press Ctrl+Alt+Del.</summary>
    public static bool ServicesAllowed
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(PolicyKey);
            return key?.GetValue(PolicyValue) is int value && (value & Services) != 0;
        }
    }

    /// <summary>Sets the policy so services may press Ctrl+Alt+Del, keeping what it allows others. Needs an administrator.</summary>
    public static void AllowServices()
    {
        using var key = Registry.LocalMachine.CreateSubKey(PolicyKey);
        var current = key.GetValue(PolicyValue) is int value ? value : 0;
        key.SetValue(PolicyValue, current | Services, RegistryValueKind.DWord);
    }

    /// <summary>
    /// Asks Windows to act as if Ctrl+Alt+Del was pressed on the console. Works from a service, and only when
    /// <see cref="ServicesAllowed"/>; otherwise nothing happens.
    /// </summary>
    public static void SendFromService() => PInvoke.SendSAS(false);
}
