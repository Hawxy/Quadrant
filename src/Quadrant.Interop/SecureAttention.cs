using Windows.Win32;

namespace Quadrant.Interop;

/// <summary>Ctrl+Alt+Del, which applications cannot inject as keys.</summary>
public static class SecureAttention
{
    /// <summary>
    /// Asks Windows to act as if Ctrl+Alt+Del was pressed on the console. Works from a service, and only when the
    /// SoftwareSASGeneration policy allows services; otherwise nothing happens.
    /// </summary>
    public static void SendFromService() => PInvoke.SendSAS(false);
}
