# TabloTV for Windows: development notes

Internals for people changing the Windows app. Building and installing are in
[README.md](README.md).

## Layout

```
src/TabloTV.Core/     net9.0, no UI deps — client, models, HLS proxy, downloader
src/TabloTV.App/      net9.0-windows, WPF — views, AppModel, player
tools/TabloTV.Probe/  dev harness: exercises Core against a real device
tools/TabloTV.VlcProbe/  dev harness: LibVLC live-seek behaviour
tools/make-icon.py    regenerates Assets/TabloTV.ico (stock Python 3 only)
installer/tablotv.iss Inno Setup script
```

`TabloTV.Core` is deliberately platform-agnostic so the networking, JSON
decoding and HLS proxy can be run and verified on the development machine:

```sh
cd tools/TabloTV.Probe
dotnet run -- selftest                     # no device needed
dotnet run -- <tablo-ip> api               # endpoints, decoding, guide merge
dotnet run -- <tablo-ip> proxy             # tune live, drive the proxy
dotnet run -- <tablo-ip> download-plan     # byte-range span merging
```

`selftest` needs no device: a fake Tablo over loopback driving the
real `LivePlaylistProxy`, covering the cases a short live tune can't reach:
a `segw.ts` rotation where the new file's offsets restart at 0 (a proxy assuming
one flat offset space serves the wrong file's bytes here), deep rewind into a
previous file, incremental playlist refresh, and the same-host guard that stops
the proxy being an open relay. It also covers downloader span merging, byte-range
parsing, Windows filename rules, and host sanitising — including that a
zero-padded IPv4 octet is **not** read as octal (`192.168.50.027` must stay
`.27`, not silently become `.23`, which is what .NET's `Uri` does by default).

## Things the macOS app got for free

- **Every HTTP request must carry a `User-Agent`.** The firmware answers
  requests without one with `403 forbidden — User-Agent header missing or
  invalid` (any non-empty value is accepted). `URLSession` supplies one
  automatically; `HttpClient` does not, so `TabloClient.CreateHttpClient` sets it
  for the API client, the downloader, the live proxy, and thumbnail loading.
- **Thumbnails can't use WPF's remote `BitmapImage.UriSource`**, which fetches
  through its own stack and therefore sends no User-Agent. `ImageBehavior` does
  the fetch with the configured client instead.

## Gotchas worth not rediscovering

- **Don't reinstate Fluent's implicit `Window` style.** `App.xaml` deliberately
  declares an empty `<Style TargetType="{x:Type Window}" />` after the Fluent
  dictionary. LibVLCSharp's `VideoView` hosts the player's controls bar in an
  *internal* transparent `Window` (`ForegroundWindow`) that sets no Style of its
  own, so Fluent's implicit style claimed it too and painted an opaque caption
  band across the top of the video — repainting on every overlay re-alignment,
  and knocking the controls' hit area out of register with what was drawn.
  Native title bars are themed explicitly instead, via `WindowTitleBarTheme`.
- **No bitmap `Effect`s inside `VideoView.Content`.** That subtree lives in a
  layered (`AllowsTransparency`) window, where an `Effect` forces a software
  rendering path prone to leaving artifacts. The controls bar uses a translucent
  background instead of a drop shadow for that reason.
- **Don't rely on WPF mouse events over the picture.** The video is a child HWND
  and the overlay is a separate window, so `PlayerWindow` polls the real cursor
  position in its heartbeat to decide when to reveal the controls bar.
- **The video host window erases itself white.** LibVLCSharp's native video child
  window was registered with the default (white) class brush, so every pixel
  VLC's output hasn't painted shows through white — a large panel while the vout
  is still sizing at startup, and a thin rim around the picture afterwards.
  `PlayerWindow.EnsureVideoSurfaceIsBlack` swaps that class brush to black, and
  `StartupCover` masks the picture until frames are actually flowing.

## Touchscreen support

Worth knowing before "simplifying" any of this — several of these are load-bearing:

- **`PanningMode` on every `ScrollViewer` is mandatory.** WPF defaults it to
  `None`, which means a finger drag is promoted to a mouse drag over the content
  and the list never scrolls at all. Without it the Guide, Recordings and
  Scheduled lists are simply frozen on a touchscreen — which is exactly how this
  shipped the first time. If you add a new scrolling surface, set it.
- **`Stylus.IsPressAndHoldEnabled="False"`** is set on each window root — but
  inheritance does **not** reach everywhere. `VideoView` reparents the player's
  `Overlay` into LibVLCSharp's own `ForegroundWindow`, which roots a separate
  element tree, and a code-created `ContextMenu` (the tracks menu) inherits from
  nothing at all; both are set explicitly. Check this whenever you add UI that
  lives in a Popup or inside the video overlay. WPF otherwise
  holds each touch-down ~300ms deciding whether it's a right-tap, and every
  button feels broken. The cost is that press-and-hold no longer opens the
  Recordings context menu, which is why Delete also has a visible button on each
  row. Right-click still works with a mouse.
- **Hit targets follow the input device.** `InputModeWatcher` tracks whether the
  last input was a finger or a mouse, and `App.ApplyInputMetrics` republishes a
  set of sizes as application resources; everything consumes them via
  `DynamicResource`, so the UI re-flows live. Sizing for touch unconditionally
  makes the transport bar clumsy with a mouse, and vice versa. The discriminator
  is `MouseEventArgs.StylusDevice` — WPF promotes touch to synthetic mouse
  events, so a naive mouse handler would flip the mode straight back.
- **The controls bar has no hover to rely on**, so touch gets a 6s idle timeout
  instead of 3s, a tap anywhere on the picture reveals it, and a touch on the bar
  itself counts as activity. The cursor-position poll cannot see a finger.
- **Guide cells have a minimum width** that rises to 44px under touch; at the
  mouse value of 12px a short programme is not tappable. Note the widening only
  buys a real 44px target for a cell with no immediate successor — for two
  back-to-back short airings the later cell paints and hit-tests over the
  widened part of the earlier one, so the gain there is nil. Fixing that
  properly needs a per-row layout pass that caps each cell against its
  neighbour's start, which isn't worth it for the cosmetic difference.
- A horizontal flick on the guide pages the window. Two things it depends on,
  neither obvious: the `ScrollViewer` must be `PanningMode="Both"` — with
  `VerticalOnly` WPF forces `ManipulationModes.TranslateY` and the X translation
  is structurally zero, which made the whole gesture dead code — and the handler
  reads `ManipulationDelta` (registered `handledEventsToo`, since the
  `ScrollViewer` marks those handled for its own panning) with a one-page-per-
  gesture latch reset on `ManipulationStarted`. Not `ManipulationCompleted`: a
  flick carries inertia, so that arrives about a second late with a total
  inflated by the inertia travel. Nothing scrolls sideways because
  `HorizontalScrollBarVisibility="Disabled"` keeps `ScrollableWidth` at 0.
- The Settings host field launches `TabTip.exe` on touch focus. Windows only
  auto-raises the on-screen keyboard for desktop apps in tablet mode, and there
  is no supported API for a WPF app to request it.

Not addressed: tooltips are unreachable by touch (WPF doesn't show them on
touch-and-hold), so anything explained only by a tooltip — the storage gauge's
"raw free space" caveat, the tuner-conflict note — is invisible to a finger user.
The visible labels carry the primary information in each case.

## Measured LibVLC behaviour (VLC 3.x, against the real device)

From `tools/TabloTV.VlcProbe`. These numbers are why the player's constants are
what they are — don't "tidy" them without re-running the probe:

- Live event playlists report `IsSeekable = true` and a `Length` that grows in
  real time. Backwards seeks land and playback continues.
- **A seek snaps to a segment boundary**, landing up to ~5s from the requested
  time — hence `LiveEdgeTolerance = 10s`, or the LIVE badge flickers off right
  after a successful go-live.
- **`Length` freezes while paused and stays stale for several seconds after
  resuming** before jumping to the real value. A single `Time = Length` therefore
  aims at an edge that is already well behind, which is why go-live pursues the
  edge for `GoLivePursuit = 15s` rather than seeking once.
- Embedded CEA-608 captions surface as four selectable "Closed captions N"
  subtitle tracks, plus the audio tracks.
- Resuming live after a long pause sometimes jumps forward instead of continuing
  from the pause point — observed once in three runs, not yet reproduced
  reliably. Worth watching.

## Packaging

- The installer bundles the complete LibVLC plugin set. It could be pruned to
  roughly a third, but a missing plugin fails as "video won't play" with no
  useful diagnostic, which is a bad trade for ~14 MB.
