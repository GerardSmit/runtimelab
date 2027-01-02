#!/usr/bin/env bash
# Decides which build jobs of the NativeAOT-LLVM workflow can be skipped because an earlier run already
# built the same sources, and which build ID and version the run uses.
#
# A build job which succeeds uploads a marker artifact, "build-output-<part>-<key>", where the key is a
# hash of the files that go into the part. The marker holds the build ID of the output. Only pull request
# runs reuse outputs: runs which can publish always build everything.
#
# Writes to $GITHUB_OUTPUT:
#   id                                      the build ID of this run
#   version-arg                             for a release tag, the MSBuild argument which sets its version
#   target-key, host-key                    the keys of this run's sources
#   target-run, target-wasi-threads-run,    the run to take the output from, empty if it must be built
#   target-browser-threads-run, target-wasi-p3-threads-run,
#   host-windows-run, host-linux-run
set -euo pipefail
export LC_ALL=C.UTF-8 # for grep -P

# A release tag is "v<version in eng/Versions.props>-llvm.<number>", and the packages get that version.
version_arg=
if [ "${GITHUB_REF_TYPE:-}" = tag ]; then
    version=$(for part in Major Minor Patch; do
        sed -n "s:.*<${part}Version>\([0-9]*\)</${part}Version>.*:\1:p" eng/Versions.props | sed -n 1p
    done | paste -s -d .)
    suffix=${GITHUB_REF_NAME#"v$version-"}
    if ! [[ $suffix =~ ^llvm\.[0-9]+$ ]]; then
        echo "::error::The tag $GITHUB_REF_NAME is not of the form v$version-llvm.<number>"
        exit 1
    fi
    version_arg=/p:VersionSuffix=$suffix
fi

# The tracked files which can affect a build, with their content hashes: everything except documentation,
# tests, and the workflows other than ours.
build_inputs() {
    git -c core.quotepath=off ls-tree -r HEAD |
        grep -v -P '\.md$|\t(docs/|src/tests/|src/libraries/[^/]+/tests/|eng/pipelines/runtimelab/((test-packages|collect-native-package|select-library-tests)\.ps1$|smoke-test[^/]*/|native-hello/|runtime-async-test/)|\.github/(?!workflows/nativeaot-llvm\.yml$|actions/))'
}

host_key=$(build_inputs | sha256sum | cut -c1-32)
# The target packages hold the runtime and the framework, which the JIT does not go into.
target_key=$(build_inputs | grep -v -P '\tsrc/coreclr/jit/' | sha256sum | cut -c1-32)

# The runs of this repository (and not of its forks) which have the artifact, the newest first.
runs_with() {
    gh api "repos/$GITHUB_REPOSITORY/actions/artifacts?name=$1&per_page=30" --jq \
        '[.artifacts[]
          | select((.expired | not) and .workflow_run.head_repository_id == .workflow_run.repository_id)]
         | sort_by(.created_at) | reverse | .[].workflow_run.id'
}

downloads=$(mktemp -d)
build_id_of() {
    gh run download "$1" --repo "$GITHUB_REPOSITORY" --name "$2" --dir "$downloads/$2" >&2
    tr -d ' \r\n' < "$downloads/$2/build-id"
}

declare -A run id
if [ "$GITHUB_EVENT_NAME" = pull_request ]; then
    for part in host-windows host-linux; do
        run[$part]=$(runs_with "build-output-$part-$host_key" | sed -n 1p)
        if [ -n "${run[$part]}" ]; then
            id[$part]=$(build_id_of "${run[$part]}" "build-output-$part-$host_key")
        fi
    done

    # Both targets have to come from the same run.
    wasi_runs=$(runs_with "build-output-target-wasi-$target_key")
    for candidate in $(runs_with "build-output-target-browser-$target_key"); do
        if grep -q -x "$candidate" <<< "$wasi_runs"; then
            run[target]=$candidate
            id[target]=$(build_id_of "$candidate" "build-output-target-browser-$target_key")
            break
        fi
    done

    # The threaded runtimes (WasmEnableThreads) are only built for the tests, so each is reused on its own.
    for part in target-wasi-threads target-wasi-p3-threads target-browser-threads; do
        run[$part]=$(runs_with "build-output-$part-$target_key" | sed -n 1p)
        if [ -n "${run[$part]}" ]; then
            id[$part]=$(build_id_of "${run[$part]}" "build-output-$part-$target_key")
        fi
    done
fi

# A new build ID is "<date>.<revision>" (OfficialBuildId), where Arcade only accepts revisions up to 199,
# so the run number, which counts all runs of the workflow, cannot be used. The date is the one the run was
# created on, so that a rerun gets the same build ID.
#   - Runs which can publish (pushes and tags) number themselves among the runs of the workflow that can
#     publish and were created on the same day, so that their package versions stay unique.
#   - Pull request runs publish nothing, so any revision in range will do.
new_build_id() {
    local run workflow created earlier revision
    run=$(gh api "repos/$GITHUB_REPOSITORY/actions/runs/$GITHUB_RUN_ID" --jq '"\(.workflow_id) \(.created_at)"')
    read -r workflow created <<< "$run"
    local day=${created%%T*}
    if [ "$GITHUB_EVENT_NAME" = pull_request ]; then
        revision=$(( GITHUB_RUN_NUMBER % 199 + 1 ))
    else
        earlier=$(gh api --paginate "repos/$GITHUB_REPOSITORY/actions/workflows/$workflow/runs?created=${day}T00:00:00Z..$created&per_page=100" \
            --jq ".workflow_runs[] | select(.event != \"pull_request\" and .id < $GITHUB_RUN_ID) | .id")
        revision=$(( $(grep -c . <<< "$earlier" || true) + 1 ))
        if [ "$revision" -gt 199 ]; then
            echo "::error::This is run $revision of the day which can publish, and build IDs only allow 199" >&2
            return 1
        fi
    fi
    echo "${day//-/}.$revision"
}

# All packages of a run need the same version, so the parts which are built take over the build ID of the
# reused ones, and a part which was built with another build ID is built again.
build_id=${id[host-windows]:-${id[target]:-${id[host-linux]:-}}}
if [ -z "$build_id" ]; then
    build_id=$(new_build_id)
fi

{
    echo "id=$build_id"
    echo "version-arg=$version_arg"
    echo "target-key=$target_key"
    echo "host-key=$host_key"
    for part in target target-wasi-threads target-wasi-p3-threads target-browser-threads host-windows host-linux; do
        if [ "${id[$part]:-}" = "$build_id" ]; then
            echo "$part-run=${run[$part]}"
        else
            echo "$part-run="
        fi
    done
} | tee -a "$GITHUB_OUTPUT"
