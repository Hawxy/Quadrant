using System.Diagnostics;
using System.Security.Principal;
using Quadrant.Interop;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;

namespace Quadrant.Host.Service;

/// <summary>
/// Installs the service from the folder this exe runs in (the app's Host folder) into Program Files, where only
/// administrators can change what runs as SYSTEM, and removes it again. Both need an administrator, and log to
/// install.log in the service's log folder.
/// </summary>
internal static class Installer
{
    public const int NotElevated = 2;

    private const string FirewallRule = "Quadrant Host";
    private const string Description = "Shares this PC with your other PCs through Quadrant, including UAC prompts and the lock screen.";

    // Windows' default service permissions, plus start (RP) for interactive users, so the app can start a stopped service.
    private const string Permissions = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWRPLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";

    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Copies the service and agent to Program Files, registers the service to start with Windows, lets the agent
    /// through the firewall on private and domain networks, and starts it. <c>--allow-ctrl-alt-del</c> also lets
    /// services press Ctrl+Alt+Del, and <c>--allow-pairing</c> opens pairing once hosting runs, so a new install
    /// needs no second UAC prompt to pair. Run again to update an installed service; its settings and pairings stay.
    /// </summary>
    public static int Install(ReadOnlySpan<string> args)
    {
        var allowSecureAttention = args.Contains("--allow-ctrl-alt-del");
        var allowPairing = args.Contains("--allow-pairing");
        if (args.Length != (allowSecureAttention ? 1 : 0) + (allowPairing ? 1 : 0))
        {
            Console.Error.WriteLine("Usage: install [--allow-ctrl-alt-del] [--allow-pairing]");
            return 1;
        }

        return Run("Install", log =>
        {
            var target = HostService.InstallDirectory;
            log.WriteLine("Stopping the service if it runs.");
            WindowsService.Stop(HostService.ServiceName, ServiceTimeout);
            CopyHost(AppContext.BaseDirectory, target, log);

            log.WriteLine("Registering the service.");
            WindowsService.Install(HostService.ServiceName, HostService.DisplayName, Description, Path.Combine(target, HostService.ExecutableName), Permissions);

            log.WriteLine("Adding the firewall rule.");
            Netsh(log, "delete", "rule", $"name={FirewallRule}");
            Netsh(log, "add", "rule", $"name={FirewallRule}", "dir=in", "action=allow", "protocol=UDP", "profile=private,domain", $"program={Path.Combine(target, LocalHost.AgentExecutable)}");

            if (allowSecureAttention)
            {
                log.WriteLine("Letting services press Ctrl+Alt+Del.");
                SecureAttention.AllowServices();
            }

            log.WriteLine("Starting the service.");
            WindowsService.Start(HostService.ServiceName, ServiceTimeout);

            if (allowPairing)
            {
                log.WriteLine("Allowing pairing.");
                PairingCommand.Send();
            }
        });
    }

    /// <summary>
    /// Stops and removes the service, its firewall rule and its files in Program Files. Its settings, identity and
    /// pairings in ProgramData stay, so installing it again keeps the PCs paired with it.
    /// </summary>
    public static int Uninstall() => Run("Uninstall", log =>
    {
        log.WriteLine("Stopping the service.");
        WindowsService.Stop(HostService.ServiceName, ServiceTimeout);
        WindowsService.Delete(HostService.ServiceName);

        log.WriteLine("Removing the firewall rule.");
        Netsh(log, "delete", "rule", $"name={FirewallRule}");

        if (SamePath(AppContext.BaseDirectory, HostService.InstallDirectory))
        {
            log.WriteLine($"Leaving {HostService.InstallDirectory}, which this uninstall runs from.");
            return;
        }

        log.WriteLine($"Deleting {HostService.InstallDirectory}.");
        DeleteDirectory(HostService.InstallDirectory);
        var parent = Path.GetDirectoryName(HostService.InstallDirectory)!;
        if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            Directory.Delete(parent);
    });

    private static int Run(string action, Action<TextWriter> work)
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                Console.Error.WriteLine($"{action} needs an administrator: run it from an elevated prompt.");
                return NotElevated;
            }
        }

        // Before the service first runs, so it never reads a folder someone else made.
        try
        {
            foreach (var directory in (string[])[HostService.LogDirectory, HostService.DataDirectory, LocalHost.MachineDataDirectory])
                SecureDirectory.Prepare(directory);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        using var log = new StreamWriter(Path.Combine(HostService.LogDirectory, "install.log"), append: true) { AutoFlush = true };
        log.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {action} from {AppContext.BaseDirectory}");
        try
        {
            work(log);
            log.WriteLine($"{action} finished.");
            return 0;
        }
        catch (Exception e)
        {
            log.WriteLine(e);
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    /// <summary>Replaces <paramref name="target"/> with the files of <paramref name="source"/> that belong in the install.</summary>
    private static void CopyHost(string source, string target, TextWriter log)
    {
        if (SamePath(source, target))
        {
            log.WriteLine($"Running from {target}; nothing to copy.");
            return;
        }

        log.WriteLine($"Copying {source} to {target}.");
        DeleteDirectory(target);
        foreach (var file in HostService.InstalledFiles(source))
        {
            var destination = Path.Combine(target, file);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(source, file), destination);
        }
    }

    /// <summary>Retries for a few seconds, since a service that just stopped can hold its files a moment longer.</summary>
    private static void DeleteDirectory(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);

                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(250);
            }
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Runs <c>netsh advfirewall firewall</c> with <paramref name="args"/>; a delete that finds no rule is fine.</summary>
    private static void Netsh(TextWriter log, params string[] args)
    {
        var start = new ProcessStartInfo("netsh.exe", ["advfirewall", "firewall", .. args])
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var run = Process.RunAndCaptureText(start);
        var output = (run.StandardOutput + run.StandardError).Trim();
        log.WriteLine(output);
        if (run.ExitStatus.ExitCode != 0 && args[0] != "delete")
            throw new InvalidOperationException($"netsh failed: {output}");
    }
}
