# Phase 0: AV1 encoder harness results

Baseline for the go/no-go gate in the plan. All numbers are from `tools/Quadrant.EncoderHarness` on one machine; rerun on AMD, Intel and Snapdragon before generalising.

## Environment

| | |
|---|---|
| GPU | NVIDIA GeForce RTX 5070 Ti, driver 32.0.16.1714 |
| OS | Windows 11 25H2 (26200) |
| D3D12 | Agility SDK 1.619.6 via `ID3D12SDKConfiguration1::CreateDeviceFactory` |
| Media Foundation | "NVIDIA AV1 Encoder MFT" (VEN_10DE), the only hardware AV1 MFT registered |
| Runtime | .NET 11 RC2; JIT unless noted, NativeAOT Release where marked AOT |
| Validation | ffmpeg 7.1: libaom (reference decoder), D3D11VA and CUDA hardware decoders |
| Display (DDA runs) | 3440x1440 at 280 Hz, HDR on, 125% scaling |
| Shaders | DXC 1.9.2609.5 (Microsoft.Direct3D.DXC package) at build time, cs_6_0 |

## D3D12 encoder results

| Test | Result |
|---|---|
| Capability probe | AV1 Main 2.0–6.3 High, NV12/P010, CQP/CBR/VBR/QVBR/QP map, uniform and configurable tile grids, switchable interpolation, quantization deltas; no loop restoration types |
| Bitstream validity | Every stream decodes with zero errors in libaom and bit-identically in libaom, D3D11VA and CUDA (1x1 and 2x2 tiles, 1080p and 1440p, 120–1200 frames) |
| Quality at high bitrate | 62–66 dB luma PSNR at 150 Mbps 1080p60: headers match what the encoder coded |
| 1440p240, 30 Mbps, paced, 1 session | Capture to output p50 2.8 ms, p99 3.9 ms; encode (submit to output) p50 2.3 ms, p99 3.4 ms; header assembly p50 5 µs (AOT, JIT within 0.1 ms). Encode latency moves by a few tenths of a millisecond between runs with the GPU's clock state |
| Concurrent 1440p240 sessions | 4 sessions at full 240 fps each (960 fps combined, about 89% of the 1,082 fps the encoder sustains unpaced). Worst p99 capture to output 8.7 ms when all sessions capture at the same instant, 5.6 ms when captures are staggered across the frame period (finding 13) |
| Pipelining (2–3 frames in flight) | Unpaced throughput of one session rises from 461 to 480 fps; paced latency is unchanged (finding 12) |
| Loss recovery (frame dropped, feedback 2 frames later) | One frozen frame, then full quality from a 4.4 KB recovery frame with no key frame, at every pipeline depth |
| BGRA to NV12 (compute shader, limited-range BT.709) | 17 µs of GPU time per 3440x1440 frame; within 1 code value of a CPU reference |
| Hot-path allocations | 0 bytes in total over every measured loop and 0 gen0 GCs, under JIT and NativeAOT, 1–4 sessions, pipeline depth 1–3 |

## D3D12 Video Encode vs Media Foundation

Same GPU, same synthetic desktop content, CBR, VBV 16 frames, one key frame per run. D3D12 runs at its default pipeline depth of 2; MF runs one frame at a time. Capture to output runs from the time a paced frame is due until its temporal unit is ready.

| | D3D12 Video Encode | Media Foundation (NVIDIA AV1 MFT) |
|---|---|---|
| 1080p60, 12 Mbps: luma PSNR key / mean | 48.6 / 64.8 dB at 3.6 Mbps | 52.0 / 64.3 dB at 2.4 Mbps |
| 1440p240, 30 Mbps, paced: capture to output p50 / p99 (AOT) | 2.8 / 3.9 ms | 2.9 / 3.8 ms |
| 1440p240: luma PSNR key / mean | 39.8 / 65.0 dB at 23.7 Mbps | 44.2 / 67.1 dB at 26.5 Mbps |
| 4 concurrent 1440p240 sessions, worst p99 capture to output, aligned / staggered captures (JIT) | 8.7 / 5.6 ms | 5.2 / 4.2 ms |
| The same under AOT | 8.7 / 5.8 ms | 9.7 / 6.0 ms, with a gen0 GC in every session |
| 1440p240 unpaced throughput, 1 / 4 sessions (AOT) | 471 / 1,082 fps | 418 / 988 fps |
| 4K60, 40 Mbps, 1 session: capture to output p50 | 7.0 ms | 4.2 ms (MF appears to split each frame across both engines, finding 13) |
| Allocations per frame (JIT / AOT) | 0 B / 0 B | 7.0 KB / 14.3 KB |
| Frames in flight | 1–4, through `Submit`/`Collect` | 1 as driven here (the transform is asynchronous, so more is possible) |
| Loss recovery: re-reference | Last acknowledged frame (any of the last 4): 4.4 KB recovery frame, 65.6 dB immediately | LTR mark/use: 4.9 KB recovery frame, 65.6 dB immediately |
| Loss recovery: key frame | Supported | 93.6 KB (≈4 frame budgets), 57 dB rising to 63 dB over several frames |
| Loss recovery: intra refresh | Rejected (max duration 0) | Gradual intra refresh accepts only the value 1 (+4.5% bitrate); healing not observable with FFmpeg decoders, see below |
| Bitstream | We write sequence/frame/tile-group OBUs from post-encode values | The transform writes everything (no colour description) |
| Controls reported | Reference slots, tiles, rate control, QP map, dirty regions (driver dependent) | ICodecAPI: low latency, CBR, buffer size, GOP, force key frame, LTR mark/use, gradual intra refresh, QP range, temporal layers |
| Minimum OS | Windows 11 24H2 | Windows 10 with a vendor AV1 MFT |

Takeaways:

- Single-session latency and compression are equivalent once both are configured properly; the hardware block is the same.
- Loss recovery is equivalent too: D3D12 re-references any recent frame; MF does the same through LTR mark/use, as long as frames are marked periodically (every 8 frames here, 2 slots) and the feedback delay is shorter than the marking period times the slot count.
- D3D12 is now allocation-free under JIT and NativeAOT. MF allocates 7–14 KB per frame, and under AOT the resulting gen0 GCs push its 4-session p99 from 5.2 to 9.7 ms.
- With several sessions on this NVIDIA GPU, MF encodes frames from different sessions at the same time. D3D12 does so only under sustained heavy load and otherwise runs them one after another (finding 13). MF therefore has the lower p99 when captures coincide, while D3D12 delivers more total throughput (1,082 vs 988 fps). Offsetting each session's capture phase is the D3D12 mitigation: two sessions half a frame apart never wait, and four staggered sessions reach 5.6 ms against MF's 4.2 ms.
- D3D12 wins on allocation-free operation, total throughput, finer reference control (any of the last N frames, not only marked ones) and future tile streaming.
- MF wins on simplicity, OS reach, concurrent sessions and 4K latency on NVIDIA. It is a credible fallback wherever D3D12 AV1 encode is missing, and the better choice for 4K or for several sessions whose captures cannot be offset.

### Loss recovery detail

Frame 50 of 1080p60 12 Mbps is dropped; where feedback is used it reaches the encoder 2 frames later. PSNR is luma, decoded with D3D11VA.

| Method | Frames after the loss | Recovery frame | Quality afterwards | Stream size |
|---|---|---|---|---|
| None (MF) | Frozen until the next key frame (never, in 120 frames) | none | 15 dB against the moving source | 767 KB |
| MF key frame | 1 frozen | 93.6 KB key frame | 57 dB, back to 64 dB after ~8 frames | 711 KB |
| MF LTR (2 slots, mark every 8 frames, use slot holding frame 48) | 1 frozen | 4.9 KB inter frame | 65.6 dB immediately | 616 KB |
| MF gradual intra refresh (continuous or on demand) | Frozen for the rest of the run | n/a | n/a | 801 KB |
| D3D12 re-reference (frame 49) | 1 frozen | 4.4 KB inter frame | 65.6 dB immediately | 1196 KB |

The D3D12 stream is larger because its rate control spends more of the budget on this content (3.6 vs 2.4–3.1 Mbps), not because of recovery.

## Captured desktop (DDA)

The harness's `--source dda` path runs the host pipeline from the plan on a real desktop:
- **Capture:** DDA on a D3D11 device copies each new image into a ring of textures shared with D3D12, signalling a shared fence.
- **Convert:** a compute shader on a D3D12 compute queue converts BGRA to NV12, waiting on that fence on the GPU.
- **Encode:** the encode queue waits on the conversion's fence.
- **Threads:** a capture thread acquires, converts and submits; the output thread collects.

The content was an Edge app window covering the display, drawing scrolling text and a moving gradient panel every refresh (`requestAnimationFrame`, so a new image every present at 280 Hz). D3D12 encoder, CBR 30 Mbps, VBV 16 frames, 1200 frames.

| | Result |
|---|---|
| New desktop images | 280 per second, every present, at pipeline depth 2 or 3; at depth 1, 6 of 1,200 presents were folded into later images |
| Present to acquire | p50 43 µs, p99 0.15 ms |
| Convert (GPU) | p50 17 µs, p99 18 µs |
| Encode (submit to output) | p50 3.1 ms, p99 3.6 ms |
| Capture to output (present to temporal unit) | p50 3.4 ms, p99 3.8 ms, JIT and AOT alike; 3.5 / 4.0 ms with 2x2 tiles |
| Bitrate | 23 Mbps against the 30 Mbps target |
| Quality (luma PSNR against the converted source, 240 frames) | Mean 56.7 dB. The key frame is 45 KB at 28.9 dB; quality reaches 40 dB by frame 8 (29 ms) and averages 58 dB from frame 20 |
| Bitstreams | 0 libaom errors; libaom, D3D11VA and CUDA decode every stream identically |
| Allocations | 0 bytes over the loop on both threads, under JIT and NativeAOT |

The compute converter costs so little (17 µs) that the D3D12 video processor was not tried as an alternative.

## Findings that change the design

1. **Enable quantization deltas and switchable interpolation on D3D12.** Without them the D3D12 path scored 39.7 dB (key) / 40.3 dB (mean) at 1080p60 12 Mbps against MF's 52.0 / 64.3 dB; with them it reaches 48.6 / 64.8 dB. Per-superblock delta Q is most of the gain on text-like content.
2. **Set ICodecAPI values before the media types on the NVIDIA MFT.** Values set after `SetOutputType`/`SetInputType` are accepted but ignored: the transform kept its defaults, including a key frame every 60 frames.
3. **A small VBV starves key frames on NVIDIA D3D12.** With a 1-frame VBV the key frame's bottom half gets almost no bits (16–20 dB) and inter frames never repair it; 16 frames is the default. Initial QP and initial VBV fullness have no visible effect on this driver.
4. **No hard per-frame size cap.** `ENABLE_MAX_FRAME_SIZE` is rejected for AV1 on D3D12, so the VBV is the only frame-size control. Transport pacing must absorb key frames of 3–4x the per-frame budget.
5. **Row intra refresh is unusable on D3D12 here.** The mode query reports support, but `MaxIntraRefreshFrameDuration` is 0 for every tile layout and the runtime rejects any wave. Loss recovery uses reference selection instead, which works on any AV1 decoder.
6. **Describe every live reference slot on every frame.** Describing only the slot a frame predicts from makes the driver drop the per-slot entropy context of the others; jumping back to an older slot then yields `primary_ref_frame = NONE` and a corrupt following frame. `D3D12Av1Encoder` keeps N recon frames (default 4) and describes all of them.
7. **Subregion notifications are not exposed** (`SUBREGION_NOTIFICATION_*` flags are false), so tile streaming is limited to sending after the whole frame resolves on this GPU/driver.
8. **Automatic segmentation is mandatory** (`AUTO_SEGMENTATION` is in RequiredFeatureFlags), so the frame header writer must emit `segmentation_params()` from the post-encode values.
9. **FFmpeg's AV1 decoders never present a frame whose references were lost.** libaom stops until the next key frame; the D3D11VA and CUDA paths keep running but repeat the last good frame, even with `-flags +output_corrupt`. "Recovery" in these tests therefore means the picture unfreezes, and gradual intra refresh cannot heal anything with these decoders because every later frame still depends on the lost one. Whether it helps depends on how the client's own decoder (MF or D3D12 decode) handles reference errors; test that in Phase 4.
10. **The NVIDIA MFT supports LTR the way the H.264 documentation describes.** `LTRBufferControl = (1 << 16) | slots`, `MarkLTRFrame = slot` before the frame, and `UseLTRFrame = (1 << 16) | (1 << slot)`. The output sample's `MFSampleExtension_LongTermReferenceFrameInfo` reports the marked slot in its low bits.
11. **`CODECAPI_AVEncVideoGradualIntraRefresh` is an on/off switch on the NVIDIA MFT.** It accepts only 1 (any other value returns `E_INVALIDARG`), so the refresh period is not configurable through MF.
12. **Pipelining raises throughput, not latency.** With 2–3 frames in flight, one session's unpaced rate rises from 461 to 480 fps, because recording and header assembly overlap the GPU. Paced latency does not change: the CPU work per frame is small next to the ~2.3 ms the encode takes. Four 1440p240 sessions already keep the encoder at about 89% of its unpaced rate, so queueing on the encoder, not the CPU, sets multi-session latency. Depth 2 is the default; `Encode` remains the synchronous path. With a real capture source at high refresh, depth does matter: at 3440x1440 and 280 Hz the encode (3.1 ms) nearly fills the 3.57 ms frame period. Encoding one frame at a time folds some presents into later images, while depth 2 encodes every one (see Captured desktop).
13. **NVIDIA's D3D12 encode uses its second engine only under sustained load; MF uses both all the time.** The GPU has two video encode engines, and D3D12 can use both: two unpaced sessions encode side by side (1.90 ms each, 91% overlap, 931 fps against 479 for one). At ordinary loads it does not. GPU timestamps around `EncodeFrame` show that when two paced 240 fps sessions capture together, both command lists start at once, but the second encode ends one full encode time (1.9 ms) after the first. The same happens with the second capture 0.25, 0.5, 1.0 or 1.5 ms later; only an offset of 2.08 ms (half a frame) removes the wait. The wait shrinks as load rises: 1.9, 1.0, 0.6 and 0 ms at 240, 300, 350 and 400 fps per session. Four aligned 1440p240 sessions therefore finish at 2.9 / 4.0 / 6.1 / 8.0 ms p50, while MF finishes 2–3 aligned sessions in about 2.8 ms each.
    - Not the cause: CPU work (`Submit` takes 0.1 ms with three threads submitting at once), the wait method (spinning on the fence instead of an event changes nothing), queue priority (NORMAL and HIGH match; GLOBAL_REALTIME is refused without a privilege), and the device (a separate `ID3D12Device` per session through the Agility SDK factory behaves the same).
    - One shared queue for all sessions is worse: encodes never overlap, and two paced 240 fps sessions fall behind (482 fps combined, 30 ms p99).
    - Resolution: at 1080p the second session waits about 0.6 ms. At 4K one D3D12 frame takes 7.0 ms against MF's 4.2 ms, which suggests the NVIDIA MFT splits large frames across both engines, something D3D12 offers no control over.
    - Hardware-accelerated GPU scheduling is on (`HwSchMode` 2); the per-engine utilization counters cannot tell the engines apart (they report identical values even for one session).
    - Mitigation: give each session a different capture phase, at least one encode time apart (`--stagger` spreads them evenly). The capture scheduler, including virtual displays that may refresh in step, should do this when D3D12 hosts several sessions.
14. **Pace with a high-resolution waitable timer, not `Sleep` or millisecond timeouts.** `Thread.Sleep(1)` and `WaitOne(ms)` can overshoot by a whole 15.6 ms timer tick: the old pacing loop reached 12–17 ms p99 capture to output while encode latency was 3.4 ms. `HighResolutionTimer` (`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`) brings it to 3.9 ms; the timer itself wakes about 0.3 ms (p50) after its deadline, which both backends' capture-to-output figures include. The capture loop should wait on capture events or on this timer; `D3D12Av1Encoder.WaitForOutput` takes a deadline and uses it.
15. **First uses allocate, so warm-ups must cover every path.** Under NativeAOT, a `static readonly` field computed from `Stopwatch.Frequency` cost 40 B through its lazy class constructor the first time `LatencyHistogram.RecordTicks` ran. Under JIT, a thread's first `WaitForMultipleObjects` cost 48 B. Hot-path types avoid computed statics, and the harness warm-up runs a timed wait, an untimed wait and a timer wait before measuring.
16. **DDA on an HDR desktop needs `DuplicateOutput1`.** `DuplicateOutput` delivers FP16 scRGB on an HDR display. `IDXGIOutput5::DuplicateOutput1` with only `B8G8R8A8_UNORM` in its format list makes DXGI deliver SDR frames instead, but only to a per-monitor DPI aware caller, so `DdaCapture` makes the thread aware for the call. `DXGI_OUTDUPL_DESC.ModeDesc.Format` still reports the desktop's FP16 format.
17. **D3D11 opens a shared D3D12 texture only if it allows render target use.** `OpenSharedResource1` returns `E_INVALIDARG` for a texture created with `D3D12_HEAP_FLAG_SHARED` alone; adding `D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET` makes it work. The shared fence needs `D3D12_FENCE_FLAG_SHARED` and `ID3D11Device5::OpenSharedFence`.
18. **Take raw vtable slots from the SDK headers, not from the generated wrappers.** Counting the methods in DirectNAot's interfaces missed members declared with `new` (such as `ID3D11DeviceContext::GetType`), so `Flush` and `Signal` were called two slots early. That called `ClearState` and `SetHardwareProtectionState` instead, and the only symptom was black frames. Struct-returning methods (`GetDesc`, the descriptor-heap start handles) need the `MemberFunction` calling convention, and the C headers declare them twice, once per ABI. All 32 raw slots in use now match the Windows SDK 10.0.26100 and Agility SDK 1.619 headers.

## Reproducing

```
Quadrant.EncoderHarness probe
Quadrant.EncoderHarness encode --size 2560x1440 --fps 240 --mbps 30 --frames 1200 --realtime --tiles 2x2 --out q.ivf
Quadrant.EncoderHarness encode --backend mf --size 2560x1440 --fps 240 --mbps 30 --frames 1200 --realtime --out m.ivf
Quadrant.EncoderHarness encode --size 1920x1080 --fps 60 --mbps 12 --frames 120 --unique 120 --drop 50 --recover-after 2 --out r.ivf --dump-source r.nv12
Quadrant.EncoderHarness encode --backend mf --mf-recovery ltr --ltr 2 --ltr-interval 8 --size 1920x1080 --fps 60 --mbps 12 --frames 120 --unique 120 --drop 50 --recover-after 2 --out l.ivf --dump-source l.nv12
Quadrant.EncoderHarness encode --size 2560x1440 --fps 240 --mbps 30 --frames 960 --realtime --sessions 4
Quadrant.EncoderHarness encode --size 2560x1440 --fps 240 --mbps 30 --frames 960 --realtime --sessions 4 --stagger
Quadrant.EncoderHarness encode --pipeline 1 --size 2560x1440 --fps 240 --mbps 30 --frames 1200
```

`--source dda [--display N]` encodes the desktop of an adapter output at its refresh rate (`--fps` overrides the rate used for rate control); `--dump-source` then writes the converted NV12 input. DDA only delivers an image when something on the desktop changes, so put moving content on the display. `ffplay` presents at most about 100 times a second, so a browser page that redraws with `requestAnimationFrame` is the easier way to get a new image every refresh:

```
Quadrant.EncoderHarness encode --source dda --mbps 30 --frames 1200 --out d.ivf
Quadrant.EncoderHarness encode --source dda --mbps 30 --frames 240 --out p.ivf --dump-source p.nv12
```

`--pipeline N` sets the D3D12 frames in flight (default 2). Allocation figures come from `GC.GetAllocatedBytesForCurrentThread` over the measured loop; the AOT numbers are from `dotnet publish tools/Quadrant.EncoderHarness -c Release`.

PSNR against a `--dump-source` file must tag both inputs as limited-range BT.709 and give the raw input the stream's frame rate, or ffmpeg mispairs frames and converts ranges. ffmpeg also repeats the last frame of a shorter input, so check the dump is complete (1440p dumps are about 5.5 MB per frame):

```
ffmpeg -hwaccel d3d11va -i r.ivf -f rawvideo -pix_fmt nv12 -s 1920x1080 -framerate 60 -i r.nv12 -lavfi "[0:v]setpts=N,setparams=range=tv:colorspace=bt709,format=yuv420p[a];[1:v]setpts=N,setparams=range=tv:colorspace=bt709,format=yuv420p[b];[a][b]psnr=stats_file=psnr.log" -f null -
```

## Open items

- Run the harness on AMD (RDNA3/4), Intel (Arc/Xe2) and Snapdragon X, with both backends.
- Check how the client decoder (MF D3D11 AV1 decoder, D3D12 video decode) behaves after a lost reference: freeze, conceal or decode through. That decides whether intra refresh is useful at all.
- Check multi-session dispatch and 4K latency on AMD and Intel, and on newer NVIDIA drivers (finding 13). Compare against the NVENC API directly, which may expose split-frame encoding and engine choice that D3D12 hides.
- Decide how the host assigns capture phases to sessions, and whether 4K or multi-session hosts default to MF on NVIDIA.
- Run the DDA path on the virtual display once Phase 1 provides it, and on AMD and Intel.
- Use DDA's dirty and move rectangles, which the capture already receives, for the activity-weighted bitrate split.
- HDR capture (FP16 to P010 with PQ) when HDR comes into scope; until then HDR desktops are captured as SDR.
