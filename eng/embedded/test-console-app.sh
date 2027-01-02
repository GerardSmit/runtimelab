#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Publishes the app of eng/pipelines/runtimelab/smoke-test-console for a console with the MSBuild SDK, as a user does, and
# runs it if the console has an emulator (eng/embedded/emulator). It publishes a second time with a host of its own, and with
# the SDK next to the one of .NET.
# It also runs a test of the sockets and one of https, where the console has them.
# Then it publishes samples/ConsoleGame, which draws with the graphics library of the console, and checks its picture.
#
# <packages> is a directory that eng/pipelines/runtimelab/create-sdk-packages.ps1 filled, with the package of the console.
# The toolchain of the console has to be installed. DOTNET is the .NET 11 SDK, the repository's dotnet.sh by default.
#
# Usage: test-console-app.sh <runtime identifier> <packages>
set -euo pipefail

rid="${1:?expected the runtime identifier of a console, e.g. nds}"
packages="$(cd "${2:?expected the directory with the packages}" && pwd -P)"
repo="$(cd "$(dirname "$0")/../.." && pwd -P)"
read -r -a dotnet <<< "${DOTNET:-$repo/dotnet.sh}"

work="$repo/artifacts/console-app/$rid"
rm -rf "$work"
mkdir -p "$work"
sdk=("$packages"/GerardSmit.NativeAOT.LLVM.[0-9]*.nupkg)
version="${sdk[0]##*/GerardSmit.NativeAOT.LLVM.}"
version="${version%.nupkg}"

# Keep the build files and packages of the repository out.
for file in Directory.Build.props Directory.Build.targets Directory.Packages.props; do
    echo "<Project />" > "$work/$file"
done
cat > "$work/NuGet.config" <<XML
<configuration>
  <packageSources>
    <clear />
    <add key="console" value="$packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
</configuration>
XML
export NUGET_PACKAGES="$work/packages"
export MSBUILDDISABLENODEREUSE=1

# publish <directory> <source> <name> [arguments]: publishes a copy of the project <name> in the directory <source> of the
# repository, and checks that the program is the only file. Sets program to its path.
publish()
{
    local app="$work/$1" name="$3" file
    cp -R "$repo/$2" "$app"
    shift 3
    if [[ "$app" == */own-host ]]; then
        sed -i "s|^<Project Sdk=.*|<Project Sdk=\"Microsoft.NET.Sdk\"><Sdk Name=\"GerardSmit.NativeAOT.LLVM\" Version=\"$version\" />|" "$app/$name.csproj"
    else
        sed -i "s|Sdk=\"GerardSmit.NativeAOT.LLVM/[^\"]*\"|Sdk=\"GerardSmit.NativeAOT.LLVM/$version\"|" "$app/$name.csproj"
    fi
    (cd "$app" && "${dotnet[@]}" publish -r "$rid" "$@")
    case "$rid" in
        gamecube|wii) file="$name.dol" ;;
        wiiu) file="$name.rpx" ;;
        psp) file=EBOOT.PBP ;;
        vita) file="$name.vpk" ;;
        3ds) file="$name.3dsx" ;;
        wince) file="$name.exe" ;;
        *) file="$name.$rid" ;;
    esac
    local published="$app/bin/Release/net11.0/$rid/publish"
    if [[ "$(ls "$published")" != "$file" ]]; then
        echo "error: expected only $file in $published:" >&2
        ls -l "$published" >&2
        exit 1
    fi
    ls -l "$published"
    program="$published/$file"
    if [[ "$rid" == vita ]]; then check_vita_gap "$app/obj/Release/net11.0/$rid/native/app.elf"; fi
    if [[ "$rid" == wince ]]; then python3 "$repo/eng/embedded/wince/check-exe.py" "$program"; fi
}

# Checks that the program has 128 KB of addresses between its code and its data, where vita-elf-create puts the tables of
# the imports. Without that room, only an app whose code ends just before the data fails to publish.
check_vita_gap()
{
    local segments code size data gap
    segments="$("${VITASDK:-/usr/local/vitasdk}/bin/arm-vita-eabi-readelf" -lW "$1" | awk '$1 == "LOAD" { print $3, $6 }')"
    read -r code size data <<< "${segments//$'\n'/ }"
    data="${data%% *}"
    gap=$((data - code - size))
    echo "$gap bytes between the code and the data"
    if ((gap < 0x20000)); then
        echo "error: expected at least 131072 bytes between the code and the data of $1" >&2
        exit 1
    fi
}

test_app=eng/pipelines/runtimelab/smoke-test-console
# The name of the console's platform in eng/embedded.
os="$rid"
if [[ $os == 3ds ]]; then os=horizon; fi

publish own-host "$test_app" ConsoleSmokeTest -p:OwnHost=true
publish app "$test_app" ConsoleSmokeTest
if [[ -f "$repo/eng/embedded/emulator/$os.sh" ]]; then
    bash "$repo/eng/embedded/emulator/run.sh" "$os" "$program"
fi

if [[ "$rid" == wince ]]; then
    publish vfp "$test_app" ConsoleSmokeTest -p:IlcInstructionSet=vfp2
    for app in app vfp; do
        # Main divides two numbers.
        divisions="$(arm-none-eabi-objdump -d "$work/$app/obj/Release/net11.0/$rid/native/app.elf" | grep -c 'vdiv\.f64' || true)"
        echo "$divisions VFP divisions in $app"
        if [[ $app == app && $divisions != 0 || $app == vfp && $divisions == 0 ]]; then exit 1; fi
    done
    bash "$repo/eng/embedded/emulator/run.sh" "$os" "$program"
    # Any other value has to stop the build.
    rejected="$(cd "$work/vfp" && "${dotnet[@]}" publish -r "$rid" -p:IlcInstructionSet=armv6 2>&1 || true)"
    if [[ "$rejected" != *"error NAOTLLVM034"* ]]; then echo "$rejected" >&2; exit 1; fi
fi

# The consoles with sockets.
if [[ "$rid" == wince || "$rid" == 3ds || "$rid" == wiiu ]]; then
    publish sockets eng/pipelines/runtimelab/smoke-test-console-sockets ConsoleSocketsTest
    bash "$repo/eng/embedded/emulator/run.sh" "$os" "$program"
fi

# https, with a server on this computer.
if [[ "$rid" == wince ]]; then
    python3 "$repo/eng/embedded/emulator/tls-server.py" "$work/tls" &
    server=$!
    trap 'kill "$server"' EXIT
    for _ in {1..60}; do [[ -f "$work/tls/ports.txt" ]] && break; kill -0 "$server"; sleep 1; done
    app_source="$work/https-source"
    cp -R "$repo/eng/pipelines/runtimelab/smoke-test-console-https" "$app_source"
    cp "$work/tls/root.crt" "$app_source/root.pem"
    cp "$work/tls/ports.txt" "$app_source"
    publish https "${app_source#"$repo"/}" ConsoleHttpsTest
    bash "$repo/eng/embedded/emulator/run.sh" "$os" "$program"
fi

publish game samples/ConsoleGame ConsoleGame
if [[ -f "$repo/eng/embedded/emulator/$os.sh" ]]; then
    bash "$repo/eng/embedded/emulator/test-picture.sh" "$os" "$program" "$work/pictures"
fi
echo "PASS the console apps for $rid"
