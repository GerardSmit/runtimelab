# Dolphin, the emulator of the GameCube and the Wii, for eng/embedded/emulator/run.sh: the package of the Debian that the
# container of devkitPPC runs, which apt checks against Debian's signed archive. Sourced by gamecube.sh and wii.sh.
#
# Dolphin needs no files of a console to run a program. The hosts send their output to SYS_Report, which Dolphin writes
# to its log. Its memory mapping needs more shared memory than a container has by default, so the jobs raise it.

DOLPHIN_VERSION=5.0-17995-1
# The file of the program that eng/embedded/package-smoke/publish.sh makes, and the tests that test-smoke.sh runs.
emulator_program=app.dol
# For check-picture.py: the picture can lose a line at its edges.
export EMULATOR_SCREEN_LINES=480
emulator_tests=(Hello PackageSmoke)
# The packages of the emulator and the virtual X server, for the Debian of the container.
emulator_packages=("dolphin-emu=$DOLPHIN_VERSION" libgl1-mesa-dri xvfb xauth)

# The emulator comes with the packages.
emulator_install()
{
    [[ -x /usr/games/dolphin-emu-nogui ]] || { echo "error: install ${emulator_packages[*]}" >&2; return 1; }
}

# Runs the program $1 with its configuration in the empty directory $2 and prints what it reports.
emulator_run()
{
    mkdir -p "$2/Config"
    # Dolphin 5.0 writes files with broken names into the current directory.
    cd "$2" || return
    printf '%s\n' '[Options]' 'WriteToConsole = True' 'WriteToFile = False' 'Verbosity = 4' \
        '[Logs]' 'OSREPORT = True' 'OSREPORT_HLE = True' > "$2/Config/Logger.ini"
    printf '%s\n' '[Interface]' 'ConfirmStop = False' 'UsePanicHandlers = False' '[Analytics]' 'PermissionAsked = True' \
        'Enabled = False' '[DSP]' 'Backend = No Audio Output' > "$2/Config/Dolphin.ini"
    # EMULATOR_SCREEN_DIR is a directory for the file with the screen, for test-picture.sh. Without it, Dolphin draws
    # nothing. stdbuf makes it write each line as it comes, so that run.sh sees the exit code while the emulator runs.
    if [[ -n "${EMULATOR_SCREEN_DIR:-}" ]]; then
        HOME="$2" XDG_RUNTIME_DIR="$2" xvfb-run -a -s "-screen 0 1024x768x24 -fbdir $EMULATOR_SCREEN_DIR" \
            stdbuf -oL -eL /usr/games/dolphin-emu-nogui -p x11 -v "Software Renderer" -u "$2" -e "$1"
    else
        HOME="$2" XDG_RUNTIME_DIR="$2" stdbuf -oL -eL /usr/games/dolphin-emu-nogui -p headless -v Null -u "$2" -e "$1"
    fi
}
