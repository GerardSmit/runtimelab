# The emulator of Windows CE for eng/embedded/emulator/run.sh: PocketHLE, built from a pinned commit of
# https://github.com/j92580498-max/PocketHLE (MIT or Apache 2.0) with the patches in wince-pockethle. Sourced by run.sh,
# which defines emulator_dir.
#
# PocketHLE implements the functions of Windows CE itself, so no ROM or other file of Microsoft is needed. The patches
# make it behave as the documentation of Windows CE says, including the 32 MB that a process has. Each one says at its top
# what it changes and what still differs from a device. No test here replaces one on a device.

POCKETHLE_COMMIT=25d13039d8f0ad3755b441215745a53e382edb1b
RUSTUP_VERSION=1.29.4
RUSTUP_SHA256=dd881cd289f588cae10e098b675fe77e2dc66cba7246a2ef2381f33a0f363c13
RUST_VERSION=1.101.0
# The file of the program that eng/embedded/package-smoke/publish.sh makes, and the tests that test-smoke.sh runs.
emulator_program=app.exe
emulator_tests=(Hello PackageSmoke)
# The Debian packages that building the emulator needs.
emulator_packages=(build-essential cmake clang pkg-config)

pockethle_patches="$(cd "$(dirname "${BASH_SOURCE[0]}")/wince-pockethle" && pwd -P)"
# A change of the patches needs another build.
pockethle_name="pockethle-${POCKETHLE_COMMIT:0:12}-$(cat "$pockethle_patches"/*.patch | sha256sum | cut -c 1-12)"

# Builds the emulator into emulator_dir, unless it is there already.
emulator_install()
{
    local root="$emulator_dir/$pockethle_name"
    if [[ -x "$root/pockethle" ]]; then
        return
    fi
    rm -rf "$root"
    mkdir -p "$root/source"
    # A commit ID also checks the contents.
    git -C "$root/source" init -q
    git -C "$root/source" fetch -q --depth 1 https://github.com/j92580498-max/PocketHLE "$POCKETHLE_COMMIT"
    git -C "$root/source" -c core.autocrlf=false checkout -q "$POCKETHLE_COMMIT"
    git -C "$root/source" -c core.autocrlf=false apply "$pockethle_patches"/*.patch
    curl -fsSL --retry 3 -o "$root/rustup-init" \
        "https://static.rust-lang.org/rustup/archive/$RUSTUP_VERSION/x86_64-unknown-linux-gnu/rustup-init"
    echo "$RUSTUP_SHA256  $root/rustup-init" | sha256sum -c -
    chmod +x "$root/rustup-init"
    (
        export RUSTUP_HOME="$root/rustup" CARGO_HOME="$root/cargo"
        "$root/rustup-init" -y -q --no-modify-path --profile minimal --default-toolchain "$RUST_VERSION"
        cd "$root/source"
        # Without the window and the sound, which need libraries of the system.
        "$CARGO_HOME/bin/cargo" build --locked --release -p pocket-cli --no-default-features --features unicorn
    )
    mv "$root/source/target/release/pockethle" "$root/"
    rm -rf "$root/source" "$root/rustup" "$root/cargo" "$root/rustup-init"
}

# Runs the program $1 with its files in the empty directory $2 and prints what it writes to OutputDebugString.
emulator_run()
{
    mkdir "$2/Application"
    local arguments=(run --cpu unicorn --max-slices 0 --message-budget 0 --rom-dir "$2/Application"
        --module-path '\Application\app.exe')
    # EMULATOR_SCREEN_DIR is a directory for the file with the screen, for test-picture.sh.
    if [[ -n "${EMULATOR_SCREEN_DIR:-}" ]]; then
        mkdir "$2/frames"
        arguments+=(--dump-frames-to "$2/frames")
        while sleep 0.3; do
            # The newest picture can still be incomplete.
            local pictures=("$2/frames"/*.ppm)
            if (( ${#pictures[@]} > 2 )); then
                mv -f "${pictures[-2]}" "$EMULATOR_SCREEN_DIR/Xvfb_screen0"
                rm -f "${pictures[@]:0:${#pictures[@]}-2}"
            fi
        done &
    fi
    RUST_LOG=warn,pocket_winceapi::coredll=debug "$emulator_dir/$pockethle_name/pockethle" "${arguments[@]}" "$1" 2>&1 |
        sed -u -e 's/^\[[^]]*\] OutputDebugStringW: //' -e '/^\[[^ ]* DEBUG /d'
}
