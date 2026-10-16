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

## D3D12 encoder results

| Test | Result |
|---|---|
| Capability probe | AV1 Main 2.0–6.3 High, NV12/P010, CQP/CBR/VBR/QVBR/QP map, uniform and configurable tile grids, switchable interpolation, quantization deltas; no loop restoration types |
| Bitstream validity | Every stream decodes with zero errors in libaom and bit-identically in libaom, D3D11VA and CUDA (1x1 and 2x2 tiles, 1080p and 1440p, 120–1200 frames) |
| Quality at high bitrate | 62–66 dB luma PSNR at 150 Mbps 1080p60: headers match what the encoder coded |
| 1440p240, 30 Mbps, paced, 1 session | encode latency p50 2.6 ms, p99 3.5 ms (JIT); p50 2.1 ms, p99 2.4 ms (AOT); header assembly p50 10 µs |
| Concurrent 1440p240 sessions | 4 sessions at full 240 fps each (960 fps combined), worst p99 5.1 ms |
| Loss recovery (frame dropped, feedback 2 frames later) | One frozen frame, then full quality from a 4.4 KB recovery frame with no key frame |
| Hot-path allocations | 0 gen0 GCs; 48 B/frame (JIT), 552 B/frame (AOT) from generated COM marshalling |

## D3D12 Video Encode vs Media Foundation

Same GPU, same synthetic desktop content, CBR, VBV 16 frames, one frame in flight, one key frame per run.

| | D3D12 Video Encode | Media Foundation (NVIDIA AV1 MFT) |
|---|---|---|
| 1080p60, 12 Mbps: luma PSNR key / mean | 48.6 / 64.8 dB at 3.6 Mbps | 52.0 / 64.3 dB at 2.4 Mbps |
| 1440p240, 30 Mbps, paced: latency p50 / p99 (JIT) | 2.6 / 3.5 ms | 2.4 / 3.5 ms |
| 1440p240 latency p50 / p99 (AOT) | 2.1 / 2.4 ms | 2.4 / 2.6 ms |
| 1440p240: luma PSNR key / mean | 39.8 / 65.0 dB at 23.7 Mbps | 44.2 / 67.1 dB at 26.5 Mbps |
| 4 concurrent 1440p240 sessions, worst p99 | 5.1 ms | 4.5 ms |
| Allocations per frame (JIT / AOT) | 48 B / 552 B | 7.0 KB / 14.3 KB |
| Loss recovery: re-reference | Last acknowledged frame (any of the last 4): 4.4 KB recovery frame, 65.6 dB immediately | LTR mark/use: 4.9 KB recovery frame, 65.6 dB immediately |
| Loss recovery: key frame | Supported | 93.6 KB (≈4 frame budgets), 57 dB rising to 63 dB over several frames |
| Loss recovery: intra refresh | Rejected (max duration 0) | Gradual intra refresh accepts only the value 1 (+4.5% bitrate); healing not observable with FFmpeg decoders, see below |
| Bitstream | We write sequence/frame/tile-group OBUs from post-encode values | The transform writes everything (no colour description) |
| Controls reported | Reference slots, tiles, rate control, QP map, dirty regions (driver dependent) | ICodecAPI: low latency, CBR, buffer size, GOP, force key frame, LTR mark/use, gradual intra refresh, QP range, temporal layers |
| Minimum OS | Windows 11 24H2 | Windows 10 with a vendor AV1 MFT |

Takeaways:

- Latency and compression are equivalent once both are configured properly; the hardware block is the same.
- Loss recovery is equivalent too: D3D12 re-references any recent frame; MF does the same through LTR mark/use, as long as frames are marked periodically (every 8 frames here, 2 slots) and the feedback delay is shorter than the marking period times the slot count.
- D3D12 wins on allocation-free operation, finer reference control (any of the last N frames, not only marked ones) and future tile streaming.
- MF wins on simplicity and OS reach, so it is a credible fallback wherever D3D12 AV1 encode is missing.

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

## Reproducing

```
Quadrant.EncoderHarness probe
Quadrant.EncoderHarness encode --size 2560x1440 --fps 240 --mbps 30 --frames 1200 --realtime --tiles 2x2 --out q.ivf
Quadrant.EncoderHarness encode --backend mf --size 2560x1440 --fps 240 --mbps 30 --frames 1200 --realtime --out m.ivf
Quadrant.EncoderHarness encode --size 1920x1080 --fps 60 --mbps 12 --frames 120 --unique 120 --drop 50 --recover-after 2 --out r.ivf --dump-source r.nv12
Quadrant.EncoderHarness encode --backend mf --mf-recovery ltr --ltr 2 --ltr-interval 8 --size 1920x1080 --fps 60 --mbps 12 --frames 120 --unique 120 --drop 50 --recover-after 2 --out l.ivf --dump-source l.nv12
Quadrant.EncoderHarness encode --size 2560x1440 --fps 240 --mbps 30 --frames 960 --realtime --sessions 4
```

PSNR against a `--dump-source` file must tag both inputs as limited-range BT.709 and give the raw input the stream's frame rate, or ffmpeg mispairs frames and converts ranges. ffmpeg also repeats the last frame of a shorter input, so check the dump is complete (1440p dumps are about 5.5 MB per frame):

```
ffmpeg -hwaccel d3d11va -i r.ivf -f rawvideo -pix_fmt nv12 -s 1920x1080 -framerate 60 -i r.nv12 -lavfi "[0:v]setpts=N,setparams=range=tv:colorspace=bt709,format=yuv420p[a];[1:v]setpts=N,setparams=range=tv:colorspace=bt709,format=yuv420p[b];[a][b]psnr=stats_file=psnr.log" -f null -
```

## Open items

- Run the harness on AMD (RDNA3/4), Intel (Arc/Xe2) and Snapdragon X, with both backends.
- Check how the client decoder (MF D3D11 AV1 decoder, D3D12 video decode) behaves after a lost reference: freeze, conceal or decode through. That decides whether intra refresh is useful at all.
- Remove the AOT per-frame allocations (raw vtable calls for `EncodeFrame`, `ResourceBarrier`, `ExecuteCommandLists`).
- Pipeline frames (encode N+1 while N resolves) to cut effective latency under multiple sessions.
