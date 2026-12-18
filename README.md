# TabloTV

A native macOS app for watching live and recorded TV from a legacy Tablo DVR,
entirely over the local network — no tablotv.com account or cloud services involved.

> TabloTV is an independent project. It is not affiliated with, endorsed by,
> or supported by Tablo, Nuvyyo or Scripps. Tablo is a trademark of its owner.

There is also a feature-identical **Windows** version in [`windows/`](windows/),
built with C#/.NET 9, WPF and LibVLC, and shipped as a single self-contained
installer. See [windows/README.md](windows/README.md).

## How it works

Legacy Tablo devices (this one is a Tablo DUAL 128GB, firmware 2.2.x) expose a
local REST API on port **8885**:

- `GET /server/info` — device identity
- `GET /guide/channels`, `GET /recordings/airings` — lists of object paths
- `POST /batch` — bulk metadata lookup for a JSON array of paths
- `GET /views/livetv/channels/{id}?start=...&duration=...` — guide grid
  airings for one channel (the same endpoint the official apps' grid uses)
- `PATCH {airing path}` with `{"scheduled": true|false}` — schedule or
  cancel a recording
- `POST {path}/watch` — starts a session and returns an HLS `playlist_url`
  served by the device itself (port 80)
- `GET /images/{id}` — cover art / snapshots
- `DELETE {recording path}` — delete a recording

The app browses with URLSession and plays the HLS streams with AVKit's
`AVPlayerView` (AVPlayer handles HLS natively).

## Build & run

```sh
make run        # builds build/TabloTV.app and opens it
```

Requires Xcode (or Command Line Tools) with Swift 5.10+.

On first launch the app opens **TabloTV → Settings…** (⌘,) to ask for your
Tablo's IP address; you can change it there later.

## Notes

- The app bundle's `Info.plist` sets `NSAllowsArbitraryLoads` because the
  Tablo's API and streams are plain HTTP on the LAN; running the bare binary
  with `swift run` may hit App Transport Security blocks, so prefer the bundle.
- Live TV occupies one of the Tablo's two tuners while the player window is
  open; the tuner frees up shortly after the stream stops.
- Recordings resume from the saved watch position, and the app syncs the
  position back to the Tablo every 30 seconds (`PATCH {path}` with
  `{"position": n}`, the same call the official Kodi addon makes), so resume
  state is shared with official Tablo apps. Playing to the end marks the
  recording watched.
- Watch sessions need no explicit keepalive: the official client sends none,
  and active HLS segment fetching keeps the session alive. If a stream does
  die, the app re-requests a session (up to 3 times) and resumes — at the
  saved position for recordings, at the live edge for live TV.
- The build is a universal binary (arm64 + x86_64) but only ad-hoc signed.
  If you copy it to another Mac, clear quarantine first:
  `xattr -dr com.apple.quarantine TabloTV.app`.
