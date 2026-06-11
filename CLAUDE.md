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
- **PlayerScreen.swift** — single shared player window (`Window` scene id `"player"`), driven by `model.nowPlaying: WatchTarget?`; retunes via `.task(id:)`. Uses AppKit `AVPlayerView` via `NSViewRepresentable` — **SwiftUI's `VideoPlayer` crashes at metadata-instantiation time in SwiftPM-built executables**, do not switch back. `start()` re-checks `Task.isCancelled` and `model.nowPlaying == target` after every `await` (channel-surf races); stream failures auto-restart with a fresh watch session, capped at 3 attempts, never seeking live streams (offsets are meaningless across sessions).
- **GuideView.swift** — EPG grid: fixed 2-hour window paged over 24h of loaded data; cells positioned proportionally in a `GeometryReader`/`ZStack` per row. Renders rows as soon as channels are known; cells fill in per-batch as guide data arrives.
- Watch positions sync **back to the Tablo** (`PATCH {path} {"position": n}` every 30s + on stop), so resume state is shared with official apps; `localPositions` overlays them until the next refresh.

## Tablo API knowledge (verified against the device)

- Local REST on `:8885`; HLS playlists served by the device on `:80`. `POST {item}/watch` → `playlist_url`.
- Guide grid: `GET /views/livetv/channels/{object_id}?start=YYYY-MM-DDTHH:MMZ&duration=secs` returns full airing objects (no batch needed) — **except sports events, which arrive without `airing_details`** (no time/duration); their full `/batch` objects have the times and must be merged in (see `TabloClient.guideAirings`).
- Datetimes come **without seconds** (`2026-06-11T19:00Z`); `TabloDates` handles both forms. Always UTC.
- Schedule one airing: `PATCH {airing path} {"scheduled": bool}`. A `"conflict"` schedule state is still scheduled — cancel paths must treat it as such.
- Series pass: `PATCH {show path} {"schedule": "all"|"new"|"none"}` (those exact strings; `record_new` etc. silently no-op). Scheduled list: `GET /guide/airings?state=scheduled` (+ `state=conflicted`).
- Mark watched: `PATCH {recording path} {"watched": true}`.
- This firmware has no `/recordings/movies/...` list endpoints — `/recordings/airings` is the only recordings list; movie/sports recordings differ in shape (`movie_airing`/`event` instead of `episode`), which the models tolerate via optionals.
