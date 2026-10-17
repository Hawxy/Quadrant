using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Quadrant.Interop;

namespace Quadrant.Transport.Hosting;

/// <summary>What the Quadrant service tells the app at the console.</summary>
/// <param name="Hosting">Other PCs may connect: the service keeps its agent running.</param>
/// <param name="Agent">The running agent's status, once it has reported in.</param>
/// <param name="Failure">Why the agent last exited without being asked to.</param>
/// <param name="FailedAt">When it did.</param>
public sealed record ServiceStatus(bool Hosting, HostStatus? Agent, string? Failure, DateTimeOffset? FailedAt);

/// <summary>What the service does for the app at the console, called on the pipe's thread.</summary>
public interface IHostServiceHandler
{
    ServiceStatus Status();

    /// <summary>Opens pairing on the running agent, which then shows the PIN in its status.</summary>
    void AllowPairing();

    void SetHosting(bool hosting);
}

/// <summary>The service could not be reached, or refused the request.</summary>
/// <param name="unreachable">The service is not running or not answering, which may pass, rather than refusing.</param>
public sealed class HostServiceException(string message, bool unreachable, Exception? inner = null) : Exception(message, inner)
{
    public bool Unreachable { get; } = unreachable;
}

/// <summary>
/// The Quadrant service: a SYSTEM service that keeps an agent running in the console session, so other PCs can see
/// and answer UAC prompts and the lock screen. It installs to Program Files and keeps its state in ProgramData, both
/// writable only by administrators and SYSTEM. The app at the console steers it through <see cref="HostServicePipe"/>.
/// </summary>
public static class HostService
{
    public const string ServiceName = "QuadrantHost";

    public const string DisplayName = "Quadrant Host";

    public const string PipeName = "Quadrant.Host";

    public const string ExecutableName = "Quadrant.Host.Service.exe";

    /// <summary>Where the service and its agent are installed.</summary>
    public static string InstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Quadrant", "Host");

    /// <summary>The service's settings.</summary>
    public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Quadrant", "Service");

    /// <summary>The service's agent logs and the install log; only administrators can read them, since agents log PINs.</summary>
    public static string LogDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Quadrant", "Logs");

    /// <summary>
    /// The files of a Host folder that belong in the install, relative to it. Logs from a console run stay out, and
    /// so do the runtime configs an IDE writes for hot reload, which can point a SYSTEM process at the user's files.
    /// </summary>
    public static IEnumerable<string> InstalledFiles(string hostDirectory) =>
        Directory.EnumerateFiles(hostDirectory, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(hostDirectory, file))
            .Where(file => !file.StartsWith("logs" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                           !file.EndsWith(".runtimeconfig.dev.json", StringComparison.OrdinalIgnoreCase));

    public static Task<ServiceStatus> StatusAsync(int serviceProcessId) =>
        SendAsync(new ServiceRequest(ServiceCommand.Status), serviceProcessId, PipeName, default);

    public static Task<ServiceStatus> AllowPairingAsync(int serviceProcessId) =>
        SendAsync(new ServiceRequest(ServiceCommand.AllowPairing), serviceProcessId, PipeName, default);

    public static Task<ServiceStatus> SetHostingAsync(int serviceProcessId, bool hosting) =>
        SendAsync(new ServiceRequest(ServiceCommand.SetHosting, hosting), serviceProcessId, PipeName, default);

    /// <summary>
    /// Sends one request and returns the status after it. The pipe must belong to <paramref name="serviceProcessId"/>,
    /// so a program that created a pipe of the same name first cannot pose as the service.
    /// </summary>
    internal static async Task<ServiceStatus> SendAsync(ServiceRequest request, int serviceProcessId, string pipeName, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HostServicePipe.RequestTimeout);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            if (PipePeer.ServerProcessId(pipe.SafePipeHandle) != serviceProcessId)
                throw new HostServiceException("Another program is posing as the Quadrant service.", unreachable: false);

            await HostServicePipe.WriteAsync(pipe, request, HostServiceJson.Default.ServiceRequest, timeout.Token).ConfigureAwait(false);
            var reply = await HostServicePipe.ReadAsync(pipe, HostServiceJson.Default.ServiceReply, timeout.Token).ConfigureAwait(false);
            return reply?.Status ?? throw (reply?.Error is { } error
                ? new HostServiceException(error, unreachable: false)
                : new HostServiceException("The Quadrant service did not answer.", unreachable: true));
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HostServiceException("The Quadrant service did not answer.", unreachable: true, e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new HostServiceException($"Could not reach the Quadrant service: {e.Message}", unreachable: true, e);
        }
    }
}

/// <summary>
/// The service's end of its pipe: answers one request per connection, one connection at a time. Interactive users can
/// connect, but only a process in the console session gets an answer, since only the person at the screen should see
/// the PIN or let other PCs in.
/// </summary>
public sealed class HostServicePipe : IAsyncDisposable
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly byte[] NewLine = "\n"u8.ToArray();

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    /// <param name="consoleSession">The session whose processes may steer the service; null while there is none.</param>
    /// <param name="error">Told when the pipe cannot be created; it is tried again a second later.</param>
    public HostServicePipe(IHostServiceHandler handler, Func<uint?> consoleSession, Action<Exception> error, string pipeName = HostService.PipeName)
    {
        _loop = Task.Run(() => RunAsync(handler, consoleSession, error, pipeName, _stop.Token));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _stop.Dispose();
    }

    private static async Task RunAsync(IHostServiceHandler handler, Func<uint?> consoleSession, Action<Exception> error, string pipeName, CancellationToken token)
    {
        var security = Security();
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                error(e);
                await Task.Delay(RetryDelay, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }

            await using (pipe)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(RequestTimeout);
                    await ServeAsync(pipe, handler, consoleSession, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or JsonException)
                {
                    // A client that hung up, stalled or sent something else; the next one gets a new instance.
                }
            }
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, IHostServiceHandler handler, Func<uint?> consoleSession, CancellationToken token)
    {
        var request = await ReadAsync(pipe, HostServiceJson.Default.ServiceRequest, token).ConfigureAwait(false);
        ServiceReply reply;
        if (request is null)
        {
            reply = new ServiceReply(null, "The request was empty.");
        }
        else if (PipePeer.ClientSessionId(pipe.SafePipeHandle) is not { } session || session != consoleSession())
        {
            reply = new ServiceReply(null, "Only the person at this PC's screen can change how the Quadrant service shares it.");
        }
        else
        {
            switch (request.Command)
            {
                case ServiceCommand.AllowPairing:
                    handler.AllowPairing();
                    break;
                case ServiceCommand.SetHosting:
                    handler.SetHosting(request.Hosting);
                    break;
            }

            reply = new ServiceReply(handler.Status(), null);
        }

        await WriteAsync(pipe, reply, HostServiceJson.Default.ServiceReply, token).ConfigureAwait(false);
        pipe.WaitForPipeDrain();
    }

    /// <summary>Full control for this process's account (SYSTEM, as a service), and reading and writing for interactive users.</summary>
    private static PipeSecurity Security()
    {
        var security = new PipeSecurity();
        using (var self = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    /// <summary>Each message is one line of JSON.</summary>
    internal static async Task WriteAsync<T>(Stream pipe, T message, JsonTypeInfo<T> type, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, type);
        await pipe.WriteAsync(bytes, token).ConfigureAwait(false);
        await pipe.WriteAsync(NewLine, token).ConfigureAwait(false);
        await pipe.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<T?> ReadAsync<T>(Stream pipe, JsonTypeInfo<T> type, CancellationToken token)
    {
        using var reader = new StreamReader(pipe, leaveOpen: true);
        var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
        return line is null ? default : JsonSerializer.Deserialize(line, type);
    }
}

internal enum ServiceCommand
{
    Status,
    AllowPairing,
    SetHosting,
}

internal sealed record ServiceRequest(ServiceCommand Command, bool Hosting = false);

/// <summary>The status after the request, or why it was refused.</summary>
internal sealed record ServiceReply(ServiceStatus? Status, string? Error);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(ServiceRequest))]
[JsonSerializable(typeof(ServiceReply))]
internal sealed partial class HostServiceJson : JsonSerializerContext;
