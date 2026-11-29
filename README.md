# <img src="docs/icon.png" width="36" height="36" alt="" /> RaopCast

Stream **all Windows system audio** to AirPlay (RAOP / AirPlay 1) speakers such as **HomePod mini**,
with a playback delay you choose: down to about 0.1 s instead of the usual 1–2 s.
Works with HomePod software 27.

<p align="center"><img src="docs/screenshot.png" alt="RaopCast main window" width="392" /></p>

- Captures everything Windows plays (WASAPI loopback), no virtual driver needed if you have any playback device
- Finds AirPlay speakers on your network automatically (HomePod, AirPort Express, AirPlay receivers of other brands)
- Latency slider from 100 to 2000 ms, volume control, level meter, connection status
- Lives in the notification area, connects automatically at startup if you want, no administrator rights
- Single `.exe`, no installation

> **Status:** first public release. Tested with HomePod mini on HomePod software 27.2.1 at 100 ms latency;
> other receivers should work but are untested.

## Requirements

- Windows 10 or Windows 11, 64-bit
- An AirPlay speaker on the same local network as the PC
- A playback device in Windows whose sound RaopCast can capture (see [troubleshooting](#no-playback-device)).
  It does not need to be connected to anything: a motherboard S/PDIF or HDMI output works fine.

## Installation

1. Download `RaopCast.exe` from the [latest release](../../releases/latest).
2. Put it anywhere (for example `%LOCALAPPDATA%\Programs\RaopCast`) and run it.
3. When Windows asks whether RaopCast may communicate on the network, click **Allow**.
   The speaker synchronises its clock with the PC over UDP; without this permission it never starts playing.

The download is self-contained: the .NET runtime is included. Windows SmartScreen may warn about an
unrecognised app because the executable is not code-signed; choose **More info → Run anyway**.
You can compare the file against `SHA256SUMS.txt` from the release with `Get-FileHash RaopCast.exe`.

## Usage

1. Start RaopCast. Speakers found on the network appear in **Speaker** (click **↻** to search again).
2. Leave **Source** on *Windows default* unless you want to capture a specific playback device.
3. Click **Connect**. Everything Windows plays now comes out of the speaker.
4. Closing the window keeps RaopCast running in the notification area. Right-click the tray icon to exit.

Options:

- **Connect automatically at startup** reconnects to the last speaker when RaopCast starts.
- **Start with Windows (in tray)** adds RaopCast to your user's startup programs (no admin rights).
- If another device (an iPhone, a Mac) starts playing to the speaker, RaopCast steps aside and disconnects.
  After network errors it reconnects by itself.

Settings are stored in `%APPDATA%\RaopCast\settings.json`, logs in `%APPDATA%\RaopCast\logs`.

### Command line

`raopcast-cli.exe` (also in the release) is useful for testing and troubleshooting:

```powershell
raopcast-cli discover --raw                              # list speakers and their capabilities
raopcast-cli play --device "Living Room" --tone 440      # test tone
raopcast-cli stream --device "Living Room" --latency 300 # stream system audio; +/- volume, [ ] latency
raopcast-cli sources                                     # list capturable playback devices
raopcast-cli --help
```

## Latency tuning

The **Latency** slider sets how far ahead of playback the speaker buffers audio. Lower means less lag
between picture and sound, but less room for Wi-Fi hiccups.

| Setting      | Typical use                                                              |
|--------------|--------------------------------------------------------------------------|
| 100–200 ms   | Video and games on a good network (PC on Ethernet or strong 5 GHz Wi-Fi) |
| 300–500 ms   | Default; reliable on most Wi-Fi networks                                 |
| 1000–2000 ms | Music only, or a weak or busy network                                    |

The total delay is the setting plus a few tens of milliseconds for capture and buffering on the PC.
Changing the slider while connected restarts the session (about a second of silence).

To measure the real delay, click **Latency test** in the main window. Every second the test window
flashes and a click plays through the whole path to the speaker. Film the screen and the speaker
together with a phone in slow motion and count the frames between flash and click, or lower the
latency by ear until the click feels close to the flash without the sound stuttering.

## Troubleshooting

### No playback device

RaopCast records what Windows sends to a playback device. If the PC has no sound output at all
(no audio chip, all devices disabled), there is nothing to capture and RaopCast shows a warning.
Install a virtual audio device such as [VB-Cable](https://vb-audio.com/Cable/), set **CABLE Input**
as the default playback device in Windows sound settings (or select it as **Source**), and reconnect.

### Speaker not found

- The PC and the speaker must be on the same network and subnet. Guest networks and client
  isolation on the router block discovery.
- Discovery uses multicast DNS (UDP 5353). Some routers and mesh systems filter multicast between
  Wi-Fi and Ethernet; try with the PC on the same Wi-Fi.
- Run `raopcast-cli discover --raw` to see what the network reports.
- On HomePod check the Home app: **Home Settings → Speakers & TV → Allow Speaker & TV Access**
  should be *Everyone* or *Anyone on the Same Network*.

### "Blocked by Windows Firewall"

The speaker never answered because its clock-sync requests could not reach the PC. Allow RaopCast in
**Windows Security → Firewall & network protection → Allow an app through firewall** for the profile
of your network. If your home network is marked *Public*, consider switching it to *Private*
(**Settings → Network & internet → Wi-Fi → your network**).

### Stuttering or dropouts

- Raise the latency (try 500 ms and go down from there).
- Prefer Ethernet for the PC, or 5 GHz Wi-Fi close to the router.
- The status line shows *underruns* (the PC did not deliver audio in time) and *resent*
  (packets lost on the network and sent again). Rising *resent* points to the network,
  rising *underruns* to the PC (high CPU load, power saving).
- Check the logs (**Open log folder**) for warnings.

### Error messages

| Message                         | Meaning                                                                                   |
|---------------------------------|-------------------------------------------------------------------------------------------|
| *The speaker is busy (453)*     | Another device is playing to it, or a previous session has not timed out yet. Wait ~30 s. |
| *Refused the connection (403)*  | Check *Allow Speaker & TV Access* in the Home app (see above).                            |
| *Requires pairing (470 / 401)*  | The receiver needs a password or HomeKit pairing, which RaopCast does not support yet.    |
| *Did not respond (timeout)*     | Speaker offline, asleep or unreachable; check the network and the firewall.               |

The log explains every RTSP error the speaker returns in more detail.

## Building from source

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows.

```powershell
git clone https://github.com/<owner>/RaopCast.git
cd RaopCast
dotnet build RaopCast.slnx
dotnet run --project src/RaopCast.App                    # tray app
dotnet run --project src/RaopCast.Cli -- discover        # command line
./build/publish.ps1                                      # single-file executables in ./artifacts
```

Project layout:

| Path                  | Contents                                                                       |
|-----------------------|--------------------------------------------------------------------------------|
| `src/RaopCast.Core`   | mDNS discovery, RTSP/RAOP sender, WASAPI capture, resampler, streaming engine |
| `src/RaopCast.App`    | Windows Forms tray application (`RaopCast.exe`)                                |
| `src/RaopCast.Cli`    | Command-line tool (`raopcast-cli.exe`)                                         |
| `docs/`               | Protocol and design notes                                                      |
| `build/`              | Publish script used by CI                                                      |

See [docs/protocol.md](docs/protocol.md) for how the audio gets to the speaker.

## Acknowledgements

RaopCast is written from scratch, guided by the public documentation and source of these projects:

- [NAudio](https://github.com/naudio/NAudio) (MIT): WASAPI access, used as a library
- [pyatv](https://github.com/postlund/pyatv) (MIT): AirPlay protocol documentation
- [PipeWire](https://gitlab.freedesktop.org/pipewire/pipewire) RAOP sink (MIT): reference for the RAOP handshake
- [shairport-sync](https://github.com/mikebrady/shairport-sync) and the
  [Unofficial AirPlay Protocol Specification](https://nto.github.io/AirPlay.html): receiver-side behaviour and packet formats
- [libraop](https://github.com/philippe44/libraop) (MIT) and [OwnTone](https://github.com/owntone/owntone-server):
  further reference implementations (no code copied)

## Disclaimer

This project is not affiliated with, endorsed by, or sponsored by Apple Inc.
AirPlay, HomePod and HomeKit are trademarks of Apple Inc., registered in the U.S. and other countries.
All other trademarks are the property of their respective owners.

## License

[MIT](LICENSE)
