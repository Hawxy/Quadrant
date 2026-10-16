# Phase 0: D3D12 AV1 encoder harness results

Baseline for the go/no-go gate in the plan. All numbers are from `tools/Quadrant.EncoderHarness` on one machine; rerun on AMD, Intel and Snapdragon before generalising.

## Environment

| | |
|---|---|
| GPU | NVIDIA GeForce RTX 5070 Ti, driver 32.0.16.1714 |
| OS | Windows 11 25H2 (26200) |
| D3D12 | Agility SDK 1.619.6 via `ID3D12SDKConfiguration1::CreateDeviceFactory` |
| Runtime | .NET 11 RC2; JIT unless noted, NativeAOT Release for the AOT row |
| Validation | ffmpeg 7.1: libaom (reference decoder), D3D11VA and CUDA hardware decoders |

## Results

| Test | Result |
|---|---|
| Capability probe | AV1 Main 2.0–6.3 High, NV12/P010, CQP/CBR/VBR/QVBR/QP map, uniform and configurable tile grids |
| Bitstream validity | Every stream decodes with zero errors in libaom and bit-identically in libaom, D3D11VA and CUDA (1x1 and 2x2 tiles, 1080p and 1440p, 120–1200 frames) |
| Quality at high bitrate | 62–66 dB luma PSNR at 150 Mbps 1080p60: headers match what the encoder coded |
| 1440p240, 30 Mbps, paced, 1 session (JIT) | encode latency p50 2.2 ms, p99 4.0 ms; header assembly p50 10 µs |
| 1440p240, 30 Mbps, paced, 1 session (AOT Release) | p50 2.0 ms, p99 2.2 ms |
| 1080p60, 12 Mbps, VBV 16 frames | 40–41 dB, uses 3.6 of 12 Mbps on desktop-like content |
| Concurrent 1440p240 sessions | 2: p99 4.4 ms; 3: p99 4.2 ms; 4: p99 5.5 ms, all at full 240 fps each (960 fps combined) |
| Loss recovery (frame dropped, feedback 2 frames later) | One corrupt displayed frame, then full quality from the recovery frame with no key frame |
| Hot-path allocations | 0 gen0 GCs; 48 B/frame (JIT), 552 B/frame (AOT) from generated COM marshalling |

## Findings that change the design

1. **A 1-frame VBV starves key frames on NVIDIA.** The key frame's bottom half gets almost no bits (16–20 dB) and inter frames never repair it. VBV 4: 22 dB, VBV 8: 31 dB, VBV 16+: 40 dB. The encoder now defaults to 16 frames.
2. **No hard per-frame size cap.** `ENABLE_MAX_FRAME_SIZE` is rejected for AV1 on this driver, so the VBV is the only frame-size control. Transport pacing must absorb key frames of 2–3x the per-frame budget.
3. **Row intra refresh is unusable here.** The mode query reports support, but `MaxIntraRefreshFrameDuration` is 0 for every tile layout, and the runtime rejects any wave. Loss recovery therefore uses reference selection (below), which works on any AV1 decoder.
4. **Describe every live reference slot on every frame.** Describing only the slot a frame predicts from makes the driver drop the per-slot entropy context of the others. Jumping back to an older slot then yields `primary_ref_frame = NONE` and a corrupt following frame. `D3D12Av1Encoder` keeps N recon frames (default 4) and describes all of them.
5. **Subregion notifications are not exposed** (`SUBREGION_NOTIFICATION_*` flags are false), so tile streaming is limited to sending after the whole frame resolves on this GPU/driver.
6. **Automatic segmentation is mandatory** (`AUTO_SEGMENTATION` is in RequiredFeatureFlags), so the frame header writer must emit `segmentation_params()` from the post-encode values.
7. **libaom stops after a corrupt frame until the next key frame**; hardware decoders continue. Measure loss recovery through D3D11VA, which matches the client path.

## Reproducing

```
Quadrant.EncoderHarness probe
Quadrant.EncoderHarness encode --size 2560x1440 --fps 240 --mbps 30 --frames 1200 --realtime --tiles 2x2 --out q.ivf
Quadrant.EncoderHarness encode --size 1920x1080 --fps 60 --mbps 12 --frames 120 --unique 120 --drop 50 --recover-after 2 --out r.ivf --dump-source r.nv12
Quadrant.EncoderHarness encode --size 2560x1440 --fps 240 --mbps 30 --frames 960 --realtime --sessions 4
```

PSNR against a `--dump-source` file must tag both inputs as limited-range BT.709 and give the raw input the stream's frame rate, or ffmpeg mispairs frames and converts ranges:

```
ffmpeg -hwaccel d3d11va -i r.ivf -f rawvideo -pix_fmt nv12 -s 1920x1080 -framerate 60 -i r.nv12 -lavfi "[0:v]setpts=N,setparams=range=tv:colorspace=bt709,format=yuv420p[a];[1:v]setpts=N,setparams=range=tv:colorspace=bt709,format=yuv420p[b];[a][b]psnr=stats_file=psnr.log" -f null -
```

## Open items

- Run the harness on AMD (RDNA3/4), Intel (Arc/Xe2) and Snapdragon X.
- Remove the AOT per-frame allocations (raw vtable calls for `EncodeFrame`, `ResourceBarrier`, `ExecuteCommandLists`).
- Pipeline frames (encode N+1 while N resolves) to cut effective latency under multiple sessions.
