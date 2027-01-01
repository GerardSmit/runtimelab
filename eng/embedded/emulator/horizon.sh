# The emulator of the Nintendo 3DS for eng/embedded/emulator/run.sh: Azahar, the official x86-64 Linux AppImage of a
# pinned release of https://github.com/azahar-emu/azahar. Sourced by run.sh, which defines emulator_dir.
#
# Azahar implements the system of the 3DS itself, so a .3dsx needs no files of a console. The hosts send their output to
# svcOutputDebugString, which Azahar writes to its log. The AppImage needs the C library of Ubuntu 24.04 or later, so the
# CI jobs of the 3DS run on the Ubuntu runner (eng/embedded/horizon/ci-host.sh).

AZAHAR_VERSION=2127.1.1
AZAHAR_ARCHIVE=azahar.AppImage
AZAHAR_SHA256=0338235f2391744ec4ce11b624e5d4b1ff59b344175f91d5e7d7c2c65fd59641
# The file of the program that eng/embedded/package-smoke/publish.sh makes, and the tests that test-smoke.sh runs.
emulator_program=app.3dsx
emulator_tests=(Hello PackageSmoke Preinitialization)
# For check-picture.py: the window shows the upper screen of the 3DS larger.
export EMULATOR_SCREEN_LINES=240
# The Debian packages of Ubuntu 24.04 that the AppImage needs from the system, and the virtual X server.
emulator_packages=(xvfb xauth libasound2t64 libdbus-1-3 libegl1 libfontconfig1 libfreetype6 libfribidi0 libgl1
    libgl1-mesa-dri libharfbuzz0b libjack-jackd2-0 libopengl0 libusb-1.0-0 libx11-xcb1 libxcb-cursor0 libxcb-icccm4
    libxcb-image0 libxcb-keysyms1 libxcb-randr0 libxcb-render-util0 libxcb-shape0 libxcb-xinerama0 libxcb-xkb1
    libxkbcommon0 libxkbcommon-x11-0)

# Downloads and unpacks the emulator into emulator_dir, unless it is there already.
emulator_install()
{
    local root="$emulator_dir/azahar-$AZAHAR_VERSION"
    if [[ -x "$root/squashfs-root/AppRun" ]]; then
        return
    fi
    rm -rf "$root"
    mkdir -p "$root"
    curl -fsSL --retry 3 -o "$root/$AZAHAR_ARCHIVE" \
        "https://github.com/azahar-emu/azahar/releases/download/$AZAHAR_VERSION/$AZAHAR_ARCHIVE"
    echo "$AZAHAR_SHA256  $root/$AZAHAR_ARCHIVE" | sha256sum -c -
    # Unpack the AppImage instead of mounting it: containers have no FUSE.
    (cd "$root" && chmod +x "$AZAHAR_ARCHIVE" && "./$AZAHAR_ARCHIVE" --appimage-extract > /dev/null)
    rm -f "$root/$AZAHAR_ARCHIVE"
}

# Runs the program $1 with its configuration in the empty directory $2 and prints the program's debug output.
emulator_run()
{
    mkdir -p "$2/config/azahar-emu"
    # Only the debug output of the program in the log, and the log on the standard output. A setting counts only with
    # its "default" marker off.
    cat > "$2/config/azahar-emu/qt-config.ini" <<'CONFIG'
[Miscellaneous]
log_filter=*:Critical Debug.Emulated:Debug
log_filter\default=false
check_for_update_on_start=false
check_for_update_on_start\default=false
[UI]
showConsole=true
showConsole\default=false
showStatusBar=false
showStatusBar\default=false
CONFIG
    # No display and no sound device: Qt draws to a virtual X server, with Mesa's OpenGL in software. stdbuf makes Azahar
    # write each line as it comes, so that run.sh sees the exit code while the emulator runs.
    # EMULATOR_SCREEN_DIR is a directory for the file with the screen, for test-picture.sh. It gets the screens without
    # the menus, whose colors would confuse check-picture.py.
    HOME="$2" XDG_CONFIG_HOME="$2/config" XDG_DATA_HOME="$2/data" XDG_RUNTIME_DIR="$2" SDL_AUDIODRIVER=dummy LANG=C.UTF-8 \
        xvfb-run -a -s "-screen 0 1024x768x24${EMULATOR_SCREEN_DIR:+ -fbdir $EMULATOR_SCREEN_DIR}" \
        stdbuf -oL -eL "$emulator_dir/azahar-$AZAHAR_VERSION/squashfs-root/AppRun" ${EMULATOR_SCREEN_DIR:+-f} "$1"
}
