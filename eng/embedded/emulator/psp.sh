# The emulator of the PSP for eng/embedded/emulator/run.sh: PPSSPP, the official x86-64 Linux AppImage of a pinned
# release of https://github.com/hrydgard/ppsspp. Sourced by run.sh, which defines emulator_dir.
#
# PPSSPP implements the system of the PSP itself, so no files of a console are needed. The AppImage also has
# PPSSPPHeadless, which prints what the program writes to its standard output; the host of the tests and the default host
# need nothing for that. test-picture.sh needs the screen, so it gets the emulator with a window.

PPSSPP_VERSION=2.0.2
PPSSPP_ARCHIVE=PPSSPP-v$PPSSPP_VERSION-anylinux-x86_64.AppImage
PPSSPP_SHA256=39c8fbfa9f36794d92f674213e02c5c5ba3a3accab1cb72c6c7c1eb4f2887298
# The file of the program that eng/embedded/package-smoke/publish.sh makes, and the tests that test-smoke.sh runs.
emulator_program=EBOOT.PBP
# For check-picture.py: the window shows the screen of the PSP larger.
export EMULATOR_SCREEN_LINES=272
emulator_tests=(Hello PackageSmoke)
# The Debian packages that the AppImage needs from the system, and the virtual X server.
emulator_packages=(xvfb xauth)

# Downloads and unpacks the emulator into emulator_dir, unless it is there already.
emulator_install()
{
    local root="$emulator_dir/ppsspp-$PPSSPP_VERSION"
    if [[ -x "$root/squashfs-root/AppRun" ]]; then
        return
    fi
    rm -rf "$root"
    mkdir -p "$root"
    curl -fsSL --retry 3 -o "$root/$PPSSPP_ARCHIVE" \
        "https://github.com/hrydgard/ppsspp/releases/download/v$PPSSPP_VERSION/$PPSSPP_ARCHIVE"
    echo "$PPSSPP_SHA256  $root/$PPSSPP_ARCHIVE" | sha256sum -c -
    # Unpack the AppImage instead of mounting it: containers have no FUSE.
    (cd "$root" && chmod +x "$PPSSPP_ARCHIVE" && "./$PPSSPP_ARCHIVE" --appimage-extract > /dev/null)
    rm -f "$root/$PPSSPP_ARCHIVE"
}

# Runs the program $1 with its configuration in the empty directory $2 and prints the program's output.
emulator_run()
{
    local root="$emulator_dir/ppsspp-$PPSSPP_VERSION/squashfs-root"
    # EMULATOR_SCREEN_DIR is a directory for the file with the screen, for test-picture.sh.
    if [[ -n "${EMULATOR_SCREEN_DIR:-}" ]]; then
        HOME="$2" XDG_CONFIG_HOME="$2" XDG_RUNTIME_DIR="$2" SDL_AUDIODRIVER=dummy \
            xvfb-run -a -s "-screen 0 1024x768x24 -fbdir $EMULATOR_SCREEN_DIR" "$root/AppRun" "$1"
    else
        HOME="$2" XDG_CONFIG_HOME="$2" XDG_RUNTIME_DIR="$2" "$root/bin/PPSSPPHeadless" "$1"
    fi
}
