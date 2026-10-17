# Host: stream pipeline, agent and service

Phase 1 of the plan. Until the virtual display driver phase, the host streams its existing monitors.

## Components

| Project | Role |
|---|---|
| `Quadrant.Capture` | `DdaCapture`: Desktop Duplication into a ring of BGRA textures shared with D3D12, signalled by a shared fence. Skips presents in which nothing on the monitor changed. `DisplayOutputs` lists an adapter's monitors. |
| `Quadrant.Gpu` | `Nv12Converter`: BGRA to NV12 (limited-range BT.709) compute shader on its own queue, built with DXC at build time. |
| `Quadrant.Host` | `StreamPipeline`: one monitor's capture → convert → encode chain, with a capture thread and an output thread. `IStreamSink` receives each temporal unit with its timings; `StreamMetrics` summarizes them. |
| `Quadrant.Host.Agent` | Console process in the interactive session: one pipeline per selected monitor, a status line per stream each second. `serve` streams to a paired client and replays its keyboard and mouse (see [transport.md](transport.md) and [client.md](client.md)); `run` streams locally with optional IVF output. Rebuilds a stream when its monitor changes mode. |
| `Quadrant.Host.Service` | Windows service (SYSTEM) that keeps one agent running in the console session, restarting it with backoff and moving it when the console session changes. |

Inside a pipeline the GPU queues chain through fences (D3D11 copy → compute convert → video encode), so the CPU waits only for encoded output. The capture thread submits up to the pipeline depth (default 2) ahead of the output thread. Neither thread allocates per frame, under JIT or NativeAOT.

## Running

```
Quadrant.Host.Agent list
Quadrant.Host.Agent serve
Quadrant.Host.Agent run --monitors all --mbps 30
Quadrant.Host.Agent run --monitors 0:0 --mbps 30 --seconds 10 --out streams
```

`--monitors` takes `all`, `<adapter>:<output>` pairs from `list`, or device names (`DISPLAY3`), comma separated. Each stream line shows frames per second, bitrate, capture-to-output p50/p99 (present to assembled temporal unit), encode latency, GPU convert time, key frames, presents folded into later images, and bytes allocated by the pipeline's threads in that second.

The service runs from a console for development: `Quadrant.Host.Service --Agent:Path=<agent exe>` starts the agent as a child process in the current session. As a service it starts the agent in the console session with its own SYSTEM token, so the agent can later follow the input desktop onto the secure desktop. To install it (an elevated prompt, with the agent next to the service or `Agent:Path` set in `appsettings.json`):

```
sc.exe create QuadrantHost binPath= "C:\path\to\Quadrant.Host.Service.exe" start= demand
sc.exe start QuadrantHost
sc.exe stop QuadrantHost
sc.exe delete QuadrantHost
```

`appsettings.json` sets the agent's arguments (`Agent:Arguments`, default `serve`), its path (`Agent:Path`, default next to the service) and its log folder (`Agent:LogDirectory`, default `logs` next to the service). Each agent start writes its own log file there.

The service's agent runs as SYSTEM and keeps its data in `%ProgramData%\Quadrant\Host` and its certificate in the machine's store. An agent started by hand uses `%LocalAppData%\Quadrant\Host` and the user's store. The two are different hosts to a client, so each needs pairing once; see [transport.md](transport.md#where-identities-and-trust-live). `serve` also advertises the host on the local network unless given `--discovery off`.

The agent stops when the service signals its stop event, and stops itself if the service process disappears, so a crashed or killed service never leaves a capture running.

### Steering the agent from the app

The shell turns hosting on and off with the agent started by the user (see [client.md](client.md#shell)). `LocalHost` in the transport holds what both sides share:

- **Status file.** `serve` writes `status.json` to its data folder at start and whenever something changes: its process id, name, fingerprint, control and media ports, whether pairing is open, the client pairing now with its PIN, the number of paired clients and the connected client. It deletes the file when it stops.
- **Events.** Every agent opens two named events in its session, `Local\Quadrant.Host.Stop.<pid>` and `Local\Quadrant.Host.Pair.<pid>`. Signalling the first stops the agent as Ctrl+C would; the second opens pairing.
- **Addresses.** `serve` prints the addresses this PC can be reached at, with their adapter, local network first.

## Measurements

RTX 5070 Ti, 3440x1440 at 280 Hz (`DISPLAY3`) plus 1440x2560 at 144 Hz (`DISPLAY2`), CBR 30 Mbps per stream, pipeline depth 2. The main monitor showed a full-screen page redrawing every refresh.

| | Result |
|---|---|
| One stream, JIT and AOT | 280 fps (every present), capture to output p50 3.4 ms, p99 4.0 ms, 0 bytes allocated per second after the first second |
| Two streams at once | The 280 Hz stream keeps 280 fps at p50 3.5 ms; the second stream's frames queue behind it on the encoder (finding 13), p50 5.1 ms |
| Service in console mode | Starts the agent, restarts it within about a second after it is killed, and the agent stops itself when the service exits |
| NativeAOT | Agent and service publish without warnings; the AOT agent streams with 0 bytes allocated per second |

## Findings

1. **DDA hands out an image for every desktop composition.** The 144 Hz monitor delivered 280 images a second while the 280 Hz monitor was active, so composition appears to run at the fastest monitor's rate. Images with no dirty or move rectangles are now skipped in `DdaCapture`. Images that do change, even slightly (an animated window), still arrive at the composition rate and cost encoder time that delays other streams.
2. **The agent needs per-monitor DPI awareness.** Without its manifest, DXGI reports desktop coordinates scaled by the DPI setting (2752x1152 for a 3440x1440 monitor at 125%).
3. **A console-mode service gets little time to stop when its window closes**, so cleanup in the supervisor cannot be relied on. Watching the supervisor process from the agent covers that and any crash.

## Open items

- Cap each stream at its client's refresh rate and flush the last pending change when updates stop, so slightly changing monitors do not take encoder time at the composition rate.
- Run the agent as a real service (needs an elevated install) and check the session move and the SYSTEM token path.
- Media Foundation encode fallback for adapters without D3D12 AV1, fed from the D3D12 converter through a shared texture.
