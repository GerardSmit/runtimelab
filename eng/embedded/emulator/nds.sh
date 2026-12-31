# The emulator of the Nintendo DS for eng/embedded/emulator/run.sh: melonDS, the official x86-64 Linux AppImage of a
# pinned release. Sourced by run.sh, which defines emulator_dir.
#
# melonDS emulates the no$gba debug registers and prints what the program writes there on its standard output, so the
# program's output reaches the host without any file system or debugger. The package smoke host
# (eng/embedded/package-smoke/host.c) sends its standard output and standard error there. melonDS boots the ROM
# directly with its built-in BIOS and firmware, so no Nintendo files are needed.

MELONDS_VERSION=1.1
MELONDS_ARCHIVE=melonDS-$MELONDS_VERSION-appimage-x86_64.zip
MELONDS_SHA256=bf377420a2e95f2cd2cdda17d5372b51c2534f858b038db9ec6d129554875124
# melonDS keeps running when the DS powers off, which the C library does when the program exits or aborts.
emulator_stopped='Stopping emulated console'
# The file of the program that eng/embedded/package-smoke/link.sh makes, and the tests that test-smoke.sh runs.
emulator_program=app.nds
emulator_tests=(Hello PackageSmoke)
# The link.sh settings of each test. PackageSmoke needs 960 KiB for its threads and heap; 1024 KiB leaves some room and
# stays below the 1060 KiB that its 2.5 MiB image leaves under the ARM7 area.
declare -A emulator_link=([PackageSmoke]="NDS_WINDOW_KB=1024")
# The Debian packages that the AppImage needs from the system, and the virtual X server.
emulator_packages=(xvfb xauth libasound2 libdrm2 libegl1 libfontconfig1 libfreetype6 libgbm1 libgl1 libglx0
    libharfbuzz0b libopengl0 libwayland-client0 libwayland-egl1 libx11-6 libx11-xcb1 libxcb-cursor0 libxcb-icccm4
    libxcb-image0 libxcb-keysyms1 libxcb-randr0 libxcb-render-util0 libxcb-shape0 libxcb-xinerama0 libxcb-xkb1
    libxkbcommon0 libxkbcommon-x11-0)

# Downloads and unpacks the emulator into emulator_dir, unless it is there already.
emulator_install()
{
    local root="$emulator_dir/melonds-$MELONDS_VERSION"
    if [[ -x "$root/squashfs-root/AppRun" ]]; then
        return
    fi
    rm -rf "$root"
    mkdir -p "$root"
    curl -fsSL --retry 3 -o "$root/$MELONDS_ARCHIVE" \
        "https://github.com/melonDS-emu/melonDS/releases/download/$MELONDS_VERSION/$MELONDS_ARCHIVE"
    echo "$MELONDS_SHA256  $root/$MELONDS_ARCHIVE" | sha256sum -c -
    (cd "$root" && unzip -q "$MELONDS_ARCHIVE" && chmod +x melonDS-x86_64.AppImage)
    # Unpack the AppImage instead of mounting it: containers have no FUSE.
    (cd "$root" && ./melonDS-x86_64.AppImage --appimage-extract > /dev/null)
    rm -f "$root/$MELONDS_ARCHIVE" "$root/melonDS-x86_64.AppImage"
}

# Runs the ROM $1 with its configuration in the empty directory $2 and prints the program's debug output.
emulator_run()
{
    # melonDS shows a message box and waits if it cannot write its configuration, so its directory has to exist. The
    # defaults are right: the built-in BIOS and firmware, and direct boot.
    mkdir -p "$2/melonDS"
    # No display and no sound device: Qt draws to a virtual X server (the AppImage has only the xcb platform plugin) and
    # SDL plays to nothing. stdbuf makes melonDS write each line as it comes, so that run.sh sees the exit code while
    # the emulator runs.
    # EMULATOR_SCREEN_DIR is a directory for the file with the screen, for test-picture.sh.
    HOME="$2" XDG_CONFIG_HOME="$2" XDG_RUNTIME_DIR="$2" SDL_AUDIODRIVER=dummy \
        xvfb-run -a -s "-screen 0 1024x768x24${EMULATOR_SCREEN_DIR:+ -fbdir $EMULATOR_SCREEN_DIR}" \
        stdbuf -oL -eL "$emulator_dir/melonds-$MELONDS_VERSION/squashfs-root/AppRun" "$1"
}
