# External Guide Data Source

> **Status: proposal, not implemented.** This is a design for a possible future
> feature. Nothing described here exists in the apps today.

## Goal

Make TabloTV's guide independent of the Tablo device's own cloud-sourced guide
data, so the app keeps showing a usable program grid — and ideally keeps
recording — even if the legacy guide-data service (originally Nuvyyo, now
Scripps) degrades, lapses, or is shut off.

Today every program cell in the grid comes from the device, which fetches its
EPG from `api.tablotv.com` on a schedule we don't control. There is **no REST
endpoint on the device (port 8885) to change that source** — it's baked into
the firmware. The only writable guide-related state is read-only status
(`/server/guide/status`) and subscription flags (`/account/subscription`).

So we can't repoint the *device*. What we *can* do is repoint the *app*: fetch
EPG from a source we control (an XMLTV feed first, Schedules Direct later) and
render it in the existing grid. The device is still used for everything it
uniquely owns — the channel lineup, tuning, live HLS streams, and recordings.

## What this does and doesn't buy us

| Capability | Depends on | Works with external guide? |
|---|---|---|
| Channel lineup | device `/guide/channels` | Yes — unchanged |
| Watch live | device tune via `channel.path` | Yes — needs no guide data at all |
| See what's on / coming up | **guide data** | **Yes — this is the win** |
| Play existing recordings | device `/recordings/airings` | Yes — unchanged |
| Schedule a future recording | device **airing object path** | **Partial — see Constraint** |

### The core constraint

The device schedules a recording by `PATCH`-ing a specific **airing object
path** it already knows about (`TabloClient.setScheduled`,
`Models.GuideAiring.path`). An XMLTV program has no such path — it's just a
title, channel, start, and duration. You cannot hand the Tablo a row it has
never heard of and ask it to record it through the documented API.

Therefore external guide data gives us **display + live independence
immediately**, but **recording from external-only cells requires extra work**
(Phase 2). We design for that split explicitly rather than pretending one EPG
swap solves everything.

## Non-goals

- **Repointing the device firmware** (DNS hijack of `api.tablotv.com`,
  mock cloud server). That's a network/firmware project, out of scope for the
  app. This design keeps the *app* working regardless of what the device's
  guide does; it does not try to feed the device.
- Replacing recording playback, tuning, or the streaming path — all of that
  already runs over the LAN and is unaffected.
- Building our own scheduling/conflict engine.

## Architecture

### Provider abstraction

Introduce a `GuideProvider` protocol and route the guide load through it. The
current device behavior becomes one implementation; external sources are
others. `AppModel.performGuideLoad` is the only call site that changes.

```swift
// GuideSource.swift (new)
protocol GuideProvider {
    /// Airings on one channel within [start, start+duration].
    func airings(for channel: GuideChannel,
                 start: Date,
                 durationSeconds: Int) async throws -> [GuideAiring]
}
```

- `TabloGuideProvider` — wraps today's `TabloClient.guideAirings(channelId:…)`
  verbatim (including the sports `/batch` merge). Default; zero behavior change.
- `XMLTVGuideProvider` — parses an XMLTV document and emits airings.
- (later) `SchedulesDirectProvider` — native JSON client.
- (later) `MergedGuideProvider` — external metadata for *display*, device paths
  for *recording* where the two overlap (see Phase 2).

`AppModel` gains:

```swift
@Published var guideProvider: GuideProvider = TabloGuideProvider(client: …)
```

and `performGuideLoad` calls `guideProvider.airings(for:start:durationSeconds:)`
in place of the direct client call. The per-channel concurrency, generation
guard, and progressive publishing all stay exactly as they are — the grid
fills in channel-by-channel regardless of source.

### Data-model change: synthesizable airings

`GuideAiring` is currently `Decodable`-only and its `path` doubles as both
**identity** (`id`) and **device record handle**. External airings have an
identity but no device handle. Split those two roles:

```swift
struct GuideAiring: Decodable, Identifiable {
    // Stable identity for SwiftUI. Device airings use their object path;
    // external airings synthesize one, e.g. "xmltv:<chId>:<startEpoch>".
    let id: String

    // The device object path, when this airing is one the Tablo knows about.
    // nil for external-only programs — recording is disabled for those.
    var recordingPath: String?

    // …existing fields (title, airingDetails, schedule, series/movie/sport,
    //   event) unchanged…
}
```

- Device decode path: `id = path`, `recordingPath = path` (a custom
  `init(from:)` keeps the existing JSON shape working).
- Add a plain memberwise initializer so providers can synthesize airings.
- `GuideCell` / `AiringDetailPopover`: show **Record** only when
  `recordingPath != nil`; otherwise hide it (or show a disabled "Recording
  needs device guide" hint). The **Watch** button is unaffected — it tunes the
  channel via `channel.path`, which never needed an airing path.

This is the smallest change that lets external airings flow through the
existing grid, cells, popover, and `visible`/clamping math untouched.

### Channel matching

External feeds identify channels their own way; we must map each to a device
`GuideChannel.objectId`. Device channels expose `callSign`, `major`, `minor`,
`network` (`Models.ChannelInfo`). Resolve in priority order:

1. **Major.minor** — XMLTV `lcn`/`display-name` like `2.1` → device
   `major.minor`. Most reliable for OTA.
2. **Call sign** — normalized compare (uppercase, strip `-DT`/`-TV`/`HD`/
   whitespace): XMLTV `<display-name>` or Schedules Direct `callsign` →
   `ChannelInfo.callSign`.
3. **Manual override** — a user-editable `{ externalChannelId : deviceObjectId }`
   map persisted in `UserDefaults`, authoritative when present.

Unmatched device channels simply render empty rows — the grid already handles
"no airings" gracefully (`GuideRowView` shows a placeholder while loading, then
an empty lane). Surface the unmatched count in Settings so the user can fix
mappings.

### XMLTV provider (Phase 1 source)

XMLTV is the right first source: it's an open format, requires no account, and
can be produced by many tools (zap2xml, WebGrab+Plus, or Schedules Direct's own
`tv_grab_*`). The user points the app at a file path or URL.

- **Input**: a local `.xml`/`.xmltv` file path *or* an HTTP(S) URL, set in
  Settings. URL contents are fetched with `URLSession` and cached on disk.
- **Parse**: `XMLParser` (Foundation, no dependency). Two record types:
  - `<channel id="…">` with `<display-name>` children → build the channel map.
  - `<programme start="…" stop="…" channel="…">` with `<title>`, `<sub-title>`,
    `<desc>`, `<category>` → one synthetic `GuideAiring` each.
- **Time**: XMLTV stamps are `20260611183000 +0000`; convert to `Date`, derive
  `duration = stop - start` to fill `AiringDetails.datetime`/`duration` (the
  same fields `GuideAiring.start`/`end` already read).
- **Lazy**: parse once per load into `[deviceObjectId: [GuideAiring]]`, then
  `airings(for:start:durationSeconds:)` filters that channel's slice to the
  window. Cheap, and keeps the provider stateless per call.

`recordingPath` is `nil` for every XMLTV airing → display + watch work, record
is hidden. That's the honest Phase-1 boundary.

## Settings / UX

Extend the existing Settings window (`TabloTVApp.swift`, ⌘,):

- **Guide source** picker: `Tablo device (default)` · `XMLTV file/URL`.
- When XMLTV: a path/URL field + "Refresh now", last-updated timestamp, and
  parse/match diagnostics ("142 programmes, 18/22 channels matched").
- **Channel mapping** disclosure: list device channels with their resolved
  external id and a dropdown to override unmatched/mismatched ones.

Persisted keys (alongside the existing `tabloHost`): `guideSourceKind`,
`xmltvLocation`, `channelMapOverrides`.

## Phased plan

**Phase 1 — display independence (the core ask).**
Provider protocol; `XMLTVGuideProvider`; `GuideAiring` id/`recordingPath`
split; channel matcher; Settings picker + XMLTV field. Outcome: a full,
self-sourced grid with live watch; recording shown only on device-known cells.
Self-contained, no new dependencies.

**Phase 2 — recording from external cells.**
A `MergedGuideProvider` loads the device guide *and* the external guide for the
same window, then back-fills `recordingPath` onto external airings that match a
device airing by channel + start (±a few minutes) + title. Where the device
already knows the program (it usually does for the near term), Record lights up
and works through the existing `setScheduled` path. Beyond the device's guide
horizon, cells stay display-only — unless the legacy API exposes a manual
time-based recording call, which must be **verified against a real device**
before relying on it (it is not in the documented API surface today).

**Phase 3 — richer native source (optional).**
`SchedulesDirectProvider`: JSON API, ~14-day schedules, real program metadata
and artwork, lineup-based channel IDs that match cleanly. Requires a Schedules
Direct account. Slots in behind the same `GuideProvider` protocol with no grid
changes.

## Risks & open questions

- **Recording beyond the device's guide horizon** is the unsolved piece.
  Confirm whether legacy firmware 2.2.x supports any manual/time-based
  recording via the local API; if not, Phase 1+2 cap recording at "programs the
  device still knows about," which is honest but limited.
- **Channel-match accuracy** drives perceived quality. Ship the manual-override
  map in Phase 1 so users can always correct it.
- **XMLTV feed freshness** is the user's responsibility (their grabber/cron).
  Surface last-updated prominently so stale data is obvious.
- **Time-zone/format variance** across XMLTV producers — normalize defensively
  and decode lossily per programme (mirror the existing `Lossy<>` approach so
  one bad `<programme>` can't blank a channel).

## Files touched (Phase 1)

- `Sources/TabloTV/GuideSource.swift` *(new)* — `GuideProvider`,
  `TabloGuideProvider`, `XMLTVGuideProvider`, channel matcher.
- `Sources/TabloTV/Models.swift` — `GuideAiring` id/`recordingPath` split +
  synthetic initializer.
- `Sources/TabloTV/AppModel.swift` — hold a `guideProvider`; route
  `performGuideLoad` through it.
- `Sources/TabloTV/GuideView.swift` — gate the Record button on
  `recordingPath != nil`.
- `Sources/TabloTV/TabloTVApp.swift` — Settings: guide-source picker, XMLTV
  field, channel-mapping override.
