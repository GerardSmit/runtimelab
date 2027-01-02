# The emulator of the Wii U for eng/embedded/emulator/run.sh: Cemu, the official x86-64 Linux AppImage of a pinned
# release of https://github.com/cemu-project/Cemu. Sourced by run.sh, which defines emulator_dir.
#
# Cemu runs a homebrew .rpx without keys or system files of a console. The hosts send their output to OSReport, which
# Cemu writes to its log.

CEMU_VERSION=2.6
CEMU_ARCHIVE=Cemu-$CEMU_VERSION-x86_64.AppImage
CEMU_SHA256=0c20c4aeb800bb13d9bab9474ef45a6f8fcde6402cad9b32ac2a1bbd03186313
# The file of the program that eng/embedded/package-smoke/publish.sh makes, and the tests that test-smoke.sh runs.
emulator_program=app.rpx
emulator_tests=(Hello PackageSmoke)
# For check-picture.py: the window shows the screen of the TV in another size.
export EMULATOR_SCREEN_LINES=720
# The Debian packages that the AppImage needs from the system, and the virtual X server.
emulator_packages=(xvfb xauth libbluetooth3 libegl1 libgl1 libgl1-mesa-dri libgtk-3-0 libopengl0 libpulse0 libsecret-1-0
    libusb-1.0-0 libvulkan1 mesa-vulkan-drivers)

# Downloads and unpacks the emulator into emulator_dir, unless it is there already.
emulator_install()
{
    local root="$emulator_dir/cemu-$CEMU_VERSION"
    if [[ -x "$root/squashfs-root/AppRun" ]]; then
        return
    fi
    rm -rf "$root"
    mkdir -p "$root"
    curl -fsSL --retry 3 -o "$root/$CEMU_ARCHIVE" \
        "https://github.com/cemu-project/Cemu/releases/download/v$CEMU_VERSION/$CEMU_ARCHIVE"
    echo "$CEMU_SHA256  $root/$CEMU_ARCHIVE" | sha256sum -c -
    # Unpack the AppImage instead of mounting it: containers have no FUSE.
    (cd "$root" && chmod +x "$CEMU_ARCHIVE" && "./$CEMU_ARCHIVE" --appimage-extract > /dev/null)
    rm -f "$root/$CEMU_ARCHIVE"
}

# Runs the program $1 with its configuration in the empty directory $2 and prints what it reports.
emulator_run()
{
    mkdir -p "$2/config/Cemu" "$2/data/Cemu"
    # Log OSReport (bit 17), draw with OpenGL, and don't look for updates.
    echo '<content><logflag>131073</logflag><check_update>false</check_update><Graphic><api>0</api></Graphic></content>' \
        > "$2/config/Cemu/settings.xml"
    : > "$2/data/Cemu/log.txt"
    # Cemu writes its log to this file only. run.sh stops this process with the emulator.
    tail -n +1 -F "$2/data/Cemu/log.txt" 2> /dev/null &
    # TODO-LLVM: run with the interpreter, because the recompiler changes a register of a stwcx. that has two for its
    # address, and allocating a GC handle fails then; remove once Cemu keeps the register. See issue #928.
    # Cemu sometimes hangs at its start when it has to start a D-Bus session itself, so it gets an address without one.
    # No display and no sound device: Cemu draws to a virtual X server, with Mesa's OpenGL in software.
    # EMULATOR_SCREEN_DIR is a directory for the file with the screen, for test-picture.sh.
    HOME="$2" XDG_CONFIG_HOME="$2/config" XDG_DATA_HOME="$2/data" XDG_CACHE_HOME="$2/cache" XDG_RUNTIME_DIR="$2" \
        SDL_AUDIODRIVER=dummy DBUS_SESSION_BUS_ADDRESS=unix:path=/nonexistent \
        xvfb-run -a -s "-screen 0 1280x800x24${EMULATOR_SCREEN_DIR:+ -fbdir $EMULATOR_SCREEN_DIR}" \
        "$emulator_dir/cemu-$CEMU_VERSION/squashfs-root/AppRun" --force-interpreter -g "$1" ${EMULATOR_SCREEN_DIR:+-f}
}
