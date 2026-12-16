# Client: shell, stream windows and input

Phase 3 of the plan. The client shows each streamed host monitor in its own window, decoded on the GPU, and sends the keyboard and mouse back. A floating button in each window opens a menu to switch or add monitors, and a metrics bar shows where the latency goes. `Quadrant` (the WinUI 3 shell) and `tools/Quadrant.StreamClient --view` both run on `Quadrant.Client.Core`.

## Components

| Project | Role |
|---|---|
| `Quadrant.Codec` | `MfAv1Decoder`: the AV1 Video Extension's Media Foundation decoder on a D3D11 device, low-latency mode, NV12 textures from its own pool. |
| `Quadrant.Client.Core` | `RemoteSession` (connect, pair, list monitors, stream, change streams), `StreamView` (a window plus a render thread, kept when its stream is replaced), `VideoPresenter` (D3D11 video processor and flip-model swap chain, with a Direct2D overlay), `StreamOverlay` (button, menu, metrics bar, notices), `KeyboardRouter`, `CursorCache`. |
| `Quadrant.Input` | Host: `InputInjector` (SendInput) and `CursorWatcher`. Client: `KeyboardHook` (low-level keyboard hook). |
| `Quadrant.Transport` | `InputSender`: the client's input datagrams. |
| `Quadrant.Protocol` | `InputPacket` and `InputEvent`; the `CursorShape` and `CursorState` control messages. |
| `Quadrant.Client` | The WinUI 3 shell: hosts on the local network and paired hosts, PIN pairing, the monitor picker, settings, session statistics, and sharing this PC (`LocalAgent` for its own agent, `ServiceHost` for the Quadrant service). |

## Decode and present

Each stream has a window thread and a render thread. The media receive thread copies each complete frame into a pool of 16 buffers and wakes the render thread. The render thread decodes every queued frame, then converts and presents only the newest.

- **Decode.** `MfAv1Decoder` feeds temporal units to the decoder's transform through vtable calls, so steady-state decoding allocates nothing. With `MF_LOW_LATENCY` set, each temporal unit comes out as a picture straight away. The picture is a subresource of the decoder's texture array and stays valid until the next decode.
- **Present.** `VideoPresenter` runs the D3D11 video processor:
  - It converts limited-range BT.709 YCbCr to RGB and scales the picture into the swap chain's back buffer, letterboxed with black bars.
  - Driver processing such as noise reduction is turned off.
  - The swap chain is flip-discard with two buffers and a maximum frame latency of 1. It presents with sync interval 0, plus `ALLOW_TEARING` where the system supports it, so a full-screen window flips without the compositor.
- **Why D3D11 and not D3D12.** The decoder writes D3D11 textures. Presenting with D3D12 would add a shared texture and a fence between the two APIs, without lowering latency, since a D3D11 flip-model swap chain gets the same independent flip.
  - D3D12 decode (`ID3D12VideoDecoder`) would remove the Media Foundation layer and the Store extension, at the cost of parsing every AV1 header and managing references ourselves. It stays deferred until measurements show the decoder costing more than its GPU work.
- **One device per stream.** Each stream has its own D3D11 device, so streams never contend for a device context.
- **A replaced stream.** When the host replaces a window's stream (the user switched monitor, or the host's mode changed), the window and its render thread stay. The render thread makes a decoder for the new size and shows black until the first picture. Frames still queued from the old stream are dropped, since each frame carries the id of the stream it came from.
- **Falling behind.** If the render thread falls so far behind that the pool runs out, the view drops frames until the next key frame, which it asks the host for. A decode error flushes the decoder and also asks for a key frame.
- **A lost device.** When the D3D11 device is lost (a driver reset, update or crash), the render thread enumerates the adapters again. It makes a new presenter and decoder every half second until that works (for up to half a minute), then drops frames until the key frame it asks for.

## Input

- **Keyboard.** One low-level hook per process sees keys before Windows acts on them. While a stream window is in the foreground, every key goes to the host, including Alt+Tab, the Windows key and Alt+F4. Ctrl+Alt+Del and Win+L stay local, since no hook can catch them.
  - Keys travel as set-1 scan codes plus an extended flag, and the host injects them by scan code, so the host's keyboard layout applies.
  - Auto-repeat is forwarded as repeated key downs.
  - Injected keys are ignored, so a host on the same machine never loops.
  - Local shortcuts: Ctrl+Alt+Shift+F toggles full screen, +M toggles mouse capture, +Q disconnects. Ctrl+Alt+End sends Ctrl+Alt+Del to the host, as in Remote Desktop, since the real one never leaves this PC.
- **Mouse.** Normally the window sends absolute positions in the stream's pixels. The host maps those to its virtual desktop through the monitor's position, as normalized SendInput coordinates. Buttons and the wheel come from window messages, and a held button keeps sending outside the window.
  - **Captured mode:** while the window is active and the host hides its cursor (a game owns the mouse), the window clips and hides the local cursor and sends raw relative motion, buttons and wheel from Raw Input. Ctrl+Alt+Shift+M inverts the rule.
  - Keys and buttons stay held when capture changes. Capture waits while a click on the overlay is held.
- **Delivery.** `InputSender` numbers events and puts the newest 16 in every datagram, so losing one datagram loses nothing. Each datagram also carries the full key and button state after its newest event.
  - The host skips events it already applied. It then presses or releases whatever disagrees with that state, so a longer loss cannot leave a key stuck.
  - The latest datagram is repeated 10 ms after a change, then every 50 ms while anything is held and every 500 ms otherwise.
  - Mouse moves arriving within a millisecond of the last datagram are merged.
  - When a window loses focus, or the session ends, everything held is released.
- **Cursor.** The host polls `GetCursorInfo` every 16 ms. It sends each new cursor's image once, in ICONINFO form (an AND mask plus colour, or AND and XOR masks for monochrome cursors, which can invert the screen), then a `CursorState` whenever the cursor or its visibility changes. The client builds real cursors with `CreateIconIndirect` and shows the host's cursor over the stream. Pixels that invert the screen do not show over the stream's flip-model swap chain, and the I-beam is made only of them, so the client gives every cursor without alpha (monochrome, or colour drawn through its AND mask) an alpha channel: inverting pixels become black with a white outline. Each window makes the cursor at the picture's scale (`CursorCache`), so it covers as much of the picture as it does of the host's screen: a 200% host's 64-pixel cursor in a picture shown at half size is 32 pixels. Pixels are averaged over the area each new pixel covers. Within a pixel of the host's size, the host's own image is used.

`Quadrant.Host.Agent serve --input log` prints the input instead of injecting it, for testing a client against the host's own desktop.

## Clipboard

Text and images copied on the host can be pasted on this PC at once. What this PC copied goes to the host when a stream window becomes active, so switching to the host and pasting works, while copies made locally stay here until then. `SharedClipboard` (in `Quadrant.Input`) watches the clipboard from a message-only window and reads and writes it on that window's thread. The formats, limits and protocol are in [transport.md](transport.md#clipboard). The "Share the clipboard" setting, on by default, applies from the next connection; a host started with `serve --clipboard off` does not share either way.

## Overlay

Each stream window draws a small overlay over the picture, in the style of Parsec's.

- **Button.** The button floats at the window's edge, top-left at first. It can be dragged to any edge, and it snaps to the nearest one. Every window of the client shares its position.
  - A click opens the menu. While the pointer is over the button or the menu is open, the mouse stays local (with the arrow cursor) and nothing reaches the host.
  - A click outside the menu closes it, and neither half of that click reaches the host.
- **Menu:**
  - Full screen.
  - Switch display ▸ and Add display ▸, listing the host's monitors. A monitor already shown in another window is greyed out.
  - Capture or release the mouse.
  - Send Ctrl+Alt+Del.
  - Metrics ▸ (off, compact, detailed).
  - Bitrate ▸ (a new ceiling for the whole session).
  - Hide button.
  - Close this display, enabled while another window is open.
  - Disconnect.
- **Keyboard.** Ctrl+Alt+Shift+O opens the menu from the keyboard (and shows a hidden button again). While it is open, the arrows, Enter, Space and Escape move through it, and no key reaches the host.
  - Keys and buttons held when the menu opens are released on the host.
  - The mouse is never captured while the menu is open, so the menu can be clicked even in a game.
- **Metrics bar.** Along the top, refreshed once a second.
  - **Compact:** size, frame rate, bitrate and total latency.
  - **Detailed** shows where the time goes:
    - Encode: on the host, from its desktop present to the encoded frame, taken from the times in each frame's `FrameInfo`.
    - Network: from the encoded frame to the complete frame here, on the synced clock.
    - Decode and Display: queueing plus present.
    - Total, with p99.
    - The bitrate received, loss before FEC, frames repaired, frames dropped and the round trip.
  - The bar wraps its fields to fit a narrow window and moves below the button when the two would overlap.
- **Notices** appear for a few seconds under the bar: "Switching to ...", the new monitor's name, a new bitrate ceiling, or a host's `Notice` (a monitor that could not be opened).
- **Drawing.** The overlay is drawn with Direct2D into the same back buffer, after the video processor, so a window keeps one swap chain. A full-screen window therefore keeps its independent flip with the overlay showing. A separate overlay window would make the compositor blend the two, a frame of latency.
  - When nothing on the overlay is visible, nothing is drawn.
  - When the overlay changes while the host sends no frames, the last picture is presented again.

## Changing streams

- **Switch display** asks the host to replace the window's stream with another monitor. The host opens the new monitor first, so one that fails leaves the old stream running, with a notice.
- **Add display** opens another monitor in a new window.
- **Closing a window** (the title bar, or Close this display) ends just that stream; closing the last window ends the session.
  - The window asks its view to stop rendering, and only then is the window destroyed (finding 4).
- **A mode change on the host** reaches the client as a replaced stream too, so the window stays where it was. So does a monitor that comes back as another output, and a GPU device loss on the host.
- **The host's monitors change.** The host sends a new list, and the Switch display and Add display menus show it.
- **The connection drops.** Each window keeps its last picture with a notice while the session reconnects (see [transport.md](transport.md#reconnecting)), and shows its monitor again once it is back. The shell's session card says it is reconnecting.

## Finding hosts

The Connect page shows a card for each host this client has paired with, most recent first, then one for each other host advertising on the local network (see [transport.md](transport.md#local-network-discovery)), live.

- A paired host found on the network is marked as on this network. Connecting to it uses the address it was just found at, so a new DHCP lease does not matter.
- An unpaired host shows whether its pairing window is open, or that it runs another protocol version.
- `Quadrant.StreamClient discover` prints the same list.

## Shell

`Quadrant.exe` is an unpackaged WinUI 3 app on the Windows App SDK 2.5 runtime: a `NavigationView` with Connect, Share this PC and Settings pages, under a `TitleBar` drawn into the window. Share this PC and Settings are built from the Windows Community Toolkit's `SettingsCard` and `SettingsExpander` (`CommunityToolkit.WinUI.Controls.SettingsControls` 8.3 preview 2, the first release that depends on the split `Microsoft.WindowsAppSDK.WinUI` package rather than the 1.x metapackage).

- **Connect.** Enter a name or address, or use a host's card (double-click, or Connect or Pair). The card's menu copies the address or forgets the host. While a session runs, a card at the top shows each stream's frame rate, latency and decode time, and a Disconnect button.
- **Pairing.** A host that has not paired with this client shows a PIN only once the client connects. The shell then asks for it while the connection waits; Cancel ends the attempt on the host too.
- **Share this PC.** "Let other PCs connect to this one" starts or stops the host agent on this PC. The page's menu entry has a dot while it runs.
  - The agent runs in its own process from the `Host` folder next to `Quadrant.exe` (the build copies it there; `AgentPath` in the settings overrides it). The agent the shell starts lives only as long as the shell. Closing the shell signals the agent's stop event and waits up to 5 s (`SafeProcessHandle.WaitForExitOrKillOnTimeout`). If the shell's process ends any other way, Windows ends the agent too, since it is started with `ProcessStartInfo.KillOnParentExit` (a job object). The switch is remembered, so the shell starts the agent again when it opens. An agent started by hand keeps running when the shell closes.
  - While it runs, the page shows whether pairing is on ("Allow pairing" turns it on until the next PC pairs, for at most 5 minutes or 3 failed attempts), then the host's name, the connected client, its UDP ports, and every address of this PC, local network first, each with a copy button. The port shows only when it is not 47600.
  - While another PC pairs, a banner over every page shows that PC's name and the PIN to enter there, and the taskbar button flashes until the window comes forward. The banner goes once the attempt ends.
  - The shell reads the agent's status file and signals its stop and pair events (see [host.md](host.md#steering-the-agent-from-the-app)). An agent that exits on its own shows its last log line; the log is `%LocalAppData%\Quadrant\Host\agent.log`.
  - An agent the shell cannot see into (one with another data folder) shows as running elsewhere, and the switch is disabled.
  - This PC's own host is left out of the Connect page.
- **The Quadrant service.** An agent the shell starts runs as the user, so Windows keeps it from UAC prompts, the lock screen, Windows Security dialogs and elevated windows. "Install the Quadrant service" installs the service (see [host.md](host.md#installing-and-steering-the-service)) after a UAC prompt, with an option to allow Ctrl+Alt+Del. From then on the service shares this PC, also while the shell is closed:
  - The switch turns the service's hosting on and off, starting the service if it was stopped. Allow pairing, the PIN banner and the connection details come from the service's agent. Allow pairing asks for an administrator first, and installing the service opens pairing within the install's own prompt. The shell never starts its own agent while the service is installed; installing it stops that agent and carries the switch over.
  - The service's agent is a new host to other PCs (its key is in the machine's store), so each pairs with it once.
  - When the app's `Host` folder has another build than the one installed (an app update or a rebuild), "Update the service" installs it again, after a UAC prompt. An app restarting from an update the user chose does this straight away. "Remove" uninstalls it and goes back to the shell's own agent.
  - An agent failure since the shell opened shows its last line; the logs are in `%ProgramData%\Quadrant\Logs`, which only administrators can read.
  - The shell asks Windows for the service's state and its pipe for the rest, off the window's thread once a second. Only the user at the console gets answers; in another session (Remote Desktop, a switched-away user) the page says so and the switch is disabled.
- **Monitors.** The picker lists the host's monitors. Each chosen monitor opens in its own window.
- **Settings.** The bitrate ceiling, the least FEC, monitor matching, clipboard sharing and the client's name are saved as they change. They live in `%LocalAppData%\Quadrant\Client\settings.json`, beside `identity.txt` and `hosts.txt`. The client's certificate is in the user's certificate store, its key in the TPM.
- **Forget** removes a host and its pairing, after asking.
- **Updates.** A copy installed from a release checks GitHub for a newer one when it opens and every 4 hours, offers it in a bar over every page, and restarts into it, updating the service too (see [packaging.md](packaging.md)). Settings shows the version under About.

## Running

The stream tool asks for the PIN on the console when a host needs pairing; `--seconds` counts from the connection.

```
Quadrant.Host.Agent serve [--input on|off|log] [--clipboard on|off]
Quadrant.exe
Quadrant.StreamClient connect <host[:port]> --view [--monitors all|ids] [--seconds N] [--drop 0.03]
Quadrant.StreamClient discover [--seconds N]
```

## Measurements

Loopback on one machine (RTX 5070 Ti), with the host agent and the client tool both NativeAOT. `DISPLAY3` is 3440x1440 at 280 Hz and `DISPLAY2` 1440x2560 at 144 Hz. "Shown" is when the client's present call returns. It is not glass-to-glass: the display's scan-out is not included.

| | Result |
|---|---|
| Decoder | Each temporal unit yields a picture at once; the decode call takes 0.13 to 0.15 ms of CPU at p50. Luma within 4 levels of the encoder's input on a 720p test pattern. No allocations in steady state (unit test). |
| Received to shown | p50 0.32 to 0.40 ms: queueing, decode, conversion, scaling and present. |
| Host present to client present | `DISPLAY2` alone: p50 3.1 ms, p99 3.2 to 3.6 ms. Both monitors in two windows with 3% datagram loss: p50 3.9 ms, p99 6.3 ms on `DISPLAY3`. |
| Loss | 3% random loss with windows open: 467 frames repaired by FEC, 2 lost and recovered by reference selection, no extra key frames. |
| Input | Mouse messages posted to a stream window reached the host as absolute moves at the exact pixel (the window's centre landed on the centre of `DISPLAY2` in virtual-desktop coordinates), a left click and a wheel notch. |
| Allocations | Host output threads still allocate 0 B/s with input and cursor forwarding running. |
| NativeAOT | The agent and the client tool publish without warnings; decode, present, input and cursors work in both. |
| Overlay | Driven through the window's own messages, JIT and NativeAOT: the menu opens from the button and from the keyboard, submenus open on hover and on Right, the button snaps to the edge it is dropped on, and the metrics bar shows. Unit tests cover keyboard navigation, the click that closes the menu and dragging. |
| Changing streams | Switch display, Add display and Close this display each took effect on the host at once. A window closed beside a full-screen window leaves the other running at full rate (180 to 290 fps). After a switch the view drops 2 to 3 frames while its new decoder starts, and asks for a key frame. |

## Findings

1. **The Windows App SDK 2.x package brings in AI and ML components**, including ONNX Runtime. The shell references only the WinUI and runtime component packages. `Microsoft.WindowsAppSDK.InteractiveExperiences` is referenced directly at WinUI's version, since a version WinUI asks for that nuget.org lacks fails the restore (NU1603, an error with warnings as errors).
2. **CsWin32 cannot generate `SetWindowLongPtr` for an AnyCPU build**, since it is a macro over a 64-bit export. `NativeWindow` declares it directly; Quadrant is 64-bit only.
3. **View statistics went stale while a monitor was idle**, because they were published only when a frame arrived. The render thread now publishes every second regardless.
4. **Destroying a window before its swap chain froze the remaining full-screen window for 5 seconds.** The window used to destroy itself on close while its render thread was still presenting into it. Closing now stops the render thread, which releases the swap chain, before the window is destroyed.
5. **Windows sends `WM_MOUSEMOVE` at the same position when a window changes under a still pointer**, which moved the menu's highlight away from where the keyboard had put it. Only real movement moves the highlight.
6. **Releasing the decoder's picture at the start of each decode call left nothing to redraw** when the call produced no picture, and redrawing the overlay crashed. The decoder now keeps its newest picture until a newer one, a flush or disposal replaces it, and the view redraws from it.
7. **Schannel cannot use a TPM key for the server side of TLS** (transport finding 9), so only the client's key is in the TPM.
8. **A press and its release can go to different places.** A click outside the open menu closes it, so the release finds the menu gone. The window now sends each release wherever its press went. The input sender and the host also drop the release of a key or button the host never saw pressed.
9. **Combinations such as Shift+Enter lost their modifier.** Windows hides the host's cursor as the user types, which turns mouse capture on, and a change of capture released everything held. With Shift released on the host, Enter arrived alone. Capture changes now leave keys and buttons held.

## Open items

- Measure glass to glass: the host draws a timestamp pattern and the client reads it back after present, per the plan's verification section.
- Check the keyboard by hand, and run everything between two machines. The hook ignores injected keys, so keys can only be tested with a real keyboard.
- Click through the shell's pairing and monitor dialogs by hand; tests cover the `RemoteSession` code they call.
- Cursors larger than about 126x126 are not forwarded (the client shows its default cursor); animated cursors show their first frame.
- SendInput applies the host's pointer acceleration to relative motion, so desktop apps see accelerated motion in captured mode; games reading Raw Input are unaffected.
- Inject input on its own thread if SendInput ever stalls the host's media receive thread.
- Recovery from a lost D3D11 device has not run: D3D11 has no call that removes a device on purpose, so it needs a real driver reset (`dxcap -forcetdr`, elevated).
- NativeAOT for the WinUI shell has not been tried.
- Click through installing, updating and removing the service from the shell, with the switch on and off.
- Click through the overlay with a real mouse and keyboard, including dragging the button in a full-screen window, and the shell's discovery list.
- Keep showing the last picture while a replaced stream's decoder starts, instead of black, and avoid the frames dropped meanwhile.
- A submenu that fits on neither side of a narrow window overlaps its parent.
- Graphs of the metrics over time, as Parsec has.
- Copy files through the clipboard. Only text, HTML, rich text and images are shared.
- Check the clipboard between two machines by hand, including the SYSTEM agent: text and images both ways, a large screenshot, and pasting into an elevated window on the host.
