# Host: stream pipeline, agent and service

Phases 1 and 5 of the plan: the pipeline, and keeping it running through secure desktops, mode changes and GPU resets. Until the virtual display driver phase, the host streams its existing monitors. A host without monitors of its own, or one on Arm where the driver cannot install, can use dummy plugs; see [dummy-plugs.md](dummy-plugs.md). Giving displays their modes through EDID overrides, matching a client's monitors, and turning the other screens off during a session are in [displays.md](displays.md).

## Components

| Project | Role |
|---|---|
| `Quadrant.Capture` | `DdaCapture`: Desktop Duplication into a ring of BGRA textures shared with D3D12, signalled by a shared fence. Skips presents in which nothing on the monitor changed. `DisplayOutputs` lists an adapter's monitors. |
| `Quadrant.Gpu` | `Nv12Converter`: BGRA to NV12 (limited-range BT.709) compute shader on its own queue, built with DXC at build time. |
| `Quadrant.Host` | `StreamPipeline`: one monitor's capture → convert → encode chain, with a capture thread and an output thread. `IStreamSink` receives each temporal unit with its timings; `StreamMetrics` summarizes them. |
| `Quadrant.Host.Agent` | Console process in the interactive session: one pipeline per selected monitor, a status line per stream each second. `serve` streams to a paired client and replays its keyboard and mouse (see [transport.md](transport.md) and [client.md](client.md)); `run` streams locally with optional IVF output. Rebuilds a stream when its monitor changes mode. |
| `Quadrant.Host.Service` | Windows service (SYSTEM) that keeps one agent running in the console session, restarting it with backoff and moving it when the console session changes. |

Inside a pipeline the GPU queues chain through fences (D3D11 copy → compute convert → video encode), so the CPU waits only for encoded output. The capture thread submits up to the pipeline depth (default 2) ahead of the output thread. It waits for a free slot before it acquires an image, so a full pipeline encodes the newest image rather than one that waited while later presents folded into DDA's next.

The agent puts itself in the high GPU scheduling class (`D3DKMTSetProcessSchedulingPriorityClass`), so its copy and conversion do not queue behind a game's frames. As SYSTEM or an elevated administrator it also enables `SeIncreaseBasePriorityPrivilege` and raises the capture device's GPU thread priority to 7. The realtime class is left alone: NVIDIA drivers can freeze encoding or crash with it under hardware-accelerated GPU scheduling. The encoder runs at its fastest speed setting (0) on NVIDIA and Intel; on the RTX 5070 Ti that encodes 3440x1440 at 280 fps in 2.2 ms at p50 instead of 2.8 ms, with luma PSNR within 0.1 dB. Neither thread allocates per frame, under JIT or NativeAOT.

## Running

```
Quadrant.Host.Agent list
Quadrant.Host.Agent serve
Quadrant.Host.Agent run --monitors all --mbps 30
Quadrant.Host.Agent run --monitors 0:0 --mbps 30 --seconds 10 --out streams
```

`--monitors` takes `all`, `<adapter>:<output>` pairs from `list`, or device names (`DISPLAY3`), comma separated. Each stream line shows frames per second, bitrate, capture-to-output p50/p99 (present to assembled temporal unit), encode latency, GPU convert time, key frames, presents folded into later images, and bytes allocated by the pipeline's threads in that second.

The service runs from a console for development: `Quadrant.Host.Service --Agent:Path=<agent exe>` starts the agent as a child process in the current session, and keeps it running. As a service it starts the agent in the console session with its own SYSTEM token, so the agent can later follow the input desktop onto the secure desktop. The shell installs it (see below), or from an elevated prompt in the app's `Host` folder:

```
Quadrant.Host.Service install [--allow-ctrl-alt-del]
Quadrant.Host.Service uninstall
```

`appsettings.json` sets the agent's arguments (`Agent:Arguments`, default `serve`), its path (`Agent:Path`, default next to the service) and its log folder (`Agent:LogDirectory`, default `%ProgramData%\Quadrant\Logs` as a service and `logs` next to it from a console). Each agent start writes its own log file there.

The service's agent runs as SYSTEM and keeps its data in `%ProgramData%\Quadrant\Host` and its certificate in the machine's store. An agent started by hand uses `%LocalAppData%\Quadrant\Host` and the user's store. The two are different hosts to a client, so each needs pairing once; see [transport.md](transport.md#where-identities-and-trust-live). `serve` also advertises the host on the local network unless given `--discovery off`.

The agent stops when the service signals its stop event, and stops itself if the service process disappears, so a crashed or killed service never leaves a capture running.

### Steering the agent from the app

The shell turns hosting on and off with the agent started by the user (see [client.md](client.md#shell)). `LocalHost` in the transport holds what both sides share:

- **Status file.** `serve` writes `status.json` to its data folder at start and whenever something changes: its process id, name, fingerprint, control and media ports, whether pairing is open, the client pairing now with its PIN, the number of paired clients and the connected client. It deletes the file when it stops.
- **Events.** Every agent opens two named events in its session, `Local\Quadrant.Host.Stop.<pid>` and `Local\Quadrant.Host.Pair.<pid>`. Signalling the first stops the agent as Ctrl+C would; the second opens pairing.
- **Addresses.** `serve` prints the addresses this PC can be reached at, with their adapter, local network first.

### Installing and steering the service

The service's agent keeps its status file in `%ProgramData%\Quadrant\Host` and its events in a SYSTEM namespace, neither of which the user's shell can open. So the service sits between them.

- **Install.** `install` runs elevated from the app's `Host` folder. It stops a running service, replaces `%ProgramFiles%\Quadrant\Host` with the folder's files, and registers `QuadrantHost`: LocalSystem, automatic start, restart 5 s after a failure (30 s from the third in a day). It allows interactive users to start it, adds an inbound UDP firewall rule for the installed agent on private and domain networks, and starts it. `--allow-ctrl-alt-del` also sets `SoftwareSASGeneration` to allow services. Running it again updates the files and keeps the service's settings and pairings. Each run appends to `install.log` in the log folder.
- **Where things live.** Everything that runs as SYSTEM comes from Program Files, which only administrators can change. The install leaves out logs and `*.runtimeconfig.dev.json`, which would have the SYSTEM process probe the user's NuGet cache. The service's setting (`%ProgramData%\Quadrant\Service\settings.json`), the agent's identity and pairings, and the logs are in folders only SYSTEM and administrators can read, since the logs carry PINs.
- **Uninstall.** Stops and deletes the service, its firewall rule and its Program Files folder. The ProgramData folders stay, so installing again keeps the PCs paired with it. The Ctrl+Alt+Del policy also stays, since other software may rely on it.
- **Hosting.** As a service, the supervisor runs the agent only while hosting is on. The setting starts off and survives restarts and updates.
- **The pipe.** The service serves `\\.\pipe\Quadrant.Host`: one JSON request and one reply per connection, for the status (hosting, the agent's `HostStatus`, the last unexpected exit and its log line), opening pairing, and turning hosting on or off.
  - Interactive users may connect, which leaves out network logons, but only a process in the console session gets an answer (`GetNamedPipeClientSessionId`). Only the person at the screen should see the PIN or let other PCs in.
  - The client checks that the pipe belongs to the service's process (`GetNamedPipeServerProcessId` against the process the service control manager reports), so a program that created the pipe first cannot pose as the service.
  - The service passes the agent a pair event (`--pair-event`), as it does for Ctrl+Alt+Del, and reads the agent's status file.

## Robustness

### Secure desktop and Ctrl+Alt+Del

UAC prompts and the lock screen show on the secure desktop (Winlogon), not the user's (Default). Desktop Duplication, SendInput and GetCursorInfo reach only the desktop that has input, and only from a thread on it. `InputDesktop` (in `Quadrant.Interop`) moves a thread there with `OpenInputDesktop` and `SetThreadDesktop`. It checks the desktop's name on every call and moves the thread only when the name changes. Three threads follow the input desktop:

- **Capture.** When the duplication is lost (as it is when the desktop switches), the capture thread follows the input desktop and opens it again. A stream that starts while the secure desktop has input opens its duplication later in the same way.
- **Input.** The media receive thread follows before every SendInput.
- **Cursor.** The cursor is polled on a thread of its own rather than the thread pool.

Only SYSTEM can open the secure desktop, which is why the service starts the agent with its own SYSTEM token. An agent started by hand (or by the shell) runs as the user. While the secure desktop has input, it cannot capture or inject: the picture freezes, and the client gets a notice that only the Quadrant service can show that screen. The stream resumes when the prompt closes.

A user's agent also cannot control windows that run at a higher integrity level on the user's own desktop: elevated apps, most Windows Security dialogs, and UAC prompts when the secure desktop is off. Windows (UIPI) drops the input it sends them without an error. The SYSTEM agent is not held back this way.

Ctrl+Alt+Del cannot be injected as keys. A client asks for it with `SecureAttention`, and the agent signals an event that the service created for it (`--sas-event`). The service calls `SendSAS`, which works only from a service, and only when the "Disable or enable software Secure Attention Sequence" policy allows services (`SoftwareSASGeneration` 1 or 3 under `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System`). The installer is to set it (Phase 7). The agent reads the policy and tells the client when it is off, or when no service started the agent.

### Mode and monitor changes

`DdaCapture` reopens a lost duplication, then compares the mode:

- **Same size and refresh rate** (HDR toggled, a full-screen game, a desktop switch): the stream goes on.
- **Another size or refresh rate:** the pipeline stops with `ModeChanged`.
- **No duplication for 3 s,** for a reason other than a secure desktop or a disconnected session: the pipeline stops with `OutputLost`, as after the monitor was unplugged.

Either way, the session looks the monitor up again by device name, since output indexes shift when monitors come and go. If it is there, a new stream replaces the old one in the same client window. If it is gone, the stream ends and the client's window closes.

Every 2 s the session lists the monitors. When they changed, running streams take the new desktop positions for mouse mapping, and the client gets the new list.

### GPU device loss

A driver reset, update or crash removes the D3D12 device, which every stream on the adapter shares. A pipeline that fails checks `GetDeviceRemovedReason` and the error code (`DeviceLoss`), and reports `DeviceLost`. The session then:

1. Ends every stream, telling the client each is being replaced.
2. Releases the devices and adapters, and enumerates the adapters again every half second (for up to 30 s) until each monitor is back and its device can be created.
3. Starts each stream again in its client window.

The new devices must not share anything with the old: D3D12 hands out one device per adapter while any reference to it lives, so every old stream is disposed before the catalog enumerates again. `serve --remove-device-after N` removes the devices N seconds into each session (`ID3D12Device5::RemoveDevice`), to test this.

### Sessions that end unexpectedly

When the service moves the agent to a new console session, the agent stops without telling its client the host is shutting down. The client then reconnects to the new agent, and a client that reconnects before the host noticed it was gone takes over its old session (see [transport.md](transport.md#reconnecting)). While a stream starts or the GPU recovers, the host still answers pings, so the client does not mistake it for gone.

## Measurements

RTX 5070 Ti, 3440x1440 at 280 Hz (`DISPLAY3`) plus 1440x2560 at 144 Hz (`DISPLAY2`), CBR 30 Mbps per stream, pipeline depth 2. The main monitor showed a full-screen page redrawing every refresh.

| | Result |
|---|---|
| One stream, JIT and AOT | 280 fps (every present), capture to output p50 3.4 ms, p99 4.0 ms, 0 bytes allocated per second after the first second |
| Two streams at once | The 280 Hz stream keeps 280 fps at p50 3.5 ms; the second stream's frames queue behind it on the encoder (finding 13), p50 5.1 ms |
| Service in console mode | Starts the agent, restarts it within about a second after it is killed, and the agent stops itself when the service exits |
| NativeAOT | Agent and service publish without warnings; the AOT agent streams with 0 bytes allocated per second |
| GPU device loss (`--remove-device-after 4`, two streams) | Both pipelines reported the loss; within a second both streams restarted on new devices in the same client windows, each with one key frame, and the 280 Hz stream returned to full rate |

## Findings

1. **DDA hands out an image for every desktop composition.** The 144 Hz monitor delivered 280 images a second while the 280 Hz monitor was active, so composition appears to run at the fastest monitor's rate. Images with no dirty or move rectangles are now skipped in `DdaCapture`. Images that do change, even slightly (an animated window), still arrive at the composition rate and cost encoder time that delays other streams.
2. **The agent needs per-monitor DPI awareness.** Without its manifest, DXGI reports desktop coordinates scaled by the DPI setting (2752x1152 for a 3440x1440 monitor at 125%).
3. **A console-mode service gets little time to stop when its window closes**, so cleanup in the supervisor cannot be relied on. Watching the supervisor process from the agent covers that and any crash.

## Open items

- Cap each stream at its client's refresh rate and flush the last pending change when updates stop, so slightly changing monitors do not take encoder time at the composition rate.
- Install the service and check the session move and the SYSTEM token path. With it, check by hand:
  - a UAC prompt and the lock screen, seen and answered from the client;
  - a Windows Security credential dialog and an elevated window (Task Manager), controlled from the client;
  - Ctrl+Alt+Del from the client, with the policy on and off;
  - a user switch, where the client should follow the agent into the new session;
  - a restart, then connecting before anyone signs in;
  - discovery from the SYSTEM agent, and the firewall rule on a private network;
  - update and uninstall, with pairings kept across them.
- Phase 7: the host installer calls the same `install` and `uninstall`, and the installed host is NativeAOT. A framework-dependent build, as the app's `Host` folder holds in development, needs the .NET runtime installed for all users.
- Check by hand on a real display: a resolution change, a refresh rate change, HDR on and off, and unplugging and plugging a monitor during a session.
- A real driver reset (`dxcap -forcetdr`, elevated) on both sides. On the host, removing the D3D12 device leaves the capture's D3D11 device alone, while a real reset loses both.
- A rotated monitor: Desktop Duplication hands out the image unrotated, and the stream does not rotate it yet.
- Media Foundation encode fallback for adapters without D3D12 AV1, fed from the D3D12 converter through a shared texture.
