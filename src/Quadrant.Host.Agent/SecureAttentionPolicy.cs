using Microsoft.Win32;

namespace Quadrant.Host.Agent;

/// <summary>
/// Windows lets a service press Ctrl+Alt+Del (SendSAS) only when the "Disable or enable software Secure Attention
/// Sequence" policy allows services: SoftwareSASGeneration is 1 (services) or 3 (services and Ease of Access apps).
/// </summary>
internal static class SecureAttentionPolicy
{
    private const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

    public static bool AllowsServices
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(Key);
            return key?.GetValue("SoftwareSASGeneration") is int value && (value & 1) != 0;
        }
    }
}
