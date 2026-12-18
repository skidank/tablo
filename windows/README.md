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

Download `TabloTV-Setup-<version>.exe` from the
[Releases page](https://github.com/skidank/tablo/releases) (or build it, below)
and run it. It installs per-user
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

Published releases are built by the GitHub release workflow on a Windows
runner with `build.ps1` (Wine doesn't run inside Docker on GitHub's Linux
runners); `build.sh` is the local cross-build path.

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

## Notes

- Live TV occupies one of the Tablo's tuners while the player window is
  open; the tuner frees up shortly after the stream stops.
- Downloads land as `.ts` and are losslessly remuxed to `.mp4` when `ffmpeg` is
  on `PATH` (or in the usual winget/choco locations). Without ffmpeg the `.ts` is
  perfectly playable and is simply left as-is.
- Settings live in `%APPDATA%\TabloTV\settings.json` and deliberately survive
  uninstall.
- The bundled LibVLC and LibVLCSharp are LGPL-2.1; their notices, source links
  and the license text are in [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt),
  which every publish copies next to `TabloTV.exe` along with the app's own
  `LICENSE.txt`. Update it when bumping those package versions.

## Development

Code layout, the device probe tools, and the hard-won platform details (WPF and
LibVLC gotchas, touchscreen handling, measured LibVLC behaviour) are in
[DEVELOPMENT.md](DEVELOPMENT.md). Read it before changing the player or the UI.
