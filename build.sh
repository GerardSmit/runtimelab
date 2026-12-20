#!/usr/bin/env bash

source="${BASH_SOURCE[0]}"

function is_cygwin_or_mingw()
{
  case $(uname -s) in
    CYGWIN*)    return 0;;
    MINGW*)     return 0;;
    *)          return 1;;
  esac
}

# resolve $SOURCE until the file is no longer a symlink
while [[ -h $source ]]; do
  scriptroot="$( cd -P "$( dirname "$source" )" && pwd )"
  source="$(readlink "$source")"

  # if $source was a relative symlink, we need to resolve it relative to the path where the
  # symlink file was located
  [[ $source != /* ]] && source="$scriptroot/$source"
done

scriptroot="$( cd -P "$( dirname "$source" )" && pwd )"

if is_cygwin_or_mingw; then
  # if bash shell running on Windows (not WSL),
  # pass control to batch build script.
  "$scriptroot/build.cmd" "$@"
else
  # NAOT-LLVM: pipelines cannot keep the environment between scripts; use the Emscripten SDK that install-emscripten.ps1
  # recorded in EMSDK, whatever the arguments are.
  if [[ -n $EMSDK && -f $EMSDK/emsdk_env.sh ]]; then
      source $EMSDK/emsdk_env.sh
  fi
  "$scriptroot/eng/build.sh" "$@"
fi
