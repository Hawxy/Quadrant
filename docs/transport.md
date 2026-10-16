# Transport: pairing, control and media

Phase 2 of the plan. The host agent's `serve` command waits for a client over QUIC, streams the monitors it asks for over UDP, and adapts each stream to the client's feedback. `tools/Quadrant.StreamClient` is a console client for testing the transport before the WinUI client exists.

## Components

| Project | Role |
|---|---|
| `Quadrant.Protocol` | Wire formats: media datagram headers, `FrameInfo`, feedback, recovery and status bodies, and the control messages with their codec. |
| `Quadrant.Transport` | `ReedSolomon` (FEC), `PacketCipher` (AES-GCM), `VideoPacketizer` and `VideoReassembler`, the host and client media channels, `BitrateController`, `Identity` and `TrustStore`, `PinPairing`, `ControlChannel`, `HostListener` and `HostConnector`. |
| `Quadrant.Host.Agent` | `serve`: one client session at a time. Each selected monitor's `StreamPipeline` sends through a `VideoPacketizer` on its output thread. |
| `tools/Quadrant.StreamClient` | Pairs, receives, prints per-stream statistics, writes IVF files, and can drop datagrams on purpose. |

The control listener runs in the agent for now. Moving it into the service, so a connection survives agent restarts and session switches, belongs with the secure desktop work in Phase 5.

## Connection and pairing

QUIC (TLS 1.3, ALPN `quadrant/1`) on UDP 47600 carries one bidirectional control stream. Both sides present self-signed ECDSA P-256 certificates (`host.pfx` and `client.pfx` in their data folders). Trust is a pinned SHA-256 fingerprint, not a certificate chain:

- The host keeps `clients.txt`. A client whose certificate is listed gets `Welcome`.
- The client keeps `hosts.txt`. It refuses a host it does not know, and then asks to pair (`Hello.RequestPairing`) even if the host already trusts it, because any host can say `Welcome`.
- An unknown client is paired only while the host's pairing window is open. `serve --pairing auto` (the default) opens it until the first client pairs; `on` keeps it open; `off` never opens it. The PIN appears in the agent's console or log.

`PinPairing` proves the six-digit PIN (20 bits) one bit per round, binding both certificate fingerprints as each side saw them. This is the passkey-entry scheme from Bluetooth Secure Simple Pairing, with HMAC-SHA256 commitments. Each round goes host commit, client commit, host opens, client opens. A side that sees a commitment fail stops before opening its own.

- **Wrong PIN or interception:** a client with the wrong PIN, or a machine in the middle (whose certificates differ on the two legs), fails at the first differing bit.
- **Guessing:** an attacker must commit to each bit before it can learn it, so it passes all 20 rounds with probability 2^-20.
- **Leaks:** a failed attempt reveals at most the bits before the failure. The host takes a new PIN after every attempt, whatever the outcome, and pairs one client at a time.

After authentication the host sends `MonitorList`; the client answers `StartStreams` with the monitor ids, its bitrate ceiling, FEC floor and datagram size. The host then sends `SessionStarted` with the media port (control port + 1) and two fresh AES-256 keys, one per direction. A `StreamStarted` per monitor follows. Stream ids are never reused within a session, so nonces never repeat. `Ping`/`Pong` on the control stream give the clock offset for latency figures.

## Media datagrams

Every datagram starts with a 12-byte header: type, stream, version, a reserved byte and a 64-bit sequence number. Each sender numbers its own (type, stream) pair from zero, so under the session's per-direction key the header is unique and serves as the AES-GCM nonce. The whole plaintext header is authenticated, and the 16-byte tag follows the ciphertext.

| Type | Direction | Body |
|---|---|---|
| `Video` (1) | host → client | 20-byte shard header (frame, payload length, block's first shard, shard index, data and parity counts), then one shard |
| `StreamStatus` (2) | host → client | newest frame sent, every ~50 ms per stream (from the host's media receive thread) |
| `Hello` (16) | client → host | client time; every 50 ms until media arrives, then every second |
| `Feedback` (17) | client → host | per stream every 50 ms: packets received and lost, frames completed, repaired and lost, queue delay, bytes |
| `Recovery` (18) | client → host | the newest lost frame and the last good frame |

The host learns the client's media address from its first datagram that authenticates, so the client needs no open inbound port and simple NAT works. Client datagrams must have rising sequence numbers per type, which stops replays.

A frame's payload is a 24-byte `FrameInfo` (reference frame, or -1 for a key frame, then present and output times on the host clock) followed by the temporal unit. The payload is cut into the fewest shards that fit the datagram size (1400 bytes by default), each the same length, so padding is under one byte per shard. Shards are grouped into Reed-Solomon blocks of at most 255 shards, parity included. Each block gets parity equal to its FEC percentage, rounded up, and at least one shard. The packetizer sends each block's data shards, then its parity.

## Loss handling

- **FEC.** A systematic Reed-Solomon code over GF(2^8) with a Cauchy parity matrix, so any `k` of a block's `k + m` shards rebuild it. Multiplying a shard by a constant uses nibble tables looked up with byte shuffles (AVX2, SSSE3 or NEON). Decoding solves only for the missing shards: the syndromes of the chosen parity shards, then an `e x e` inverse.
- **Loss detection.** The host sends frames in order, so a frame is lost when a later frame completes first. A frame that nothing follows (an idle monitor) is lost once the host's `StreamStatus` reports it sent and no datagram has arrived for 10 ms.
- **Delivery.** Frames are delivered in order and only with their reference chain intact: a key frame, or a frame whose reference was delivered. Frames predicting from a lost frame are discarded rather than decoded into corruption.
- **Recovery.** A loss sends `Recovery` with the newest lost and the last good frame, repeated every 40 ms until a good frame arrives, at most once per 40 ms during a burst. The host predicts the next frame from the last good frame (reference selection; finding 5 of Phase 0 ruled out intra refresh). The encoder keeps 8 reference frames, so at 280 fps a report that arrives several frames late still avoids a key frame. On an idle monitor the pipeline encodes the previous image again so the recovery goes out at once. The host ignores reports for frames it has already recovered past.

## Bitrate control

`BitrateController` owns the session's total rate, starting at the lower of the host's `--max-mbps` and the client's ceiling, and splits it across streams by pixel rate.

- **Cut:** the one-way delay rising more than 10 ms above its recent minimum for two feedback intervals, or smoothed loss above 10%, cuts the rate by 15%, at most every 300 ms.
- **Hold:** loss between 2% and 10% holds the rate, since sending less does not help random loss.
- **Climb:** otherwise, one second after the last cut, the rate climbs about 10% a second.
- **Parity:** follows smoothed loss, from the client's floor up to 50%.

## Running

```
Quadrant.Host.Agent serve [--port 47600] [--pairing auto|on|off] [--max-mbps 100] [--data DIR]
Quadrant.StreamClient connect <host[:port]> --pin <PIN> [--monitors all|0:0,...] [--mbps 100] [--fec 10] [--seconds N] [--out DIR] [--drop 0.03]
Quadrant.StreamClient hosts
```

The host's data folder defaults to `%ProgramData%\Quadrant\Host` and the client's to `%LocalAppData%\Quadrant\Client`. Across machines, the host needs inbound UDP 47600 and 47601 open in its firewall. The service runs `serve` by default (`Agent:Arguments` in `appsettings.json`).

## Measurements

Loopback on one machine (RTX 5070 Ti; `DISPLAY3` 3440x1440 at 280 Hz, `DISPLAY2` 1440x2560 at 144 Hz but composited at 280), 100 Mbps ceiling, FEC floor 10%, 1400-byte datagrams. Present-to-received runs from the host's desktop present to the complete frame on the client, so it includes capture, convert, encode, packetizing, encryption and reassembly, but not decode. Both processes read the same clock, and the ping-based offset came out near zero.

| | Result |
|---|---|
| No loss, both streams | Present to received p50 3.8 ms, p99 4.6 ms on `DISPLAY3` (up to 258 fps at 65 Mbps); p50 2.9 ms, p99 5.6 ms on `DISPLAY2`. Packetizing and the network add 0.17 ms at p50. |
| 3% random loss (client drops datagrams) | 211 frames repaired by FEC, 2 lost and recovered by reference selection, no extra key frames. The rate stays at the ceiling; parity rises to 19%. |
| 10% random loss | 359 frames repaired, 33 lost, 32 recoveries, no extra key frames. Parity rises to 37%; the rate is cut to 85 Mbps. |
| Decoding | Every IVF the client wrote, at every loss rate, decodes in ffmpeg (D3D11VA) without errors. |
| Allocations | Host output threads (pipeline plus packetizer) allocate 0 B/s after a session's first second (56 to 112 B in it), JIT and NativeAOT. `VideoPacketizer` with `VideoReassembler` allocates nothing over 2000 frames with 1/7 losses (unit test). |
| NativeAOT | Agent and client publish without warnings; QUIC and pairing work in both. |
| Sessions | A second client is told the host is busy; an unknown client is refused while pairing is closed; a paired client reconnects without a PIN. |

## Findings

1. **NativeAOT publish leaves out `msquic.dll`.** `System.Net.Quic` reports `IsSupported = false` in a published AOT app until the DLL from the runtime pack sits next to it. `eng/Quic.targets` copies it after publish for any executable that imports it.
2. **Schannel needs the private key in a key container.** Identities are created with `CertificateRequest`, exported to PKCS#12 and loaded back from the file, which works for both QUIC server and client certificates.
3. **Windows reports ICMP port-unreachable as a reset on UDP sockets**, failing the next receive after the peer closes. `MediaSocket` turns this off with `SIO_UDP_CONNRESET`.
4. **The first ping's offset is off by up to half its round trip.** The first round trip on a fresh connection is slow while code warms up, and it skewed every frame's latency by 79 ms until the next ping half a second later. The client pings every 20 ms for its first 16 samples, takes the offset from the fastest round trip of the last 16, and records latency only once it has 4 samples.
5. **`Task.Delay(50)` waits about 62 ms** at the default timer resolution, so per-second rates computed from tick counts read 25% high. The session divides by measured elapsed time.
6. **Four reference frames are too few for recovery at 280 fps.** With two frames in flight and loss noticed when the next frame completes, the last good frame was often five frames back when the request arrived, and recovery fell back to a key frame (7 key frames at 10% loss). Eight references removed them.
7. **Treating every unrepaired frame as congestion collapsed the rate under random loss.** At 10% loss the rate fell from 100 to 5 Mbps in seven seconds without helping, since small frames with a single parity shard still lose two of three packets now and then. Only queue growth or loss above 10% cuts now.
8. **A stream started before the client registered it lost its key frame.** The client recovered (one extra key frame and five lost frames), but the host now starts each pipeline once the client's feedback lists the new stream.

## Open items

- Run between two machines on a wired LAN and on Wi-Fi, with real congestion, to tune the queue threshold and the recovery timers.
- Pace large frames: a key frame leaves at line rate as one burst, which a switch or Wi-Fi link may drop.
- Send tiles as they complete once a driver exposes subregion notifications (Phase 0 finding 7); frames go out whole until then.
- Move the control listener and pairing into the service (Phase 5), and show the PIN in a host UI instead of the agent log.
- Protect the host's private key (DPAPI or a restrictive ACL) when the installer creates the data folder (Phase 7).
- Input and audio datagrams (Phases 3 and 4) reuse the header and key scheme with their own types.
