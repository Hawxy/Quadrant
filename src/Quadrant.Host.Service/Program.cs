using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Quadrant.Host.Service;

/// <summary>
/// The host service: runs as SYSTEM and keeps one agent running in the interactive console session. Started from a
/// console instead, it runs the agent as a child process in the current session, for development.
/// </summary>
internal static class Program
{
    private static void Main(string[] args)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options => options.ServiceName = "QuadrantHost");
        builder.Services.AddHostedService<AgentSupervisor>();
        builder.Build().Run();
    }
}
