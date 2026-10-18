using Velopack;

namespace Quadrant.Client;

/// <summary>
/// Runs Velopack's hooks first, as it requires: an install, update or uninstall starts the app with a hook's argument
/// and ends it once the hook ran. Before an uninstall, the hook removes the Quadrant service. Then the XAML app starts.
/// </summary>
public static class Program
{
    [STAThread]
    private static void Main()
    {
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => ServiceHost.RemoveBeforeUninstall())
            .Run();

        XamlGeneratedProgram.XamlGeneratedMain();
    }
}
