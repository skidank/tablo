# TabloTV for Windows

A native Windows app for watching live and recorded TV from a legacy Tablo DVR,
entirely over the local network — no tablotv.com account or cloud services
involved. Feature-for-feature port of the macOS SwiftUI app in `../Sources`.

> TabloTV is an independent project. It is not affiliated with, endorsed by,
> or supported by Tablo, Nuvyyo or Scripps. Tablo is a trademark of its owner.

- **UI**: C# / .NET 9 / WPF, using the Fluent theme shipped in .NET 9.
- **Playback**: LibVLC (via LibVLCSharp), which handles the Tablo's
  byte-range MPEG-TS HLS, its growing live event playlists, embedded CEA-608
  captions, and multiple audio tracks.
- **Install**: a single self-contained `TabloTV-Setup-<version>.exe`. Nothing
  else to install — no .NET runtime, no VLC, no admin rights.

## Install

Run `dist/TabloTV-Setup-1.0.0.exe` and follow the prompts. It installs per-user
into `%LOCALAPPDATA%\Programs\TabloTV`, adds Start menu (and optionally desktop)
shortcuts, and registers an uninstaller under **Settings → Apps**.

Because the installer isn't code-signed, SmartScreen shows a
"Windows protected your PC" dialog on first run — choose **More info → Run
anyway**. Signing it would require a code-signing certificate.

On first launch the app opens Settings to ask for your Tablo's IP address; you
can change it later under the gear icon.

## Build

Everything cross-builds from macOS or Linux; no Windows machine is required.

```sh
./build.sh                      # publish + installer -> dist/
./build.sh --no-installer       # publish only (skips Docker)
./build.sh --version=1.1.0
```

Requirements:

- **Python 3** for the icon step. `build.sh` requires it; `build.ps1` skips icon
  regeneration when no real Python is on PATH and uses the checked-in
  `Assets/TabloTV.ico`.
- **.NET 9 SDK.** WPF builds on non-Windows hosts because the project sets
  `EnableWindowsTargeting`; `dotnet publish -r win-x64` then emits a genuine
  Windows PE.
  ```sh
  curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 9.0
  ```
- **Docker**, only for the installer step. Inno Setup is Windows-only, so it
  runs in the `amake/innosetup` image under Wine. `build.sh` pins that image by
  digest (`INNOSETUP_IMAGE`), so an upstream change can't alter the installer
  unnoticed. To upgrade: `docker pull amake/innosetup:innosetup6`, take the
  digest from `docker image ls --digests amake/innosetup`, put it in
  `INNOSETUP_IMAGE`, and check the built installer before shipping it.

To build on Windows instead, use `build.ps1` (needs the .NET 9 SDK and
`winget install JRSoftware.InnoSetup`).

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
dotnet run -- 192.168.50.27 api            # endpoints, decoding, guide merge
dotnet run -- 192.168.50.27 proxy          # tune live, drive the proxy
dotnet run -- 192.168.50.27 download-plan  # byte-range span merging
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

## Differences from the macOS app

Everything in the macOS app is here, with these platform-imposed exceptions and
substitutions:

| macOS | Windows | Why |
|---|---|---|
| AirPlay route picker | *(omitted)* | No Windows equivalent. DLNA/Chromecast would be a separate feature, not a port. |
| Picture in Picture | Always-on-top mini player | Windows has no system PiP for arbitrary apps; the button shrinks the window, pins it on top, and parks it bottom-right. |
| Error alert sheet | Dismissible banner | The guide, storage and schedule loads all run in the background; a modal would interrupt playback setup for a failure that can wait. |
| `~/Movies/Tablo` | `%USERPROFILE%\Videos\Tablo` | Platform convention. Configurable in Settings either way. |
| Byte counts base-1000 | Base-1024 ("GB" = GiB) | Matches what File Explorer reports for the same drive. |
| Reveal in Finder | Reveal in Explorer | — |

Two things the Windows version has to do that the macOS one got for free:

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

## Notes

- Live TV occupies one of the Tablo's two tuners while the player window is
  open; the tuner frees up shortly after the stream stops.
- Downloads land as `.ts` and are losslessly remuxed to `.mp4` when `ffmpeg` is
  on `PATH` (or in the usual winget/choco locations). Without ffmpeg the `.ts` is
  perfectly playable and is simply left as-is.
- The installer bundles the complete LibVLC plugin set. It could be pruned to
  roughly a third, but a missing plugin fails as "video won't play" with no
  useful diagnostic, which is a bad trade for ~14 MB.
- Settings live in `%APPDATA%\TabloTV\settings.json` and deliberately survive
  uninstall.
- The bundled LibVLC and LibVLCSharp are LGPL-2.1; their notices, source links
  and the license text are in [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt),
  which every publish copies next to `TabloTV.exe` along with the app's own
  `LICENSE.txt`. Update it when bumping those package versions.
