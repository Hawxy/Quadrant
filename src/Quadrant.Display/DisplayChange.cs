namespace Quadrant.Display;

public enum DisplayChangeOutcome
{
    /// <summary>The new override is in place and the displays run it.</summary>
    Kept,

    /// <summary>The displays already had this override.</summary>
    Unchanged,

    /// <summary>It was tried and put back, because a display did not come back at the mode or no one confirmed it.</summary>
    Reverted,

    /// <summary>Nothing was written: a safety rule or the mode said no.</summary>
    Refused,
}

public sealed record DisplayChangeResult(DisplayChangeOutcome Outcome, string Message)
{
    public bool Succeeded => Outcome is DisplayChangeOutcome.Kept or DisplayChangeOutcome.Unchanged;
}

/// <summary>A mode for one monitor, with the name its EDID gives it (or the one it has).</summary>
public sealed record DisplayRequest(string InstanceId, DisplayMode Mode, string? Name = null);

public sealed record DisplayChangeOptions
{
    /// <summary>How long a restarted display may take to come back at its new mode.</summary>
    public TimeSpan VerifyTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a person has to keep a change on a display Quadrant does not manage yet.</summary>
    public TimeSpan ConfirmTimeout { get; init; } = DefaultConfirmTimeout;

    public static readonly TimeSpan DefaultConfirmTimeout = TimeSpan.FromSeconds(15);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>Asks a person, on a screen that is not changing, whether to keep the new mode; true keeps it.</summary>
public delegate Task<bool> ConfirmChange(CancellationToken cancellationToken);

/// <summary>
/// The only way Quadrant writes an EDID override, so every caller gets the same protection against a screen left
/// blank:
/// <list type="bullet">
/// <item>Only external monitors that are on, never built-in panels or virtual displays.</item>
/// <item>A monitor Quadrant does not manage yet changes only while another screen stays as it is, and only once a
/// person confirms it within <see cref="DisplayChangeOptions.ConfirmTimeout"/>; keeping it makes the monitor managed.</item>
/// <item>Every change is a trial: the override before it is saved with a deadline, the displays are restarted and
/// must come back at the new mode, and anything else puts the old override back. A trial cut short by a crash is put
/// back by <see cref="RecoverPending"/>.</item>
/// <item>Only modes <see cref="DisplayMode.Problem"/> accepts, and only EDIDs that read back as written.</item>
/// </list>
/// </summary>
public sealed class DisplayChange(IEdidStore store, IDisplayDriver driver, TimeProvider? time = null, DisplayChangeOptions? options = null)
{
    public const string DefaultName = "Quadrant";

    // Time beyond the trial itself for the restart, before a crashed trial counts as abandoned.
    private static readonly TimeSpan DeadlineMargin = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly DisplayChangeOptions _options = options ?? new DisplayChangeOptions();

    /// <summary>Whether Quadrant manages the monitor: its override carries Quadrant's marker, set when a person kept a change.</summary>
    public bool IsManaged(string instanceId) => store.ReadOverride(instanceId)?.IsManaged == true;

    /// <param name="confirm">Asks a person; null where no one can be asked, which limits the change to managed monitors.</param>
    public Task<DisplayChangeResult> SetAsync(DisplayRequest request, RestartScope restart, ConfirmChange? confirm, CancellationToken cancellationToken = default) =>
        SetAsync([request], restart, confirm, cancellationToken);

    /// <summary>Changes several monitors in one trial with one restart; if one fails, all go back.</summary>
    public async Task<DisplayChangeResult> SetAsync(IReadOnlyList<DisplayRequest> requests, RestartScope restart, ConfirmChange? confirm, CancellationToken cancellationToken = default)
    {
        RecoverPending(restart);
        var targets = driver.Targets(activeOnly: false);
        var planned = new List<Planned>(requests.Count);
        foreach (var request in requests)
        {
            if (request.Mode.Problem() is { } problem)
                return Refused(problem);

            var timing = request.Mode.Timing();
            var plan = Plan(targets, request.InstanceId, request.Mode, timing, (identity, current) => EdidBuilder.Build(identity, NameFor(request.Name, current), timing));
            if (plan.Refusal is { } refusal)
                return Refused(refusal);

            planned.Add(plan.Planned!);
        }

        return await TryAsync(targets, planned, restart, confirm, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes an EDID made elsewhere, such as an export from CRU; its first detailed timing is the mode it must come back at.</summary>
    public async Task<DisplayChangeResult> SetEdidAsync(string instanceId, byte[] edid, RestartScope restart, ConfirmChange? confirm, CancellationToken cancellationToken = default)
    {
        Edid parsed;
        try
        {
            parsed = Edid.Parse(edid);
        }
        catch (InvalidDataException e)
        {
            return Refused(e.Message);
        }

        if (edid.Length != Edid.BlockLength || parsed.Extensions != 0)
            return Refused("Only a single 128-byte EDID block without extensions can be written.");

        if (parsed.Preferred is not { } timing)
            return Refused("The EDID has no detailed timing to use as its mode.");

        var mode = new DisplayMode(timing.HorizontalActive, timing.VerticalActive, timing.RefreshMilliHertz);
        if (mode.Problem() is { } problem)
            return Refused(problem);

        RecoverPending(restart);
        var targets = driver.Targets(activeOnly: false);
        var plan = Plan(targets, instanceId, mode, timing, (identity, _) => parsed.Identity == identity ? edid : null);
        return plan.Refusal is { } refusal ? Refused(refusal) : await TryAsync(targets, [plan.Planned!], restart, confirm, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the override, so the monitor runs on its own EDID again. That needs no trial: it is what the monitor itself reports.</summary>
    public DisplayChangeResult Clear(string instanceId, RestartScope restart)
    {
        if (!DisplayTarget.IsMonitorInstance(instanceId))
            return Refused($"{instanceId} is not a monitor.");

        if (store.ReadOverride(instanceId) is null && store.ReadPending(instanceId) is null)
            return new DisplayChangeResult(DisplayChangeOutcome.Unchanged, "It has no override.");

        store.WriteOverride(instanceId, null);
        store.WritePending(instanceId, null);
        RestartPresent([instanceId], restart);
        return new DisplayChangeResult(DisplayChangeOutcome.Kept, "It runs on its own EDID again.");
    }

    /// <summary>Removes every override, Quadrant's and others'.</summary>
    public IReadOnlyList<string> ClearAll(RestartScope restart)
    {
        var cleared = store.Overridden();
        foreach (var instanceId in cleared)
        {
            store.WriteOverride(instanceId, null);
            store.WritePending(instanceId, null);
        }

        RestartPresent(cleared, restart);
        return cleared;
    }

    /// <summary>
    /// Puts back the override before any trial whose deadline passed without it being kept or reverted, as after a crash
    /// or power loss. Every change runs it first.
    /// </summary>
    public IReadOnlyList<string> RecoverPending(RestartScope restart)
    {
        var now = _time.GetUtcNow();
        var recovered = new List<string>();
        foreach (var instanceId in store.Overridden())
        {
            if (store.ReadPending(instanceId) is not { } pending || pending.Deadline > now)
                continue;

            store.WriteOverride(instanceId, pending.Previous);
            store.WritePending(instanceId, null);
            recovered.Add(instanceId);
        }

        RestartPresent(recovered, restart);
        return recovered;
    }

    /// <param name="build">Builds the block from the monitor's identity and its override now; null when the identity does not fit.</param>
    private (Planned? Planned, string? Refusal) Plan(
        IReadOnlyList<DisplayTarget> targets, string instanceId, DisplayMode mode, DetailedTiming timing, Func<EdidIdentity, EdidOverride?, byte[]?> build)
    {
        var target = targets.FirstOrDefault(t => string.Equals(t.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return (null, $"No monitor {instanceId} is connected.");

        if (!target.IsExternal)
            return (null, $"{target.MonitorName} is a {target.Connector.ToLowerInvariant()} display; Quadrant changes only monitors plugged into a socket.");

        if (!target.Active)
            return (null, $"{target.MonitorName} is off. Turn it on in Settings > System > Display first.");

        if (store.ReadPending(instanceId) is not null)
            return (null, $"A change of {target.MonitorName} is still on trial.");

        if (store.ReadOriginal(instanceId) is not { } original || Edid.TryParse(original)?.Identity is not { } identity)
            return (null, $"{target.MonitorName} reported no EDID of its own, so its identity cannot be kept.");

        var current = store.ReadOverride(instanceId);
        var block = build(identity, current);
        if (block is null)
            return (null, $"The EDID is for another monitor: {target.MonitorName} is {identity.HardwareId}.");

        var check = Edid.Parse(block);
        if (check.Identity != identity || check.Preferred != timing)
            return (null, "The EDID did not read back as it was written.");

        return (new Planned(target, mode, current, EdidOverride.Quadrant(block, mode.ToString())), null);
    }

    private async Task<DisplayChangeResult> TryAsync(IReadOnlyList<DisplayTarget> targets, List<Planned> planned, RestartScope restart, ConfirmChange? confirm, CancellationToken cancellationToken)
    {
        var changed = planned.Where(p => !p.Final.SameAs(p.Current)).ToList();
        if (changed.Count == 0)
            return new DisplayChangeResult(DisplayChangeOutcome.Unchanged, "The displays already run these modes.");

        var unmanaged = changed.Where(p => p.Current?.IsManaged != true).ToList();
        if (unmanaged.Count > 0)
        {
            var names = string.Join(", ", unmanaged.Select(p => p.Target.MonitorName));
            if (confirm is null)
                return Refused($"Quadrant does not manage {names} yet, so a person at this PC must set its mode first.");

            if (restart == RestartScope.None)
                return Refused($"Quadrant does not manage {names} yet, so the change must be tried now, with a restart.");

            var changing = changed.Select(p => p.Target.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!targets.Any(t => t.Active && !changing.Contains(t.InstanceId)))
                return Refused($"Changing {names} needs another screen that stays on, to see and undo the change on.");
        }

        if (restart == RestartScope.None)
        {
            foreach (var p in changed)
                store.WriteOverride(p.Target.InstanceId, p.Final);

            return new DisplayChangeResult(DisplayChangeOutcome.Kept, "Written; it applies when the displays are next replugged or Windows restarts.");
        }

        var deadline = _time.GetUtcNow() + _options.VerifyTimeout + _options.ConfirmTimeout + DeadlineMargin;
        foreach (var p in changed)
        {
            store.WritePending(p.Target.InstanceId, new PendingChange(p.Current, deadline));
            store.WriteOverride(p.Target.InstanceId, p.Final with { Marker = p.Current?.Marker });
        }

        try
        {
            driver.Restart([.. changed.Select(p => p.Target.InstanceId)], restart);
            if (await MissingAsync(changed, cancellationToken).ConfigureAwait(false) is { } missing)
                return Revert(changed, restart, $"{missing.Target.MonitorName} did not come back at {missing.Mode} within {_options.VerifyTimeout.TotalSeconds:0} s.");

            if (unmanaged.Count > 0 && !await ConfirmedAsync(confirm!, cancellationToken).ConfigureAwait(false))
                return Revert(changed, restart, "The change was not kept.");
        }
        catch (Exception e) when (e is InvalidOperationException or OperationCanceledException)
        {
            return Revert(changed, restart, e is OperationCanceledException ? "The change was cancelled." : e.Message);
        }

        foreach (var p in changed)
        {
            store.WriteOverride(p.Target.InstanceId, p.Final);
            store.WritePending(p.Target.InstanceId, null);
        }

        return new DisplayChangeResult(DisplayChangeOutcome.Kept, string.Join("; ", changed.Select(p => $"{p.Target.MonitorName} runs {p.Mode}")) + ".");
    }

    /// <summary>The first change whose display is not back at its mode in time, or null once all are.</summary>
    private async Task<Planned?> MissingAsync(List<Planned> changed, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            var active = driver.Targets(activeOnly: true);
            var missing = changed.FirstOrDefault(p => !active.Any(t =>
                string.Equals(t.InstanceId, p.Target.InstanceId, StringComparison.OrdinalIgnoreCase) && p.Mode.IsRunBy(t.Width, t.Height, t.RefreshMilliHertz)));
            if (missing is null || _time.GetElapsedTime(started) >= _options.VerifyTimeout)
                return missing;

            await Task.Delay(_options.PollInterval, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<bool> ConfirmedAsync(ConfirmChange confirm, CancellationToken cancellationToken) => AskAsync(confirm, _options.ConfirmTimeout, cancellationToken);

    /// <summary>Asks within <paramref name="timeout"/>; no answer in time is false.</summary>
    public static async Task<bool> AskAsync(ConfirmChange confirm, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        try
        {
            return await confirm(timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private DisplayChangeResult Revert(List<Planned> changed, RestartScope restart, string reason)
    {
        foreach (var p in changed)
        {
            store.WriteOverride(p.Target.InstanceId, p.Current);
            store.WritePending(p.Target.InstanceId, null);
        }

        try
        {
            driver.Restart([.. changed.Select(p => p.Target.InstanceId)], restart);
        }
        catch (InvalidOperationException e)
        {
            return new DisplayChangeResult(DisplayChangeOutcome.Reverted, $"{reason} The previous EDID is back, but the restart failed ({e.Message}); replug the displays or restart Windows.");
        }

        return new DisplayChangeResult(DisplayChangeOutcome.Reverted, $"{reason} The previous EDID is back.");
    }

    /// <summary>Restarts the monitors among these that are connected; the others pick up their EDID when plugged in.</summary>
    private void RestartPresent(IReadOnlyCollection<string> instanceIds, RestartScope restart)
    {
        if (instanceIds.Count == 0)
            return;

        var connected = driver.Targets(activeOnly: false).Select(t => t.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var present = instanceIds.Where(connected.Contains).ToList();
        if (present.Count > 0)
            driver.Restart(present, restart);
    }

    /// <summary>The name asked for, or the one Quadrant gave the monitor before, as an EDID can hold it.</summary>
    private static string NameFor(string? name, EdidOverride? current)
    {
        if (EdidBuilder.CleanName(name) is { } clean)
            return clean;

        return current is { IsManaged: true, Blocks: var blocks } && blocks.TryGetValue(0, out var block) && EdidBuilder.CleanName(Edid.TryParse(block)?.Name) is { } kept
            ? kept
            : DefaultName;
    }

    private static DisplayChangeResult Refused(string reason) => new(DisplayChangeOutcome.Refused, reason);

    /// <param name="Current">The override before the change.</param>
    /// <param name="Final">The override once kept, with Quadrant's marker.</param>
    private sealed record Planned(DisplayTarget Target, DisplayMode Mode, EdidOverride? Current, EdidOverride Final);
}
