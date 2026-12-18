# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A native macOS SwiftUI app (SwiftPM executable, no Xcode project) for watching live and recorded TV from a **legacy Tablo DVR** entirely over the LAN — no tablotv.com services. Developed and tested against a Tablo DUAL 128GB (firmware 2.2.60). There is no default device address: the user enters it on first launch (`@AppStorage("tabloHost")`; Windows: `%APPDATA%\TabloTV\settings.json`).

## Build & run

```sh
make app    # swift build -c release (universal) + assemble build/TabloTV.app + ad-hoc codesign
make run    # make app + open the bundle
make clean
```

Quick compile check: `swift build`. Unit tests (no device needed): `swift test`.

App icon: `Support/Icon/AppIcon.svg` is the source; `Support/Icon/make-icns.sh` (needs `rsvg-convert`) regenerates the checked-in `Support/AppIcon.icns`. The Windows port draws the same design in `windows/tools/make-icon.py` — change both together.

Releases: pushing a `vX.Y.Z` tag runs `.github/workflows/release.yml` (tests, universal Mac app stamped via `make app VERSION=…`, Windows installer via `build.ps1` on a Windows runner) and creates a **draft** GitHub Release. Actions there are pinned by commit SHA.

**The app must run from the `.app` bundle, not `swift run`** — the Tablo speaks plain HTTP, and only the bundle's `Support/Info.plist` carries the App Transport Security exception (`NSAllowsArbitraryLoads`) that permits it.

## Verifying API behavior

The Tablo's local API (port 8885) is undocumented. Before coding against a new endpoint, verify it with `curl` against the live device (it's safe: schedule/position PATCHes are reversible — set, observe, revert). The authoritative reference for endpoint shapes is the official open-source Kodi addon: https://github.com/Nuvyyo/script.tablo (`lib/tablo/api.py`, `lib/tablo/grid.py`). Several "obvious" endpoint guesses 404 (e.g. there is **no keepalive endpoint** — active HLS segment fetching keeps watch sessions alive; the official client sends none).

## Architecture

Single module in `Sources/TabloTV/`. The flow: views → `AppModel` (one `@MainActor ObservableObject`, injected via `environmentObject`) → `TabloClient` (stateless struct, one instance per call site, built from the current host).

- **TabloClient.swift** — REST plumbing. Sanitizes user-entered hosts (strips scheme/path/port, builds via URLComponents — never force-unwrap a URL from user input). List endpoints return arrays of path strings; full objects come from `POST /batch` with a JSON array of paths. Decoding uses `convertFromSnakeCase` and the `Lossy<T>` wrapper so one malformed object can't sink a whole response.
- **AppModel.swift** — all published state. Two staleness-defense patterns to preserve:
  - `refresh()` keeps a cancellable `refreshTask` so a slow load for an old host can't overwrite newer data.
  - Guide loads are **generation-counted** (`guideGeneration`); in-flight loads from an older generation discard their writes. Host changes clear guide data and force-reload (`loadGuide(force: true)`).
- **PlayerScreen.swift** — single shared player window (`Window` scene id `"player"`), driven by `model.nowPlaying: WatchTarget?`; retunes via `.task(id:)`. Renders via an `AVPlayerLayer`-hosting `NSView` — **SwiftUI's `VideoPlayer` crashes at metadata-instantiation time in SwiftPM-built executables**, and `AVPlayerView` is also out: hiding its controls (`controlsStyle = .none`) forfeits PiP, while the raw layer feeds `AVPictureInPictureController` directly. All transport UI is the custom controls bar (play/pause, ±30s, scrubber, LIVE badge / go-live, captions/audio menu, volume, PiP, AirPlay, fullscreen); visibility is activity-based — a 1s heartbeat `.task` hides it after 3s idle unless paused, hovered, or mid-drag (a stored `Timer.publish` would be reset by scene re-inits — don't switch back). `start()` re-checks `Task.isCancelled` and `model.nowPlaying == target` after every `await` (channel-surf races); stream failures auto-restart with a fresh watch session, capped at 3 attempts (counter resets after 30s of healthy playback so by-design pause-teardowns can't exhaust it), never seeking live streams at (re)start — offsets aren't reliable across sessions. Live pause/rewind rides the Tablo's own buffer (growing playlist, see below), with two invariants: the live edge is wall-clock-extrapolated (`liveEdge`) and only re-anchored when the observed seekable range actually **grows** (while paused the playlist freezes, and a stale range must not clobber the edge), and go-live resumes playback first, then re-seeks as fresh playlist data extends the range (`goLiveUntil`). A keepalive task polls the variant playlist every 60s **while paused only** — during playback AVPlayer's own fetches keep the session alive.
- **LivePlaylistProxy.swift** — in-process HLS proxy bound to **loopback only** on `127.0.0.1`, used for **live only** (recordings play straight from the device). Makes live watchable over a high-latency link (VPN): AVPlayer talks to localhost, so its ~1s playlist reloads are free; the proxy fetches the Tablo playlist *incrementally* (`Range: bytes=<len>-`, append-only) and folds only the newly-arrived bytes into the served playlist (O(new), never re-parsed whole). The playlist is served **verbatim** (not windowed — a windowed/re-based `MEDIA-SEQUENCE` shifts the timeline under the scrubber). The win that mattered most: each 1s segment is a separate device request with a fixed ~250ms latency (not helped by keep-alive), so per-segment throughput (~5 Mbps) sits *below* the stream bitrate and playback falls behind; the `SegmentReader` actor instead reads the segment file **ahead of the play head in large batches** (~30 Mbps) into a bounded ring buffer and serves AVPlayer's small requests from it. It's **file-aware** (see the multi-`segw.ts` note below): each rewritten segment URI carries its own source file + byte range (`seg?s=…&o=…&l=…`, and `s` must match the Tablo host — no open relay); read-ahead follows whatever file the play head is in and re-anchors on rotation/seek, and anything not buffered (deep rewind, reader lag) falls back to a direct fetch so playback is always correct. `start()` is transactional (a bind failure leaks nothing). `AVPlayerItem.preferredForwardBufferDuration` is bumped to 30s as jitter insurance.
- **GuideView.swift** — EPG grid: fixed 2-hour window paged over 24h of loaded data; cells positioned proportionally in a `GeometryReader`/`ZStack` per row. Renders rows as soon as channels are known; cells fill in per-batch as guide data arrives.
- Watch positions sync **back to the Tablo** (`PATCH {path} {"position": n}` every 30s + on stop), so resume state is shared with official apps; `localPositions` overlays them until the next refresh.

## Windows port (`windows/`)

A feature-parity C#/.NET 9 WPF port lives in `windows/`, with its own
[README](windows/README.md). It is a **separate implementation, not a shared
core** — the two apps talk to the same device but share no code.

- **`windows/src/TabloTV.Core`** targets plain `net9.0` (no WPF), on purpose:
  it's the client, models, downloader and `LivePlaylistProxy`, so all of it
  builds and runs on macOS. `windows/tools/TabloTV.Probe` exercises it against a
  real device (`dotnet run -- <host> api|proxy|download-plan`) — that is how the
  port's networking gets verified without a Windows machine.
- **`windows/src/TabloTV.App`** is the WPF layer. `AppModel` keeps the same two
  staleness defences as the Swift one (cancel-and-replace refresh, generation-
  counted guide loads); `PlayerWindow` keeps the live-edge extrapolation,
  go-live pursuit, paused-only keepalive, and capped auto-restart.
- **Playback is LibVLC**, not Media Foundation: Windows' built-in HLS
  (`AdaptiveMediaSource`) does not handle `EXT-X-BYTERANGE` segments, which is
  exactly how the Tablo serves both live and recordings.
- **The whole thing cross-builds from macOS.** `windows/build.sh` publishes a
  self-contained `win-x64` binary (WPF compiles off-Windows thanks to
  `EnableWindowsTargeting`) and compiles the Inno Setup installer in Docker.
  Output: `windows/dist/TabloTV-Setup-<version>.exe`.
- Platform substitutions (no AirPlay; PiP becomes an always-on-top mini player)
  are listed in the Windows README — check there before "fixing" a difference.
- WPF/LibVLC gotchas, touchscreen rules and measured LibVLC behaviour live in
  [windows/DEVELOPMENT.md](windows/DEVELOPMENT.md) — read it before touching
  the player or UI.

## Tablo API knowledge (verified against the device)

- **Every request must carry a `User-Agent` header.** Without one the firmware
  answers `403 {"code":"forbidden", ... "User-Agent header missing or invalid"}`
  — on *all* endpoints, including `/images/{id}` and the `:80` streams. Any
  non-empty value is accepted. The macOS app never had to set this because
  URLSession supplies one; anything else (curl -H "User-Agent:", .NET
  `HttpClient`, WPF's remote `BitmapImage`) must set it explicitly or nothing
  works at all.
- Local REST on `:8885`; HLS playlists served by the device on `:80`. `POST {item}/watch` → `playlist_url`.
- Live HLS is an event-style **growing** playlist: `EXT-X-MEDIA-SEQUENCE` stays 1 and 1-second byte-range segments accumulate; everything since tune-in stays fetchable, and the tuner keeps transcoding while nothing is downloaded — so in-session pause/rewind works. Re-tuning the same channel can return the *same* variant playlist with the buffer intact (the buffer belongs to the tuner, not the session token), but don't rely on it — live playback always starts at the edge.
- **Segments span multiple `/stream/segw.ts?<token>` files, not one.** The device rotates to a fresh `segw.ts` (new token) roughly every ~300 segments (~5 min); the playlist references all of them via the per-segment URI, and **each file's `EXT-X-BYTERANGE` offsets restart at 0**. So a byte offset is only meaningful paired with its file's URI — never assume a single monotonic offset space across the playlist (doing so plays bytes from the wrong file → old content on the current timeline; this is what `LivePlaylistProxy` is careful about).
- The live buffer is **not unlimited**: with zero segment consumption it grew for ~32 min from tune-in, then the device tore the stream down (playlist → `404`, never a sliding window). A fresh `/watch` on the same channel then starts a new buffer, so a >30-min pause ends in PlayerScreen's auto-restart at the live edge. Officially-consumed streams run for hours, so the cap is presumably on un-consumed backlog, not stream lifetime.
- Watch sessions expire ~3.5 min after the last stream HTTP request (`expires` / `keepalive: 165` in the watch response). Fetching just the variant playlist every 60s keeps them alive indefinitely — verified for both live and recording sessions. AVPlayer stops fetching while paused (and its seekable ranges freeze — seeks clamp to the stale range until playback resumes), hence PlayerScreen's paused-only keepalive task and go-live re-seek.
- Guide grid: `GET /views/livetv/channels/{object_id}?start=YYYY-MM-DDTHH:MMZ&duration=secs` returns full airing objects (no batch needed) — **except sports events, which arrive without `airing_details`** (no time/duration); their full `/batch` objects have the times and must be merged in (see `TabloClient.guideAirings`).
- Datetimes come **without seconds** (`2026-06-11T19:00Z`); `TabloDates` handles both forms. Always UTC.
- Schedule one airing: `PATCH {airing path} {"scheduled": bool}`. A `"conflict"` schedule state is still scheduled — cancel paths must treat it as such.
- Series pass: `PATCH {show path} {"schedule": "all"|"new"|"none"}` (those exact strings; `record_new` etc. silently no-op). Scheduled list: `GET /guide/airings?state=scheduled` (+ `state=conflicted`).
- Mark watched: `PATCH {recording path} {"watched": true}`.
- This firmware has no `/recordings/movies/...` list endpoints — `/recordings/airings` is the only recordings list; movie/sports recordings differ in shape (`movie_airing`/`event` instead of `episode`), which the models tolerate via optionals.
