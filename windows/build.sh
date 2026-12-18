#!/usr/bin/env bash
#
# Build TabloTV for Windows from macOS or Linux.
#
# Both halves genuinely cross-build:
#   * `dotnet publish -r win-x64` with EnableWindowsTargeting produces a real
#     self-contained Windows binary (WPF included) on a non-Windows host.
#   * Inno Setup is Windows-only, so it runs through the amake/innosetup Docker
#     image (Wine). Pass --no-installer to skip that half.
#
# Output: dist/TabloTV-Setup-<version>.exe
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")"

VERSION="${VERSION:-1.0.0}"
BUILD_INSTALLER=1
for arg in "$@"; do
  case "$arg" in
    --no-installer) BUILD_INSTALLER=0 ;;
    --version=*)    VERSION="${arg#*=}" ;;
    *) echo "usage: $0 [--no-installer] [--version=X.Y.Z]" >&2; exit 2 ;;
  esac
done

DOTNET="${DOTNET:-dotnet}"
if ! command -v "$DOTNET" >/dev/null 2>&1; then
  if [ -x "$HOME/.dotnet/dotnet" ]; then
    DOTNET="$HOME/.dotnet/dotnet"
  else
    echo "error: dotnet SDK not found. Install .NET 9:" >&2
    echo "  curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 9.0" >&2
    exit 1
  fi
fi

PUBLISH_DIR="src/TabloTV.App/bin/publish"

echo "==> Regenerating the app icon"
python3 tools/make-icon.py

echo "==> Publishing self-contained win-x64 build (version $VERSION)"
rm -rf "$PUBLISH_DIR"
"$DOTNET" publish src/TabloTV.App/TabloTV.App.csproj \
  -c Release \
  -r win-x64 \
  --self-contained true \
  -p:Version="$VERSION" \
  -o "$PUBLISH_DIR" \
  --nologo

if [ ! -f "$PUBLISH_DIR/TabloTV.exe" ]; then
  echo "error: publish did not produce TabloTV.exe" >&2
  exit 1
fi
echo "    $(du -sh "$PUBLISH_DIR" | cut -f1) in $PUBLISH_DIR"

if [ "$BUILD_INSTALLER" -eq 0 ]; then
  echo "==> Skipping installer (--no-installer)"
  exit 0
fi

if ! docker info >/dev/null 2>&1; then
  echo "error: Docker isn't running — needed to run the Inno Setup compiler." >&2
  echo "       Start Docker Desktop, or re-run with --no-installer." >&2
  exit 1
fi

# Pinned by digest (Inno Setup 6, image built 2026-02-23): this image compiles
# the installer that ships, so a re-pushed or compromised :latest must not
# change it silently. To move to a newer image, see "Build" in README.md.
INNOSETUP_IMAGE="amake/innosetup@sha256:e003376ba818547275fe10c95e2a29be0f2d12d45e9eb8f205b6672dc5685bb1"

echo "==> Compiling the installer (Inno Setup via Docker)"
mkdir -p dist
docker run --rm --platform linux/amd64 \
  -v "$PWD:/work" \
  "$INNOSETUP_IMAGE" \
  "installer/tablotv.iss" "/DAppVersion=$VERSION"

SETUP="dist/TabloTV-Setup-$VERSION.exe"
if [ ! -f "$SETUP" ]; then
  echo "error: installer was not produced" >&2
  exit 1
fi

echo
echo "Built $SETUP ($(du -sh "$SETUP" | cut -f1))"
echo "Copy it to the Windows machine and double-click it. No admin rights needed."
