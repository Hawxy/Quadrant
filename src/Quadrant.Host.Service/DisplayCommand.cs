using System.Globalization;
using System.Security.Principal;
using Quadrant.Display;

namespace Quadrant.Host.Service;

/// <summary>
/// <c>display</c>: lists the monitors and their EDIDs, and sets or clears EDID overrides through
/// <see cref="DisplayChange"/>, with all of its safety rules. Listing needs no administrator; changing does.
/// The app runs <c>set</c> and <c>clear</c> elevated with <c>--result</c>, and for <c>set</c> with
/// <c>--ready-event</c> and <c>--confirm-event</c>: this process signals the first once the displays run the new mode,
/// and keeps it only if the app signals the second in time. Run by hand, it asks on the console.
/// </summary>
internal static class DisplayCommand
{
    private const string Usage =
        """
        Usage:
          display list
          display show <display>
          display set <display> <width>x<height>@<hz> [--name NAME] [--restart monitor|adapter|none]
          display set <display> --edid FILE [--restart monitor|adapter|none]
          display clear <display>|--all [--restart monitor|adapter|none]
          display restart <display> [--adapter]
          display recover
        <display> is the end of its name (DISPLAY3) or part of its instance id, as display list shows them.
        """;

    public static int Execute(ReadOnlySpan<string> args)
    {
        try
        {
            return args switch
            {
                ["list"] => List(),
                ["show", var display] => Show(display),
                ["set", var display, .. var rest] => Set(display, rest),
                ["clear", "--all", .. var rest] => Clear(null, rest),
                ["clear", var display, .. var rest] => Clear(display, rest),
                ["restart", var display] => Restart(display, RestartScope.Monitor),
                ["restart", var display, "--adapter"] => Restart(display, RestartScope.Adapter),
                ["recover"] => Recover(),
                _ => Fail(Usage),
            };
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(e.Message);
            return DisplayCommandResult.Failed;
        }
    }

    private static int List()
    {
        var store = new RegistryEdidStore();
        if (Elevated())
        {
            foreach (var id in RecoverPending(store))
                Console.WriteLine($"Put back the EDID of {id}, whose change was never kept.");
        }

        foreach (var target in DisplayTargets.Enumerate())
        {
            var state = store.ReadOverride(target.InstanceId)?.Description ?? "its own EDID";
            Console.WriteLine($"{(target.Active ? target.DisplayName : "(off)"),-10} {target.MonitorName}, {target.Connector}, {target.ModeText}, {state}{(target.IsExternal ? "" : ", cannot be changed")}");
            Console.WriteLine($"           {target.InstanceId}");
        }

        return DisplayCommandResult.Succeeded;
    }

    private static int Show(string selection)
    {
        if (Find(selection) is not { } target)
            return DisplayCommandResult.Failed;

        var store = new RegistryEdidStore();
        Console.WriteLine($"{target.MonitorName} ({target.InstanceId})");
        Describe("Its own EDID", store.ReadOriginal(target.InstanceId));
        var current = store.ReadOverride(target.InstanceId);
        Describe(current?.Marker is { } marker ? $"Override set by Quadrant ({marker})" : "Override", current?.Blocks.GetValueOrDefault(0));
        if (store.ReadPending(target.InstanceId) is { } pending)
            Console.WriteLine($"A change is on trial until {pending.Deadline.ToLocalTime():HH:mm:ss}.");

        return DisplayCommandResult.Succeeded;
    }

    private static int Set(string selection, ReadOnlySpan<string> args)
    {
        DisplayMode? mode = null;
        string? name = null, edidFile = null, resultFile = null, readyEvent = null, confirmEvent = null;
        var restart = RestartScope.Adapter;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--name" when value is not null: name = value; i++; break;
                case "--edid" when value is not null: edidFile = value; i++; break;
                case "--result" when value is not null: resultFile = value; i++; break;
                case "--ready-event" when value is not null: readyEvent = value; i++; break;
                case "--confirm-event" when value is not null: confirmEvent = value; i++; break;
                case "--restart" when TryRestart(value, out restart): i++; break;
                default:
                    if (mode is null && DisplayMode.TryParse(args[i], out var parsed))
                    {
                        mode = parsed;
                        break;
                    }

                    return Fail(Usage);
            }
        }

        if ((mode is null) == (edidFile is null) || (readyEvent is null) != (confirmEvent is null))
            return Fail(Usage);

        if (!Elevated())
            return Report(resultFile, new DisplayChangeResult(DisplayChangeOutcome.Refused, "Changing a display's EDID needs an administrator: run it from an elevated prompt."), DisplayCommandResult.NotElevated);

        if (Find(selection) is not { } target)
            return Report(resultFile, new DisplayChangeResult(DisplayChangeOutcome.Refused, $"No display matches {selection}."));

        var change = new DisplayChange(new RegistryEdidStore(), new WindowsDisplays());
        var confirm = confirmEvent is not null ? AppConfirms(readyEvent!, confirmEvent) : Console.IsInputRedirected ? null : ConsoleConfirms();
        Console.WriteLine($"Changing {target.MonitorName}; its screen goes dark for a few seconds.");
        var result = edidFile is not null
            ? change.SetEdidAsync(target.InstanceId, File.ReadAllBytes(edidFile), restart, confirm).GetAwaiter().GetResult()
            : change.SetAsync(new DisplayRequest(target.InstanceId, mode!.Value, name), restart, confirm).GetAwaiter().GetResult();
        return Report(resultFile, result);
    }

    private static int Clear(string? selection, ReadOnlySpan<string> args)
    {
        var restart = RestartScope.Adapter;
        string? resultFile = null;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            if (args[i] == "--result" && value is not null)
                resultFile = value;
            else if (args[i] != "--restart" || !TryRestart(value, out restart))
                return Fail(Usage);

            i++;
        }

        if (!Elevated())
            return Report(resultFile, new DisplayChangeResult(DisplayChangeOutcome.Refused, "Clearing a display's EDID override needs an administrator: run it from an elevated prompt."), DisplayCommandResult.NotElevated);

        var store = new RegistryEdidStore();
        var change = new DisplayChange(store, new WindowsDisplays());
        if (selection is null)
        {
            var cleared = change.ClearAll(restart);
            return Report(resultFile, new DisplayChangeResult(DisplayChangeOutcome.Kept, cleared.Count == 0 ? "No display had an override." : $"Cleared {string.Join(", ", cleared)}."));
        }

        // A display that is unplugged can still have its override cleared, by instance id.
        var instanceId = Find(selection, quiet: true)?.InstanceId ?? store.Overridden().FirstOrDefault(id => id.Contains(selection, StringComparison.OrdinalIgnoreCase));
        return instanceId is null
            ? Report(resultFile, new DisplayChangeResult(DisplayChangeOutcome.Refused, $"No display matches {selection}."))
            : Report(resultFile, change.Clear(instanceId, restart));
    }

    private static int Restart(string selection, RestartScope scope)
    {
        if (!Elevated())
            return Fail("Restarting a display needs an administrator: run it from an elevated prompt.", DisplayCommandResult.NotElevated);

        if (Find(selection) is not { } target)
            return DisplayCommandResult.Failed;

        DisplayDevices.Restart([target.InstanceId], scope);
        Console.WriteLine($"Restarted {(scope == RestartScope.Adapter ? "the GPU of " : "")}{target.MonitorName}.");
        return DisplayCommandResult.Succeeded;
    }

    private static int Recover()
    {
        if (!Elevated())
            return Fail("Recovering display changes needs an administrator: run it from an elevated prompt.", DisplayCommandResult.NotElevated);

        var recovered = RecoverPending(new RegistryEdidStore());
        Console.WriteLine(recovered.Count == 0 ? "No display change was left on trial." : $"Put back the EDID of {string.Join(", ", recovered)}.");
        return DisplayCommandResult.Succeeded;
    }

    /// <summary>Puts back trials a crash left behind; changes do so themselves first.</summary>
    private static IReadOnlyList<string> RecoverPending(RegistryEdidStore store) => new DisplayChange(store, new WindowsDisplays()).RecoverPending(RestartScope.Adapter);

    /// <summary>Signals the app once the displays run the new mode, then waits for it to say keep.</summary>
    private static ConfirmChange AppConfirms(string readyEvent, string confirmEvent) => async token =>
    {
        using var ready = EventWaitHandle.OpenExisting(readyEvent);
        using var keep = EventWaitHandle.OpenExisting(confirmEvent);
        ready.Set();
        var kept = await Task.Run(() => WaitHandle.WaitAny([keep, token.WaitHandle]) == 0, CancellationToken.None);
        token.ThrowIfCancellationRequested();
        return kept;
    };

    private static ConfirmChange ConsoleConfirms() => async token =>
    {
        Console.Write($"Can you see the display at its new mode? Keep it? [y/N] (it goes back on its own in {DisplayChangeOptions.DefaultConfirmTimeout.TotalSeconds:0} s) ");
        var answer = await Task.Run(Console.ReadLine, CancellationToken.None).WaitAsync(token);
        return answer?.Trim().StartsWith('y') == true;
    };

    private static DisplayTarget? Find(string selection, bool quiet = false)
    {
        var matches = DisplayTargets.Enumerate().Where(t => t.Matches(selection)).ToList();
        if (matches.Count == 1)
            return matches[0];

        if (!quiet)
            Console.Error.WriteLine(matches.Count == 0 ? $"No display matches {selection}; display list shows them." : $"{selection} matches {matches.Count} displays; give more of the name.");

        return null;
    }

    private static void Describe(string label, byte[]? edid)
    {
        if (edid is null)
        {
            Console.WriteLine($"{label}: none");
            return;
        }

        try
        {
            var parsed = Edid.Parse(edid);
            Console.WriteLine($"{label}: {parsed.Identity.HardwareId} \"{parsed.Name}\", EDID {parsed.Version}.{parsed.Revision}, {parsed.Extensions} extension block(s)");
            foreach (var timing in parsed.Timings)
                Console.WriteLine($"  {timing}");

            if (parsed.RangeLimits is { } limits)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  Range {limits.MinVerticalHz}-{limits.MaxVerticalHz} Hz, {limits.MinHorizontalKHz}-{limits.MaxHorizontalKHz} kHz, up to {limits.MaxPixelClockMHz} MHz"));
        }
        catch (InvalidDataException e)
        {
            Console.WriteLine($"{label}: {edid.Length} bytes, unreadable ({e.Message})");
        }
    }

    private static bool TryRestart(string? value, out RestartScope scope)
    {
        (var known, scope) = value switch
        {
            "monitor" => (true, RestartScope.Monitor),
            "adapter" => (true, RestartScope.Adapter),
            "none" => (true, RestartScope.None),
            _ => (false, RestartScope.None),
        };
        return known;
    }

    private static int Report(string? resultFile, DisplayChangeResult result, int? exitCode = null)
    {
        (result.Succeeded ? Console.Out : Console.Error).WriteLine(result.Message);
        if (resultFile is not null)
            DisplayCommandResult.Write(resultFile, result);

        return exitCode ?? DisplayCommandResult.ExitCode(result);
    }

    private static int Fail(string message, int code = DisplayCommandResult.Failed)
    {
        Console.Error.WriteLine(message);
        return code;
    }

    private static bool Elevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
