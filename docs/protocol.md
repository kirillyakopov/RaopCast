# How RaopCast streams audio

This document describes what RaopCast does on the wire and inside the PC. AirPlay 1 (RAOP) is not
publicly documented by Apple; everything here comes from public reverse-engineering work (see the
acknowledgements in the README) and from testing against real receivers.

## Audio path

```
Windows apps ──► playback device ──► WASAPI loopback capture (shared mode, 48 kHz float typically)
             ──► FrameRing (stereo float)
             ──► LiveSource: jitter buffer (target 40 ms) + clock-drift correction
             ──► SincResampler: 64-tap windowed sinc, variable ratio, → 44.1 kHz
             ──► 16-bit PCM, 352 frames per packet
             ──► RTP over UDP ──► speaker buffers "latency" frames, then plays
```

- **Capture** (`LoopbackCapture`): polls the WASAPI loopback client every few milliseconds and converts
  any mix format (float, 16/24/32-bit, mono or multichannel) to stereo float. When the default playback
  device changes, it follows. When Windows has no playback device at all, it reports `NoOutputDevice`.
- **Silence**: WASAPI loopback delivers nothing while no app plays. `LiveSource` then generates silence,
  so the RTP stream never stops and the speaker stays connected.
- **Drift correction**: the PC sound card clock and the speaker clock run at slightly different speeds
  (tens of ppm). `LiveSource` keeps an exponential moving average of the jitter-buffer fill level and
  nudges the resampler ratio (at most ±1000 ppm, usually a few ppm) to keep the fill at its target.
  This is inaudible, unlike dropping or duplicating samples.
- **Pacing** (`RaopSession` sender thread): packets are sent on a high-resolution timer
  (`QueryPerformanceCounter`, 1 ms system timer resolution) at exactly 44100/352 packets per second.
  After a stall longer than 500 ms the sender re-anchors its timeline and sends a fresh sync packet.

## Discovery

`MdnsBrowser` sends DNS-SD queries for `_raop._tcp.local` and `_airplay._tcp.local` on every IPv4
interface and parses PTR, SRV, TXT and A records. The RAOP TXT record tells which codecs (`cn`),
encryption types (`et`) and features the receiver supports and whether it needs a password (`pw`).
RAOP and AirPlay entries of the same device are merged by device ID.

## RTSP session

All requests carry `User-Agent: AirPlay/550.10`. HomePod answers `403 Forbidden` to unknown user agents.

| Step             | Purpose                                                                                    |
|------------------|--------------------------------------------------------------------------------------------|
| `OPTIONS`        | Connectivity check; also sent every 15 s as keep-alive                                     |
| `POST /auth-setup` | Optional, for receivers that require it (MFi devices)                                    |
| `ANNOUNCE`       | SDP describing the stream: `L16/44100/2` PCM, or uncompressed ALAC (`AppleLossless`)      |
| `SETUP`          | Exchanges UDP ports: audio, control and timing                                             |
| `RECORD`         | Starts the session with the first RTP sequence number and timestamp                       |
| `SET_PARAMETER`  | Volume, `-30.0` … `0.0` dB (`-144` = mute)                                                 |
| `TEARDOWN`       | Ends the session                                                                           |

Before it answers `SETUP`, HomePod synchronises its clock with the sender by sending NTP-style timing
requests to the sender's timing port. RaopCast therefore starts its timing responder before `SETUP`.
If no timing request ever arrives, a firewall is blocking inbound UDP (reported as
"Blocked by Windows Firewall").

## UDP channels

- **Audio** (to the speaker's server port): RTP, payload type 0x60 (0xE0 with the marker bit on the
  first packet), 352 stereo frames of big-endian 16-bit PCM or an uncompressed ALAC frame.
- **Control**: sync packets (type 0x54, first one with the extension bit set) every 125 packets. Each says
  "RTP timestamp *T − latency* is to be played at NTP time *now*", which is how the playback delay is set.
  The speaker sends retransmit requests (0x55) on the same channel; RaopCast answers from a history of
  recent packets (0x56).
- **Timing**: the speaker sends timing requests (0x52); RaopCast answers (0x53) with receive and transmit
  timestamps from a monotonic NTP clock.

## Latency

The requested latency is expressed in frames (`latency_ms × 44.1`) in the sync packets. The end-to-end
delay is that value plus the jitter buffer on the PC (about 40 ms), capture polling and the Windows
render buffer. RaopCast changes the latency by restarting the RTSP session (about a second of silence)
rather than shifting the timeline of a running stream.
