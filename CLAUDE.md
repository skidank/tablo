# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A native macOS SwiftUI app (SwiftPM executable, no Xcode project) for watching live and recorded TV from a **legacy Tablo DVR** entirely over the LAN — no tablotv.com services. The target device is a Tablo DUAL 128GB (firmware 2.2.60) at `192.168.50.27` (user-configurable via `@AppStorage("tabloHost")`).

## Build & run

```sh
make app    # swift build -c release (universal) + assemble build/TabloTV.app + ad-hoc codesign
make run    # make app + open the bundle
make clean
```

There are no tests. Quick compile check: `swift build`.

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
- **GuideView.swift** — EPG grid: fixed 2-hour window paged over 24h of loaded data; cells positioned proportionally in a `GeometryReader`/`ZStack` per row. Renders rows as soon as channels are known; cells fill in per-batch as guide data arrives.
- Watch positions sync **back to the Tablo** (`PATCH {path} {"position": n}` every 30s + on stop), so resume state is shared with official apps; `localPositions` overlays them until the next refresh.

## Tablo API knowledge (verified against the device)

- Local REST on `:8885`; HLS playlists served by the device on `:80`. `POST {item}/watch` → `playlist_url`.
- Live HLS is an event-style **growing** playlist: `EXT-X-MEDIA-SEQUENCE` stays 1 and 1-second byte-range segments accumulate into one growing `/stream/segw.ts` on the device's disk; everything since tune-in stays fetchable, and the tuner keeps transcoding while nothing is downloaded — so in-session pause/rewind works. Re-tuning the same channel can return the *same* variant playlist with the buffer intact (the buffer belongs to the tuner, not the session token), but don't rely on it — live playback always starts at the edge.
- The live buffer is **not unlimited**: with zero segment consumption it grew for ~32 min from tune-in, then the device tore the stream down (playlist → `404`, never a sliding window). A fresh `/watch` on the same channel then starts a new buffer, so a >30-min pause ends in PlayerScreen's auto-restart at the live edge. Officially-consumed streams run for hours, so the cap is presumably on un-consumed backlog, not stream lifetime.
- Watch sessions expire ~3.5 min after the last stream HTTP request (`expires` / `keepalive: 165` in the watch response). Fetching just the variant playlist every 60s keeps them alive indefinitely — verified for both live and recording sessions. AVPlayer stops fetching while paused (and its seekable ranges freeze — seeks clamp to the stale range until playback resumes), hence PlayerScreen's paused-only keepalive task and go-live re-seek.
- Guide grid: `GET /views/livetv/channels/{object_id}?start=YYYY-MM-DDTHH:MMZ&duration=secs` returns full airing objects (no batch needed) — **except sports events, which arrive without `airing_details`** (no time/duration); their full `/batch` objects have the times and must be merged in (see `TabloClient.guideAirings`).
- Datetimes come **without seconds** (`2026-06-11T19:00Z`); `TabloDates` handles both forms. Always UTC.
- Schedule one airing: `PATCH {airing path} {"scheduled": bool}`. A `"conflict"` schedule state is still scheduled — cancel paths must treat it as such.
- Series pass: `PATCH {show path} {"schedule": "all"|"new"|"none"}` (those exact strings; `record_new` etc. silently no-op). Scheduled list: `GET /guide/airings?state=scheduled` (+ `state=conflicted`).
- Mark watched: `PATCH {recording path} {"watched": true}`.
- This firmware has no `/recordings/movies/...` list endpoints — `/recordings/airings` is the only recordings list; movie/sports recordings differ in shape (`movie_airing`/`event` instead of `episode`), which the models tolerate via optionals.
