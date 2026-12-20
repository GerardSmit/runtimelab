echo "====== WasmDebuggingTestLauncher.sh ======"
# Arguments: the test script and the test executable (skipped), then LLDB, wasmtime and the module.
lldb="$3"
wasmtime="$4"
wasm="$5"
script="$(dirname "${BASH_SOURCE[0]}")/WasmDebugging.py"
lldb_args=(--no-lldbinit -b -o "command script import $script")
wasmtime_args=(-Ccache=n -Ddebug-info -Oopt-level=0)

# The tests inspect the program through the debugger stub of wasmtime: its debug information is complete there. The
# one launched under LLDB has its types dropped by wasmtime, which the display tests need.
port=$((20000 + RANDOM % 20000))
echo "Running: $wasmtime run -g $port ${wasmtime_args[*]} $wasm"
"$wasmtime" run -g $port "${wasmtime_args[@]}" "$wasm" &
wasmtime_pid=$!
# Compiling the module takes a while, and the stub accepts a single connection: wait for it to listen without connecting.
for ((i = 0; i < 600; i++)); do
    grep -qi ":$(printf %04X $port) " /proc/net/tcp /proc/net/tcp6 2>/dev/null && break
    sleep 1
done

WASM_DEBUGGING_GDB_REMOTE="connect://127.0.0.1:$port" "$lldb" "${lldb_args[@]}"
exit_code=$?
kill $wasmtime_pid 2>/dev/null
if [ $exit_code -ne 100 ] || [ -n "$WASM_DEBUGGING_OPTIMIZED" ]; then
    exit $exit_code
fi

# Stepping needs LLDB to launch the program.
echo "Running: $lldb ${lldb_args[*]} -- $wasmtime ${wasmtime_args[*]} $wasm"
WASM_DEBUGGING_ONLY=stepping "$lldb" "${lldb_args[@]}" -- "$wasmtime" "${wasmtime_args[@]}" "$wasm"
