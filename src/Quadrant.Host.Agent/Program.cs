using System.Runtime;
using Quadrant.Capture;
using Quadrant.Gpu;

namespace Quadrant.Host.Agent;

/// <summary>
/// The host agent: runs in the interactive session and streams monitors, one capture, convert and encode pipeline
/// each. <c>serve</c> streams to a paired client over the network; <c>run</c> streams locally to IVF files or nowhere.
/// Both print per-stream statistics every second.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        var command = args.Length > 0 ? args[0] : "serve";
        switch (command)
        {
            case "list":
                return List();
            case "run":
                return RunCommand.Execute(args.AsSpan(1));
            case "serve":
                return ServeCommand.Execute(args.AsSpan(1));
            default:
                Console.Error.WriteLine($"Unknown command '{command}'. Commands: serve, run, list");
                return 1;
        }
    }

    private static int List()
    {
        var adapters = GpuAdapter.EnumerateHardware();
        try
        {
            for (var a = 0; a < adapters.Count; a++)
            {
                Console.WriteLine($"Adapter {a}: {adapters[a]}");
                foreach (var output in DisplayOutputs.Enumerate(adapters[a]))
                    Console.WriteLine($"  {a}:{output}");
            }

            return 0;
        }
        finally
        {
            foreach (var adapter in adapters)
                adapter.Dispose();
        }
    }
}
