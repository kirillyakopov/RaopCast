# Changelog

All notable changes to this project are documented in this file.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.1] - 2026-11-29

### Added
- Application icon for `RaopCast.exe`, the window and the taskbar (the tray icon still shows the connection state).
- Screenshot in the README.

## [0.1.0] - 2026-11-29

First public release.

### Added
- Console tool `raopcast-cli` with a `discover` command: finds AirPlay audio receivers via mDNS/DNS-SD
  (`_raop._tcp` and `_airplay._tcp`) and prints name, address, port, codecs, encryption and status flags.
- RAOP (AirPlay 1) sender: RTSP handshake (OPTIONS, optional auth-setup, ANNOUNCE, SETUP, RECORD,
  SET_PARAMETER volume, TEARDOWN), RTP audio as uncompressed PCM or ALAC, sync packets that set the
  playback delay, NTP timing responder, packet retransmission and RTSP keep-alive.
- `play` command: sends a sine test tone or a WAV file to a receiver with configurable latency and volume.
- Live system audio: WASAPI loopback capture (shared mode) of the default or a selected playback device,
  64-tap windowed-sinc resampling to 44.1 kHz, small jitter buffer with smooth clock-drift correction,
  and generated silence while nothing is playing.
- `stream` and `sources` CLI commands; live volume (+/-) and latency ([ ]) keys.
- Windows tray app `RaopCast.exe`: speaker and source selection, latency and volume sliders, level meter,
  connect/disconnect, status, auto-connect, start with Windows, settings in `%APPDATA%\RaopCast`.
- Latency test window: a white flash and a click once a second; the click is played on the captured
  playback device, so the delay between flash and sound is the real end-to-end latency.
- Automatic reconnect after network errors; a speaker taken over by another device is left alone.
- Clear error when Windows Firewall blocks the speaker's clock-sync traffic.
- Asynchronous file logging to `%APPDATA%\RaopCast\logs`.

### Fixed
- Tray app raised `CultureNotFoundException` when the keyboard layout was not English
  (globalization-invariant mode is now off for the app; formatting stays culture-independent).
