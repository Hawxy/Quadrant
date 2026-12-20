# Transport: pairing, control and media

Phase 2 of the plan. The host agent's `serve` command waits for a client over QUIC, streams the monitors it asks for over UDP, and adapts each stream to the client's feedback. `tools/Quadrant.StreamClient` is a console client for testing the transport before the WinUI client exists.

## Components

| Project | Role |
|---|---|
| `Quadrant.Protocol` | Wire formats: media datagram headers, `FrameInfo`, feedback, recovery and status bodies, the control messages with their codec, and `ClipboardContent`. |
| `Quadrant.Transport` | `ReedSolomon` (FEC), `PacketCipher` (AES-GCM), `VideoPacketizer` and `VideoReassembler`, the host and client media channels, `BitrateController`, `Identity`, `TrustStore` and `SecureDirectory`, `PinPairing`, `ControlChannel`, `HostListener` and `HostConnector`, `ClipboardLink`, `HostAdvertiser` and `HostBrowser` (local network discovery). |
| `Quadrant.Host.Agent` | `serve`: one client session at a time. Each selected monitor's `StreamPipeline` sends through a `VideoPacketizer` on its output thread. |
| `tools/Quadrant.StreamClient` | Pairs, receives, prints per-stream statistics, writes IVF files, and can drop datagrams on purpose. |

The control listener runs in the agent. When the agent restarts (the service moves it to a new console session) or the network drops, the client reconnects by itself and keeps its windows (see [Reconnecting](#reconnecting)). So the listener does not need to outlive the agent, and the media path never has to pass through the service.

## Connection and pairing

QUIC (TLS 1.3, ALPN `quadrant/1`) on UDP 47600 carries one bidirectional control stream, and after authentication a unidirectional stream per clipboard (see [Clipboard](#clipboard)). The host refuses a connection whose first stream is not bidirectional. Both sides present self-signed ECDSA P-256 certificates. Trust is a pinned SHA-256 fingerprint, not a certificate chain:

- The host keeps its paired clients' certificates in the `Quadrant Clients` certificate store. A client whose certificate is there gets `Welcome`.
- The client keeps `hosts.txt`. It refuses a host it does not know, and then asks to pair (`Hello.RequestPairing`) even if the host already trusts it, because any host can say `Welcome`.
- Connecting to a paired host's card, or reconnecting, passes that host's fingerprint, and the client refuses any other certificate before saying `Hello` (`HostMismatchException`). Otherwise one paired host could answer at another's address, which a typed address, a changed lease or an unauthenticated discovery record can point anywhere.
- An unknown client is paired only while the host's pairing window is open. The window closes after 5 minutes, after 3 failed attempts (a wrong PIN, a canceled prompt or a dropped connection), and once a client pairs, so a PIN cannot be guessed by trying again and again. `serve --pairing auto` (the default) opens it at the start while no client is paired; `on` opens it with no time limit, though failed attempts still close it; `off` opens it only when asked.
- The service starts its agent with `--pairing off`, and its pipe opens pairing only for an elevated administrator: the app's Allow pairing runs `Quadrant.Host.Service.exe allow-pairing` through a UAC prompt, and a new install opens pairing as part of its own prompt (`install --allow-pairing`). A paired PC can answer UAC prompts through the SYSTEM agent, so unelevated code at the console must not be able to pair a client of its own. The PIN still shows to the person at the console, so code running as that user could read it while a window they opened lasts.
- The host makes up a PIN for each attempt and shows it only while that attempt runs: in the shell on the host, and in the agent's console or log. After `PairingRequired` the client keeps the connection open while the user reads the PIN and types it in (`HostConnector`'s `PinPrompt`); the host waits up to 2 minutes for it. Canceling the prompt closes the connection, which ends the attempt on the host.

`PinPairing` proves the six-digit PIN (20 bits) one bit per round, binding both certificate fingerprints as each side saw them. This is the passkey-entry scheme from Bluetooth Secure Simple Pairing, with HMAC-SHA256 commitments. Each round goes host commit, client commit, host opens, client opens. A side that sees a commitment fail stops before opening its own.

- **Wrong PIN or interception:** a client with the wrong PIN, or a machine in the middle (whose certificates differ on the two legs), fails at the first differing bit.
- **Guessing:** an attacker must commit to each bit before it can learn it, so it passes all 20 rounds with probability 2^-20.
- **Leaks:** a failed attempt reveals at most the bits before the failure. Every attempt has its own PIN, whatever the outcome of the last, and the host pairs one client at a time.

### Where identities and trust live

- **Certificates** sit in the Windows certificate store, and each data folder's `identity.txt` names its certificate by thumbprint. The private keys are CNG keys that cannot be exported.
  - The client's key is created in the TPM (Microsoft Platform Crypto Provider) when there is one, so it cannot be copied off the machine even by an administrator. It costs a TPM signature per handshake: a reconnect takes about 80 ms on loopback.
  - The host's key is in the software key storage provider, still not exportable, because Schannel cannot use a TPM key for the server side of a handshake (finding 9).
  - The agent the service starts runs as SYSTEM and keeps its certificate in the machine's store (`LocalMachine\My`), usable by SYSTEM and Administrators only. An agent started by hand, and every client, uses the user's store (`CurrentUser\My`).
- **Trust lists** decide who is trusted, so only their owner may change them.
  - The host's is the `Quadrant Clients` store, holding each paired client's certificate under the client's name (`CertificateTrustStore`). The SYSTEM agent uses the machine's store, which only SYSTEM and Administrators can change; an agent started by hand uses the user's.
  - The client's is `hosts.txt` in its data folder, one fingerprint and name per line (`FileTrustStore`).
- **Data folders** get an access list of their owner, SYSTEM and Administrators only, with inheritance cut off (`SecureDirectory`). A folder that another account created first, or a link to another folder, is refused, so nobody can plant files for the agent or service to read. ProgramData lets every user create folders, so `%ProgramData%\Quadrant` itself is secured before anything in it, by the installer and again whenever the service or agent opens a folder there.
- **Where the data folders are.** The SYSTEM agent uses `%ProgramData%\Quadrant\Host`, an agent started by hand `%LocalAppData%\Quadrant\Host`, and the client `%LocalAppData%\Quadrant\Client`.

### Session

After authentication the host sends `MonitorList`. On its first connection, the client may first send `MatchDisplays`, and the host answers with a new `MonitorList` and `DisplaysMatched` (see [displays.md](displays.md#matching-a-clients-monitors)). The client answers `StartStreams` with the monitor ids, its bitrate ceiling, FEC floor, datagram size and whether it shares its clipboard. The host then sends `SessionStarted` with the media port (control port + 1), two fresh AES-256 keys, one per direction, and whether the clipboard is shared: only when both ends allow it. Before it, a host that arranges its screens for the session (see [displays.md](displays.md#session-screens)) lists its monitors again, or sends a `Notice` when it could not arrange them. A `StreamStarted` per monitor follows. `Ping`/`Pong` on the control stream give the clock offset for latency figures, and `CursorShape`/`CursorState` carry the host's cursor.

During the session the client can change its streams:

- `OpenStream` adds a monitor, or replaces a running stream with another monitor.
- `CloseStream` ends one stream; the session goes on.
- `SetBitrate` moves the ceiling for all streams together. The rate jumps to it with the next feedback report.
- `SecureAttention` asks for Ctrl+Alt+Del on the host, which only a service can press (see [host.md](host.md#secure-desktop-and-ctrlaltdel)). The host answers with a `Notice` saying whether it could.

The host sends `MonitorList` again whenever its monitors change during a session (one attached, removed, moved or changed mode). It answers `Ping` at once while it opens or closes streams, which wait their turn on a queue of their own.

The host answers a replacement in order:

1. It creates the new pipeline first, so a monitor that fails to open leaves the old stream running.
2. It sends `StreamEnded` with `Replaced` set.
3. It sends `StreamStarted` naming the stream it replaces, and the client points the same window at the new stream.

A restart after a mode change works the same way, as do a monitor that comes back as another output and a GPU device loss. Problems that do not end the session, such as a monitor already streaming, come back as a `Notice`.

Stream ids go round and come back only after the other 255 have been used, so a late datagram of an old stream does not reach a new one. A reused id carries on from its last datagram number instead of starting at zero, since the header is the AES-GCM nonce and must never repeat under the session's key. The protocol version is 5.

### Clipboard

When the session shares the clipboard, each end sends its clipboard whole over a unidirectional QUIC stream of its own (`ClipboardLink`), so a large image never holds up control messages. Each end may have 4 open at once.

- **What is shared:** text, HTML, rich text, PNG and bitmaps (`CF_DIBV5`), up to 64 MiB together. Files and other formats are neither sent nor written, so a peer cannot put a file list on the clipboard.
- **When the host sends:** whenever another program changes its clipboard.
- **When the client sends:** when a stream window becomes active and the client's clipboard changed since it last sent, or when it changes while a stream window is active. So what was copied on this PC reaches the host only once the user switches to the host.
- **No echoes.** Writing what the peer sent makes the receiving end's own window the clipboard's owner, which its listener ignores. Neither end sends a clipboard whose SHA-256 matches the last one it sent or took, which also stops a client and host on the same PC from bouncing one clipboard back and forth.
- A newer clipboard aborts the transfer of an older one still on its way. A transfer that fails is skipped, except that the client sends its clipboard again once a dropped connection is back.
- `serve --clipboard off` turns sharing off on the host, and the client's "Share the clipboard" setting on the client.

### Reconnecting

The client treats a closed connection, and a host that has not answered a ping for 5 s, as a drop. The 5 s count starts once the host has answered its first ping. QUIC alone would notice a vanished host only after its 10 s idle timeout. An `ErrorMessage` from the host, or the user disconnecting, ends the session instead.

After a drop, `RemoteSession` keeps every window with its last picture and a notice, and connects to the same address again every second for up to a minute. It does not pair; a host that no longer knows the client, or a different host at that address, ends the session.

Once connected, it asks for the same monitors. Each new stream goes to the window that showed its monitor, and a window whose monitor the host no longer lists closes. The media channel keeps its socket and thread and takes the new session's port and keys (`ClientMediaChannel.Retarget`). Datagram numbers carry on, so the new session's replay check accepts them. Input events are numbered from the start again, so the new session never replays a click from the old one. Cursor ids start again too, so the client forgets its cached cursors.

On the host:

- **The same client connects again.** When a client connects while it still has a session (it lost the connection before the host noticed), the new connection replaces the old session at once instead of being turned away as busy. Clients are matched by certificate fingerprint.
- **The service stops the agent.** The service does this when it moves the agent to a new console session. The agent then closes its sessions without an `ErrorMessage`, so their clients reconnect to the agent that takes over. Stopped any other way, the agent says it is shutting down, and clients give up.

## Local network discovery

The host advertises `_quadrant._udp.local` through the Windows mDNS responder (`DnsServiceRegister`), and the client browses for it (`DnsServiceBrowse`, then `DnsServiceResolve` for each instance).

- **No new port or firewall rule.** Windows already owns UDP 5353 and its "mDNS (UDP-In)" rule is on for private networks, so the host is found there and stays silent on public ones.
- **Instance name.** The host's name plus the first 8 hex digits of its fingerprint, so two hosts with the same name stay apart.
- **TXT record.**
  - `v`: the protocol version.
  - `name`: the host's name.
  - `fp`: the full certificate fingerprint.
  - `pair`: `1` while the pairing window is open. The host registers again whenever pairing opens or closes.
- **Browsing.** One browse runs for as long as the client browses, started again only if Windows ends it. Every 5 s the client resolves each known host again, which also picks up a changed TXT record. A host that withdraws (a goodbye with TTL 0) disappears at once, and one that stops answering after 16 s.
  - The browse is not restarted on a schedule. Windows answers each browse notification on a thread-pool thread that calls the DNS Client service, and when the browse restarted every 5 s those calls piled up. A client open for 14 hours had 768 threads waiting on them for good.
  - No call into Windows is made while holding the browser's lock, which the UI thread takes to list the hosts. When the browse restarted under it, listing the hosts took up to 0.8 s, and the UI froze for as long as the DNS Client service took.
- **Trust.** Discovery is a hint only. Nothing in the advertisement is authenticated: connecting still checks the certificate against the paired fingerprint, or asks for the PIN. A forged advertisement can only cause a failed connection or a PIN prompt.
- **Opting out.** `serve --discovery off` turns advertising off.

## Media datagrams

Every datagram starts with a 12-byte header: type, stream, version, a reserved byte and a 64-bit sequence number. Each sender numbers its own (type, stream) pair from zero, so under the session's per-direction key the header is unique and serves as the AES-GCM nonce. The whole plaintext header is authenticated, and the 16-byte tag follows the ciphertext.

| Type | Direction | Body |
|---|---|---|
| `Video` (1) | host → client | 20-byte shard header (frame, payload length, block's first shard, shard index, data and parity counts), then one shard |
| `StreamStatus` (2) | host → client | newest frame sent, every ~50 ms per stream (from the host's media receive thread) |
| `Hello` (16) | client → host | client time; every 50 ms until media arrives, then every second |
| `Feedback` (17) | client → host | per stream every 50 ms: packets received and lost, frames completed, repaired and lost, queue delay, bytes |
| `Recovery` (18) | client → host | the newest lost frame and the last good frame |
| `Input` (19) | client → host | the newest 16 keyboard and mouse events, plus the full key and button state (see [client.md](client.md)) |

The host learns the client's media address from its first datagram that authenticates, so the client needs no open inbound port and simple NAT works. Client datagrams must have rising sequence numbers per type, which stops replays.

A frame's payload is a 24-byte `FrameInfo` (reference frame, or -1 for a key frame, then present and output times on the host clock) followed by the temporal unit. The payload is cut into the fewest shards that fit the datagram size (1400 bytes by default), each the same length, so padding is under one byte per shard. Shards are grouped into Reed-Solomon blocks of at most 255 shards, parity included. Each block gets parity equal to its FEC percentage, rounded up, and at least one shard. The packetizer sends each block's data shards, then computes and sends its parity. Every datagram of a frame has the same length, so they leave in batches of up to 64 KB, one call each, which the stack splits into datagrams (UDP segmentation offload); a stack that refuses the option gets them one at a time. On loopback, a frame of 190 datagrams takes about 400 µs to send this way against 750 µs one at a time. The media socket is non-blocking: a receive takes a datagram that is already queued and polls only when none is.

## Loss handling

- **FEC.** A systematic Reed-Solomon code over GF(2^8) with a Cauchy parity matrix, so any `k` of a block's `k + m` shards rebuild it. Multiplying a shard by a constant uses nibble tables looked up with byte shuffles (AVX2, SSSE3 or NEON). Decoding solves only for the missing shards: the syndromes of the chosen parity shards, then an `e x e` inverse.
- **Loss detection.** The host sends frames in order, so a frame is lost when a later frame completes first. A frame that nothing follows (an idle monitor) is lost once the host's `StreamStatus` reports it sent and no datagram has arrived for 10 ms.
- **Delivery.** Frames are delivered in order and only with their reference chain intact: a key frame, or a frame whose reference was delivered. Frames predicting from a lost frame are discarded rather than decoded into corruption.
- **Recovery.** A loss sends `Recovery` with the newest lost and the last good frame, repeated every 40 ms until a good frame arrives, at most once per 40 ms during a burst. The host predicts the next frame from the last good frame (reference selection; finding 5 of Phase 0 ruled out intra refresh). The encoder keeps 7 reference frames, so at 280 fps a report that arrives several frames late still avoids a key frame. On an idle monitor the pipeline encodes the previous image again so the recovery goes out at once. The host ignores reports for frames it has already recovered past.

## Bitrate control

`BitrateController` owns the session's total rate, starting at the lower of the host's `--max-mbps` and the client's ceiling, and splits it across streams by pixel rate.

- **Cut:** the one-way delay rising more than 10 ms above its recent minimum for two feedback intervals, or smoothed loss above 10%, cuts the rate by 15%, at most every 300 ms. The minimum covers the last five to ten seconds of frames. After an idle gap longer than that, the client starts a new minimum, since the two clocks drift apart (100 ppm is 12 ms over two minutes).
- **Climb:** one second after the last cut, the rate climbs about 10% a second.
- **Random loss:** loss between 2% and 10% neither cuts the rate nor stops it climbing back to where queue growth cut it from, since random loss is neither relieved by sending less nor caused by sending more. It does stop the rate climbing past a level that loss above 10% cut it to.
- **Parity:** follows smoothed loss, from the client's floor up to 50%.

## Running

```
Quadrant.Host.Agent serve [--port 47600] [--pairing auto|on|off] [--discovery on|off] [--clipboard on|off] [--max-mbps 100] [--data DIR]
Quadrant.StreamClient connect <host[:port]> [--monitors all|0:0,...] [--mbps 100] [--fec 10] [--seconds N] [--out DIR] [--drop 0.03]
Quadrant.StreamClient discover [--seconds N]
Quadrant.StreamClient hosts
```

Across machines, the host needs inbound UDP 47600 and 47601 open in its firewall. The service runs `serve` by default (`Agent:Arguments` in `appsettings.json`).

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
| Identities | Both sides create non-exportable keys (the client's in the TPM) and pair and reconnect over QUIC with them (unit test); exporting the private key fails. |
| Discovery | A browser finds an advertised host within a second and sees its pairing flag change; every browse and resolve call is released (unit test). The agent was found, paired through the discovered address and then listed as paired, JIT and NativeAOT. |
| Changing streams | Switching a window to the other monitor, adding a monitor in a new window and closing one window each took effect at once on the host, as did a new bitrate ceiling. |
| Reconnecting | Killing the agent mid-stream: the client noticed after 5 s, and reconnected about 5 s later once a new agent (started 3 s after the kill) was up. It then streamed again at about 250 fps without pairing. Killing the client and starting it again within a second: the host handed the session to the new connection at once. |

## Findings

1. **NativeAOT publish leaves out `msquic.dll`.** `System.Net.Quic` reports `IsSupported = false` in a published AOT app until the DLL from the runtime pack sits next to it. `eng/Quic.targets` copies it after publish for any executable that imports it.
2. **Schannel needs the private key in a key container.** A stored identity's key is a named, persisted CNG key; a test identity is exported to PKCS#12 and loaded back.
3. **Windows reports ICMP port-unreachable as a reset on UDP sockets**, failing the next receive after the peer closes. `MediaSocket` turns this off with `SIO_UDP_CONNRESET`.
4. **The first ping's offset is off by up to half its round trip.** The first round trip on a fresh connection is slow while code warms up, and it skewed every frame's latency by 79 ms until the next ping half a second later. The client pings every 20 ms for its first 16 samples, takes the offset from the fastest round trip of the last 16, and records latency only once it has 4 samples.
5. **`Task.Delay(50)` waits about 62 ms** at the default timer resolution, so per-second rates computed from tick counts read 25% high. The session divides by measured elapsed time.
6. **Four reference frames are too few for recovery at 280 fps.** With two frames in flight and loss noticed when the next frame completes, the last good frame was often five frames back when the request arrived, and recovery fell back to a key frame (7 key frames at 10% loss). Eight references removed them.
7. **Treating every unrepaired frame as congestion collapsed the rate under random loss.** At 10% loss the rate fell from 100 to 5 Mbps in seven seconds without helping, since small frames with a single parity shard still lose two of three packets now and then. Only queue growth or loss above 10% cuts now.
8. **A stream started before the client registered it lost its key frame.** The client recovered (one extra key frame and five lost frames), but the host now starts each pipeline once the client's feedback lists the new stream.
9. **Schannel rejects a TPM key on the server side.** A QUIC handshake whose host certificate had a TPM (Platform Crypto Provider) key failed with the TLS alert `UserCanceled`; a TPM key on the client side works. The host keeps a non-exportable software key.
10. **The DNS service structures depend on the CPU architecture**, so CsWin32 will not generate them for AnyCPU. The transport generates them for x64 (`CsWin32PlatformTarget`), whose layout ARM64 shares.
11. **Resolving the host from the same machine gave its Tailscale address** (100.x), the first IPv4 address the responder had. Across a LAN the responder should answer with the address of the interface the query came in on; this needs checking with two machines.

## Open items

- Run between two machines on a wired LAN and on Wi-Fi, with real congestion, to tune the queue threshold and the recovery timers.
- Pace large frames: a key frame leaves at line rate as one burst, which a switch or Wi-Fi link may drop.
- Send tiles as they complete once a driver exposes subregion notifications (Phase 0 finding 7); frames go out whole until then.
- Let the shell show the PIN for the service's agent. Its status file is in `%ProgramData%\Quadrant\Host`, which only SYSTEM and Administrators can read, so for now its PIN is only in the agent's log.
- Reconnect across a change of the host's address: the client reconnects to the address it had, not through discovery.
- Check which address discovery resolves to between two machines, and on hosts with VPN adapters.
- Try a TPM key for the host once Schannel can use one for the server side, or when the service runs on a machine-key path that might behave differently.
- Audio datagrams (Phase 4) reuse the header and key scheme with their own type; see [audio.md](audio.md).
