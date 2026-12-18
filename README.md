# TabloTV

Native macOS and Windows apps for watching live and recorded TV from a
**legacy Tablo DVR**, entirely over your local network. No tablotv.com account
or cloud service is involved.

> TabloTV is an independent project. It is not affiliated with, endorsed by,
> or supported by Tablo, Nuvyyo or Scripps. Tablo is a trademark of its owner.

## Features

- **Guide**: a scrollable program grid for the next 24 hours, built from the
  guide data already on your Tablo.
- **Live TV** with pause and rewind over everything since you tuned in, and a
  one-click jump back to live.
- **Recordings**: play, resume where you left off, mark watched, delete. Resume
  positions sync back to the Tablo, so they are shared with the official apps.
- **Scheduling**: record a single airing, or set a series pass (all episodes or
  new only) from the guide. Upcoming recordings and conflicts have their own list.
- **Downloads**: save a recording to disk as `.ts`, converted to `.mp4`
  automatically if [ffmpeg](https://ffmpeg.org) is installed.
- **Player**: captions and audio-track selection, volume, full screen, Picture in
  Picture (an always-on-top mini player on Windows), and AirPlay on macOS.
- **Storage**: the sidebar shows how full the Tablo's drive is.
- **Works over a VPN**: live TV is buffered ahead so it keeps up on slower,
  high-latency links.

## Requirements

- A **legacy Tablo** DVR, the generation with a local API on port 8885 (for
  example the Tablo DUAL or QUAD) on 2.2.x firmware. Developed and tested on a
  Tablo DUAL 128GB with firmware 2.2.60; other legacy models should work but are
  untested. Newer 4th-generation Tablo devices use a different API and are
  **not** supported.
- **macOS 14 (Sonoma) or later**, Apple Silicon or Intel; or **Windows 10 or 11**
  (64-bit).
- The computer must be able to reach the Tablo: on the same network, or over a
  VPN into it.

## Install

Download the latest build from the
[Releases page](https://github.com/skidank/tablo/releases).

**macOS**: unzip `TabloTV-macOS-<version>.zip` and move `TabloTV.app` to
Applications. The app isn't notarized by Apple, so the first launch is blocked
("Apple could not verify…"). Either open **System Settings → Privacy & Security**,
scroll down and click **Open Anyway**, or run once in Terminal:

```sh
xattr -dr com.apple.quarantine /Applications/TabloTV.app
```

**Windows**: run `TabloTV-Setup-<version>.exe`. It installs for the current user
only and needs no admin rights. The installer isn't code-signed, so SmartScreen
shows "Windows protected your PC": choose **More info → Run anyway**.

## First launch

The app opens **Settings** and asks for your Tablo's IP address (on macOS,
**TabloTV → Settings…** or ⌘, to change it later; on Windows, the gear icon).

To find the address, look in your router's list of connected devices for one
named Tablo. Giving the Tablo a fixed
address (a DHCP reservation) in your router saves re-entering it if it changes.

On macOS, allow the **Local Network** prompt the first time; without it the app
cannot reach the Tablo.

## Troubleshooting

- **"Not connected" or a connection error**: check the address in Settings, and
  that the computer can reach the Tablo (try `http://<tablo-ip>:8885/server/info`
  in a browser; it should return a short JSON description of the device).
- **macOS connects to nothing even with the right address**: Local Network
  access was denied. Turn TabloTV on in **System Settings → Privacy & Security →
  Local Network**.
- **Live TV won't start**: each live stream uses one of the Tablo's tuners. If
  they are all busy recording or streaming to other devices, live TV can't tune.
  A tuner is freed shortly after a player window closes.
- **Live TV after a long pause**: the Tablo keeps about 30 minutes of an
  unwatched live buffer. Pause longer than that and the app restarts the
  stream at the live edge.
- **Downloads stay `.ts`**: ffmpeg wasn't found. Install it (`brew install
  ffmpeg` on macOS, `winget install Gyan.FFmpeg` on Windows) and new downloads are
  converted to `.mp4`. The `.ts` files play fine as they are.

## Building from source

### macOS

Requires Xcode 16 or later (Swift 5.10+).

```sh
make run      # build build/TabloTV.app (universal) and open it
make app      # build only; `make app VERSION=1.2.3` stamps a version
swift test    # unit tests, no device needed
make clean
```

Run the app from the `.app` bundle, not with `swift run`. The Tablo speaks plain
HTTP, and only the bundle's `Info.plist` carries the App Transport Security
exception that allows it.

The app icon's source is `Support/Icon/AppIcon.svg`; `Support/Icon/make-icns.sh`
(needs `rsvg-convert`) regenerates `Support/AppIcon.icns`.

### Windows

The Windows app is C#/.NET 9 with WPF and LibVLC, and cross-builds from macOS or
Linux as well as on Windows. See [windows/README.md](windows/README.md).

### Releases

Pushing a version tag (`git tag v1.2.3 && git push origin v1.2.3`) runs
[`.github/workflows/release.yml`](.github/workflows/release.yml): it runs the
tests, builds both apps, and attaches them to a **draft** GitHub Release, which
is published by hand after a check.

## How it works

Legacy Tablo devices expose an undocumented REST API on port **8885**; the
official open-source [Kodi add-on](https://github.com/Nuvyyo/script.tablo) is
the best reference for it. The apps use:

- `GET /server/info`, `GET /server/harddrives`: device identity and storage
- `GET /guide/channels`, `GET /recordings/airings`: lists of object paths
- `POST /batch`: bulk metadata for a JSON array of paths
- `GET /views/livetv/channels/{id}?start=...&duration=...`: guide airings for
  one channel
- `PATCH {airing path}` with `{"scheduled": true|false}`: schedule or cancel a
  recording; `PATCH {show path}` with `{"schedule": "all"|"new"|"none"}`: series
  passes
- `PATCH {recording path}` with `{"position": n}` or `{"watched": true}`: resume
  position and watched state
- `POST {path}/watch`: starts a session and returns an HLS playlist served by
  the device on port 80
- `GET /images/{id}`: artwork
- `DELETE {recording path}`: delete a recording

On macOS, playback uses AVFoundation (`AVPlayer` with a custom controls bar).
Live TV goes through a small HLS proxy inside the app, bound to `127.0.0.1`
only, which reads ahead of the play head in large batches so playback keeps up
over high-latency links. Recordings play straight from the device. The Windows
app uses LibVLC and the same proxy design.

[CLAUDE.md](CLAUDE.md) has detailed architecture notes and device behaviour
verified against real hardware.

## License

[MIT](LICENSE). The Windows installer also bundles third-party components under
their own licenses; see
[windows/THIRD-PARTY-NOTICES.txt](windows/THIRD-PARTY-NOTICES.txt).
