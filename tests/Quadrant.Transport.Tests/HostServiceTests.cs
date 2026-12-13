using System.Security.Principal;
using Quadrant.Interop;
using Quadrant.Transport.Control;
using Quadrant.Transport.Hosting;

namespace Quadrant.Transport.Tests;

/// <summary>The pipe through which the app at the console steers the Quadrant service.</summary>
public class HostServiceTests
{
    private static readonly uint ThisSession = SessionProcess.SessionOf(Environment.ProcessId)!.Value;

    [Test]
    public async Task Answers_the_console_session_with_the_status()
    {
        var handler = new Handler();
        var name = PipeName();
        await using var pipe = new HostServicePipe(handler, () => ThisSession, e => throw e, name);

        var status = await HostService.SendAsync(new ServiceRequest(ServiceCommand.Status), Environment.ProcessId, name, default);

        await Assert.That(status).IsEqualTo(handler.Status());
    }

    [Test]
    public async Task Turns_hosting_on()
    {
        var handler = new Handler();
        var name = PipeName();
        await using var pipe = new HostServicePipe(handler, () => ThisSession, e => throw e, name);

        var status = await HostService.SendAsync(new ServiceRequest(ServiceCommand.SetHosting, Hosting: true), Environment.ProcessId, name, default);

        await Assert.That(status.Hosting).IsTrue();
    }

    [Test]
    public async Task Opens_pairing_only_for_an_elevated_administrator()
    {
        var handler = new Handler();
        var name = PipeName();
        await using var pipe = new HostServicePipe(handler, () => ThisSession, e => throw e, name);
        using var self = WindowsIdentity.GetCurrent();
        var administrator = new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator);

        var request = () => HostService.SendAsync(new ServiceRequest(ServiceCommand.AllowPairing), Environment.ProcessId, name, default);
        if (administrator)
        {
            await request();
            await Assert.That(handler.PairingRequests).IsEqualTo(1);
        }
        else
        {
            var refused = await Assert.ThrowsAsync<HostServiceException>(request);
            await Assert.That(refused!.Message).Contains("administrator");
            await Assert.That(handler.PairingRequests).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Sets_preferences_and_relays_a_refused_display_change()
    {
        var handler = new Handler();
        var name = PipeName();
        await using var pipe = new HostServicePipe(handler, () => ThisSession, e => throw e, name);

        var status = await HostService.SendAsync(new ServiceRequest(ServiceCommand.SetPreferences, Preferences: new HostPreferences(TurnOffOtherScreens: false)), Environment.ProcessId, name, default);
        var refused = await Assert.ThrowsAsync<HostServiceException>(() =>
            HostService.SendAsync(new ServiceRequest(ServiceCommand.SetDisplay, Display: @"DISPLAY\ABC1234", Width: 3440, Height: 1440, RefreshMilliHertz: 120_000), Environment.ProcessId, name, default));

        await Assert.That(status.Preferences!.TurnOffOtherScreens).IsFalse();
        await Assert.That(refused!.Message).IsEqualTo("busy");
        await Assert.That(refused.Unreachable).IsFalse();
    }

    [Test]
    public async Task Refuses_a_process_outside_the_console_session()
    {
        var handler = new Handler();
        var name = PipeName();
        await using var pipe = new HostServicePipe(handler, () => ThisSession + 1, e => throw e, name);

        var refused = await Assert.ThrowsAsync<HostServiceException>(() =>
            HostService.SendAsync(new ServiceRequest(ServiceCommand.SetHosting, Hosting: true), Environment.ProcessId, name, default));

        await Assert.That(refused!.Message).Contains("person at this PC's screen");
        await Assert.That(handler.Status().Hosting).IsFalse();
    }

    [Test]
    public async Task Refuses_a_pipe_that_another_process_created()
    {
        var name = PipeName();
        await using var pipe = new HostServicePipe(new Handler(), () => ThisSession, e => throw e, name);

        var refused = await Assert.ThrowsAsync<HostServiceException>(() =>
            HostService.SendAsync(new ServiceRequest(ServiceCommand.Status), Environment.ProcessId + 4, name, default));

        await Assert.That(refused!.Message).Contains("posing");
    }

    [Test]
    public async Task Reports_a_service_that_is_not_there()
    {
        var refused = await Assert.ThrowsAsync<HostServiceException>(() =>
            HostService.SendAsync(new ServiceRequest(ServiceCommand.Status), Environment.ProcessId, PipeName(), default));

        await Assert.That(refused!.Message).Contains("did not answer");
    }

    [Test]
    public async Task Leaves_development_files_and_logs_out_of_the_install()
    {
        using var directory = new TemporaryDirectory();
        string[] files = ["Quadrant.Host.Agent.dll", Path.Combine("D3D12", "D3D12Core.dll"), "Quadrant.Host.Agent.runtimeconfig.dev.json", Path.Combine("logs", "agent.log")];
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory.Path, file))!);
            await File.WriteAllTextAsync(Path.Combine(directory.Path, file), "");
        }

        await Assert.That(string.Join("|", HostService.InstalledFiles(directory.Path).Order())).IsEqualTo($"{files[1]}|{files[0]}");
    }

    private static string PipeName() => $"Quadrant.Test.{Guid.NewGuid():N}";

    private sealed class Handler : IHostServiceHandler
    {
        private readonly HostStatus _agent = new(1234, "Host", "ABCD", 47600, 47601, true, new PairingAttempt("Laptop", "012345"), 2, null);
        private volatile bool _hosting;
        private int _pairingRequests;

        public int PairingRequests => Volatile.Read(ref _pairingRequests);

        private volatile HostPreferences _preferences = new();

        public ServiceStatus Status() => new(_hosting, _agent, "The host exited: test", new DateTimeOffset(2026, 10, 17, 12, 0, 0, TimeSpan.Zero), Preferences: _preferences);

        public void AllowPairing() => Interlocked.Increment(ref _pairingRequests);

        public void SetHosting(bool hosting) => _hosting = hosting;

        public void SetPreferences(HostPreferences preferences) => _preferences = preferences;

        public void SetDisplay(string instanceId, int width, int height, uint refreshMilliHertz, string? name) => throw new HostServiceException("busy", unreachable: false);

        public void ConfirmDisplay(int trialId)
        {
        }

        public void ClearDisplay(string instanceId) => throw new HostServiceException("busy", unreachable: false);
    }
}
