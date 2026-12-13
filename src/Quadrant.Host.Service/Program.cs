using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Quadrant.Transport.Hosting;

namespace Quadrant.Host.Service;

/// <summary>
/// The host service: runs as SYSTEM and keeps one agent running in the interactive console session. Started from a
/// console instead, it runs the agent as a child process in the current session, for development. <c>install</c> and
/// <c>uninstall</c> (elevated) put it in Program Files and register it, or remove it. <c>allow-pairing</c> (elevated)
/// opens pairing. <c>display</c> lists the monitors and changes their EDID overrides.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        switch (args)
        {
            case ["install", .. var rest]:
                return Installer.Install(rest);
            case ["uninstall"]:
                return Installer.Uninstall();
            case ["allow-pairing"]:
                return PairingCommand.Execute();
            case ["display", .. var rest]:
                return DisplayCommand.Execute(rest);
        }

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options => options.ServiceName = HostService.ServiceName);
        builder.Services.AddSingleton<AgentSupervisor>();
        builder.Services.AddHostedService(services => services.GetRequiredService<AgentSupervisor>());
        builder.Build().Run();
        return 0;
    }
}
