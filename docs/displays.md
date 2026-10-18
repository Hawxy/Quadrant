# Displays: EDID overrides and session screens

How the host gives a display a mode through an EDID override, how a client's monitors set those modes, and how a session makes its streamed monitors the host's whole desktop. All of it lives in `Quadrant.Display`. It is for dummy plugs (see [dummy-plugs.md](dummy-plugs.md)) and, later, the display emulator board ([dp-emulator.md](dp-emulator.md)).

**Status:** built and unit tested only. No override and no screen change has been made on real hardware yet; the [test steps](#test-steps) are for a test machine.

## Components

| Type | Role |
|---|---|
| `CvtTiming` | CVT-RB2 timings, as CRU's "CVT-RB2 standard": 80 pixels of horizontal blank, at least 460 µs of vertical blank, the spare lines in the vertical back porch, and the clock rounded to 10 kHz. |
| `Edid`, `EdidBuilder` | Reads an EDID's base block. Builds a one-block EDID 1.4 for 8-bit DisplayPort with the mode as its only detailed timing, range limits around it, 640x480 at 60 Hz as the fallback DisplayPort expects, and a name. |
| `DisplayTargets` | The monitors on every GPU, on or off, through DisplayConfig: connector, device instance, mode, position. Needs no administrator. |
| `RegistryEdidStore` | Each monitor's own EDID and its override, in the registry. |
| `DisplayDevices` | Restarts a monitor's device, or the GPU it hangs off, so Windows reads the override. |
| `DisplayChange` | The only way anything writes an override; it enforces the [safety rules](#safety). |
| `DisplayMatcher` | Chooses which managed host display mirrors each client monitor, and at what mode. |
| `TopologyLayout`, `DisplayTopology`, `DisplayTakeover` | Arranges the desktops, turns the others off, and puts the layout from before back. |

## How an override works

Windows keeps a monitor's EDID override under its hardware key: `HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\<PnP id>\<instance>\Device Parameters\EDID_OVERRIDE`.
- **One value per block**, named by its number ("0", "1", ...), each holding 128 bytes. The value `EDID` beside it holds the monitor's own EDID ([Microsoft](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/overriding-monitor-edids)).
- **When it applies:** the monitor driver reads it when it starts. So an override applies after the GPU restarts (as CRU's restart tool does), the monitor is replugged, or Windows restarts.
- **One per port:** the device instance belongs to a connector, so an override follows the port, not the plug.
- **The identity stays.** Quadrant's EDID keeps the monitor's own manufacturer, product code, serial number and date (bytes 8 to 17), since the device id comes from them. Only the timing, the name and the range limits change.
- **Quadrant's marker:** a `Quadrant` value beside the blocks, holding the mode, marks the override as Quadrant's. A display with the marker is **managed**: connecting PCs may change it. Values other tools keep there, such as CRU's, stay.

Which restart reloads the override is not yet known for each driver. `--restart adapter` (the default) does what CRU does, and `--restart monitor` restarts only the monitor's device; the test steps find out whether that is enough.

## Safety

An override survives reboots. On a real monitor, a mode its panel cannot show leaves it saying "out of range" while the GPU reports nothing wrong, and if that was the only screen there is nothing to undo it on. So `DisplayChange` holds every write to these rules:

1. **Only external monitors that are on.** Built-in panels (LVDS, embedded DisplayPort, internal), virtual displays and anything that is not a `DISPLAY\` device are refused, and so are monitors that are off.
2. **A screen to undo it on.** A display Quadrant does not manage yet changes only while another screen stays on.
3. **Every change is a trial.**
   - **Saved first:** before writing, the override in place (including another tool's) is saved beside it with a deadline.
   - **Checked:** the displays restart and must come back at the new mode within 15 s.
   - **Confirmed:** on a display Quadrant does not manage yet, a person must keep the change within 15 s, since the GPU running the mode says nothing about the panel. The app asks on a screen that is not changing (it moves its window off the one that is), and the command line asks on the console.
   - **Reverted otherwise:** anything else puts the saved override back and restarts again.
   - **The countdown belongs to the process that writes the override:** the elevated `display` command, or the service's. So an app that hangs still reverts.
   - **After a crash or power loss:** a trial past its deadline is put back before the next change, when the service starts (only if one is left), and when `display list` or `display recover` runs elevated.
4. **Only modes an EDID can carry:**
   - 640 to 7680 wide and 480 to 4320 high, at 24 to 500 Hz;
   - a CVT-RB2 pixel clock up to 655.35 MHz, the most a detailed timing holds, which also keeps every mode within a four-lane HBR2 link;
   - an EDID that reads back as written.
5. **Managed is an opt-in.** Keeping a first change sets the marker, and the dialog says it is for dummy plugs and emulators only. A connecting PC can change only managed displays, within rule 4, and never sends EDID bytes.

**Ways back that need no Quadrant:**
- move the monitor to another port, whose instance has no override;
- `Quadrant.Host.Service display clear --all`;
- CRU's reset-all tool;
- deleting the `EDID_OVERRIDE` key and restarting.

## Command line

The service exe, `Quadrant.Host.Service.exe` in the app's Host folder, takes a `display` command. Listing needs no administrator; the rest do.

```
display list
display show <display>
display set <display> <width>x<height>@<hz> [--name NAME] [--restart monitor|adapter|none]
display set <display> --edid FILE [--restart monitor|adapter|none]
display clear <display>|--all [--restart monitor|adapter|none]
display restart <display> [--adapter]
display recover
```

- **`<display>`** is the end of its name (DISPLAY3) or part of its instance id, as `display list` shows them.
- **`--edid`** writes an EDID made elsewhere, such as a CRU export. It must be one block, for the same monitor identity.
- **`--restart none`** writes without trying, and only on managed displays.

## In the app

**Share this PC > Screens > Displays** lists this PC's displays with their connector, mode and EDID.
- **Set mode...** asks for width, height, refresh rate and a name, and shows the CVT-RB2 totals and pixel clock as you type.
- **Restore** removes the override.

Both run in the service when it is installed. Otherwise they run the `display` command through a UAC prompt, and the app and the command meet through two named events: one for "the display runs the mode", one for "keep it".

## Matching a client's monitors

With **Settings > Match my monitors on the host** on (the default), a client sends its monitors (name, desktop size, refresh rate, position) in `MatchDisplays` before `StartStreams`, on its first connection only.
- **Pairing:** each client monitor keeps the host display it had last time (kept per client in the agent's `display-pairings.json`). The rest go largest first, to a display already at their mode if there is one.
- **Mode:** the client's own refresh rate if an EDID can carry it. Otherwise the highest of half its rate, 144, 120, 100 and 60 Hz that can. So 280 Hz becomes 120, and 143.91 Hz stays.
- **Applying:** all changes go in one trial with one GPU restart, and nothing restarts when the modes are already right.
- **Reply:** the host sends a fresh `MonitorList`, then `DisplaysMatched`. The client's monitor picker ticks the matched monitors and labels them.
- **Needs the service:** only the agent the service starts (SYSTEM) can write overrides. A user-mode agent answers with "Matching monitors needs the Quadrant service on the host" and streams what it has.

## Session screens

With **Share this PC > Turn off this PC's other screens while streaming** on (the default), a session makes the monitors it streams the host's whole desktop.
- **Takeover:** `SetDisplayConfig` turns the other desktops off without saving to Windows' layout database, and Windows moves their windows onto the streamed ones.
- **Arrangement:** the streamed monitor matching the client's primary becomes the host's primary, and matched monitors take the client's arrangement. Without matching, the monitors keep their own arrangement.
- **Restore:** the layout from before is saved to `takeover.json` in the agent's data folder until it is restored:
  - the client leaves (it sends an `ErrorMessage` when it disconnects);
  - the client drops and does not reconnect within a minute;
  - the agent stops;
  - the shell sees the agent it started die;
  - the next agent starts after a crash.
- **When the saved layout no longer fits** (after a reboot changed the adapter ids), Windows' remembered layout for the connected monitors is applied instead.
- **Win+P** brings the screens back by hand at any time.

`Quadrant.Host.Agent run --monitors DISPLAYn --take-over on --seconds 15` does the same without a client, for testing.

## Test steps

For the test machine, not this PC. Each change asks for an administrator.

1. **List the plug.** `display list` shows the plug as an external DisplayPort display with its own name and its instance id.
2. **Set a mode.** Run `display set DISPLAYn 1440x2560@143.91 --restart monitor` elevated.
   - Check Settings > System > Display > Advanced display for 1440x2560 at 143.91 Hz, with no rotation, then keep it at the prompt.
   - If the mode is not there, run it again with `--restart adapter`, then try a reboot. Note which one reloads the override.
3. **Reboot with the override in place** and the other monitors connected. (One CRU report says Windows can hang at boot in this setup.)
4. **Cross-check with CRU.** CRU should show the override on that monitor, with the same totals.
5. **Try the ultrawide mode.** Repeat with 3440x1440@120, so one plug proves both modes.
6. **Capture.** Run `Quadrant.Host.Agent list` and `run --monitors DISPLAYn --seconds 10`. Expect about 143.9 fps, then 120.
7. **Check the safety rules:**
   - With the plug unplugged, `display set` on the main monitor is refused.
   - With the plug in, set a mode and do not answer: it reverts after 15 s.
   - Kill the elevated process mid-trial, then run `display list` elevated: it puts the change back.
8. **Restore.** `display clear DISPLAYn` brings back the plug's own modes.
9. **Use the app.** In Share this PC > Displays, set a mode (keep it at the prompt), then restore it, through UAC with no service installed.
10. **Take over.** Run `run --monitors DISPLAYn --take-over on --seconds 15`.
    - The other screens turn off and windows land on the plug's desktop.
    - After 15 s they come back, with windows where they were (Windows 11's "Remember window locations based on monitor connection").
    - Kill the agent mid-run, and the next agent start restores them.
11. **Match a client.** With the service installed (only once its installation is agreed), connect from the client. The plugs take its modes and arrangement, and the picker labels them.

## Open items

- **Which restart reloads an override,** on NVIDIA's x64 and Arm drivers (test step 2).
- **No monitors can be added mid-session during a takeover:** the screens a session turned off are not offered, so it cannot add them.
- **Stream windows don't open on their matching client monitor** yet; the user still drags each one there.
- **Modes above 655.35 MHz** (such as 3440x1440 above about 122 Hz) need a DisplayID extension block, which the builder doesn't write.
