# Interpreter for NativeAOT-LLVM: prototype

With this, an app compiled with NativeAOT-LLVM loads a .NET assembly (a plugin) from bytes at run time and runs it without
compiling it. Interpreted and compiled code call each other. It is not part of the packages yet.

## Result

Plugins can use classes, structs, interfaces and delegates of the app, derive from them, and throw and catch exceptions
across the border. LINQ, iterators, records, tuples, spans, `async`, and `List` or `Dictionary` over structs of the plugin
work too. Several threads can interpret at the same time.

| Target | Tests | Wider C# tests | Random functions |
|---|---|---|---|
| `browser-wasm` with threads (Node.js) | 43 of 43 | 35 of 35 | 1,500 runs, 0 wrong |
| `browser-wasm` (Node.js) | 42 of 42 | 35 of 35 | 1,500 runs, 0 wrong |
| `wasi-wasm` (wasmtime 45) | 42 of 42 | 35 of 35 | 1,500 runs, 0 wrong |
| `win-x64` with LLVM | 43 of 43 | 35 of 35 | 1,500 runs, 0 wrong |

Each target ran all tests with both loops in C: a `switch` and a computed `goto`. On `win-x64`, ten more sets of
random functions gave the same 5,000 results as .NET in each loop.

## Route

| | Port the CoreCLR interpreter | Own interpreter (chosen) |
|---|---|---|
| Code | about 29,500 lines of C++ in the tree, tied to the CoreCLR VM: `FEATURE_INTERPRETER` is in 69 VM files, and its compiler asks the VM 61 kinds of questions | C that reads, translates and runs the code, and C# on top of the runtime for types |
| Types, casts, GC, exceptions | needs `MethodDesc`, `MethodTable`, `Frame` and `Thread` of CoreCLR, which NativeAOT does not have | uses those of NativeAOT directly |
| Switch to and from compiled code | CoreCLR passes a hidden argument in every managed call. NativeAOT would have to do that in all compiled code, which costs size in every app | uses the reflection thunks that NativeAOT already makes, and small entry stubs for the other direction |
| Threads in the browser | stays to be solved | works |

So CoreCLR's switch itself cannot be reused. One idea from it can: one piece of glue code for each signature, not for each
method.

A third route is to generate WebAssembly at run time. It would be much faster, but it only works in browsers, not in WASI
or on Cloudflare Workers, and every thread has its own function table. It can be added later on top of this interpreter.

## How it works

- The compiler gets the plugin with `--plugin:<path>` and only reads it. `PluginRootProvider` keeps what it uses, makes the
  entry points from compiled to interpreted code, and knows which types can have derived types that it does not see. With
  `--pluginapi:<assembly>` it does the same for the public API of an assembly, for plugins that do not exist yet. That option is not
  tested yet.
- `native/metadata.c` reads the file of the plugin.
- `native/signatures.c`, `types.c` and `members.c` are the type system: they read signatures, lay out fields, find members,
  give virtual methods their slots, find overrides and implementations of interfaces, and write the `MethodTable`. So each
  plugin type is a real NativeAOT type, and compiled code, casts, interface calls and the GC don't notice a difference.
- `native/translate.c` turns the IL of a method into simpler instructions when it is first called. It drops needless copies,
  puts small methods into their callers, and merges common pairs of instructions.
- `native/loop.c` runs them. It also calls compiled code, allocates, boxes, casts, calls delegates, and starts calls that come
  from the app, in stubs from `gen-stubs.py`. The instructions are described once, in `gen-ops.py`, for all targets.
- The loop itself makes almost no calls. An engine for WebAssembly saves its registers around each call in a function, which
  makes all instructions slower. So `interp_rare` runs what has to call something.
- `win-x64` uses computed `goto` and WebAssembly a `switch`. Functions that end in a tail call of the next one were 2 to 3
  times slower in V8. Structs are copied and cleared with SIMD on WebAssembly and `win-x64`.
- C# has what needs objects or services of the runtime: reflection about types of the app, the objects for types and methods
  that C keeps numbers of, catching and throwing exceptions, static constructors, `async`, new delegates and strings, and
  methods whose frame is too large for the loop in C.
- The values are in memory that the GC of the LLVM targets scans conservatively. The C loop does not let the GC run while
  it has references in its variables. So it checks for a waiting GC at each jump and call.
- Compiled generic code cannot use a struct of a plugin. For those, `library` has the common generic types, and the app
  loads it like a plugin.

## Numbers

Speed in the threaded browser build (Node.js, best of several runs, in ms). Before: the first prototype, with the whole
interpreter in C#.

| | Before | Now |
|---|---|---|
| Integer loop, 2 million rounds | 35.4 | 15.7 |
| Primes up to 500,000 | 23.1 | 12.4 |
| Recursive calls, `Fib(24)` | 4.3 | 1.7 |
| Mandelbrot (`double`) | 12.5 | 5.0 |
| Sorting 50,000 numbers | 21.4 | 12.1 |
| Making 200,000 objects | 15.5 | 3.9 |
| 500,000 rounds with virtual calls | 62 | 13.3 |
| 200,000 rounds with calls into the app | 32.7 | 9.3 |
| 300,000 calls from the app | 18.6 | 10.0 |

WASI gained most from calls in C: the calls into the app went from 20.8 to 12.0 ms, and those from the app from 19.2 to 12.1 ms.
Copying structs of 56 bytes went from 30.7 to 13.5 ms in the browser when it stopped to use `memory.copy`, 2.5 ms of it from SIMD.

The first call of a method also translates it. For 156 methods with 137 KB of IL, loading the plugin and the first calls took
100 ms with the translator in C# and take 36 ms with the one in C. When the app is warm, that is 41 ms and 10.5 ms. Part of that
is that the one in C remembers the types and members it has looked up. Both made exactly the same code for all methods of the
tests.

Compiled code is still 6 to 12 times faster there, and 4 to 10 times on `win-x64`. A running loop allocates nothing itself.

Size of a small app for the threaded browser build, wasm and JavaScript together:

| App | Raw | gzip | brotli |
|---|---|---|---|
| Without the interpreter | 964 KiB | 347 KiB | 281 KiB |
| With a reference to it, not used | 964 KiB | 347 KiB | 281 KiB |
| One interpreted method | 2,162 KiB | 777 KiB | 585 KiB |
| One interpreted method, and keep what the test plugin uses | 2,868 KiB | 1,030 KiB | 757 KiB |

So it adds nothing when it is not used, and about 305 KiB (brotli) when it is. The rest depends on what plugins use. The
test plugin uses much: LINQ, `List`, `Dictionary`, `decimal`, string formatting, `async`.

## What does not work yet

- P/Invokes in plugins, unloading, and debugging.
- Stack traces don't show interpreted methods.
- LINQ and other generic methods of .NET over structs of a plugin, unless `library` has them.
- Finalizers and static abstract methods in plugins. Generic virtual methods are written but not tested.

## Risks

1. **ILC assumes that it knows all types.** `PluginDevirtualizationManager` takes back those conclusions for the types that
   a plugin can extend. A conclusion that it misses gives wrong calls and not an error.
2. **It depends on internals of the runtime**, such as the layout of `MethodTable` and `OpenMethodResolver`. It has to live
   in this repository, be built with CoreLib, and have tests that run on each upstream merge.
3. **Size.** The interpreter is a fixed cost, but the .NET API for plugins can become larger than the app.
4. **Security.** There is no sandbox. A plugin from the network can do all that the app can do, and wrong IL can damage
   memory. Apps should only load plugins they trust, for example with a signature check.
5. **Wide surface.** IL has many rare cases. Running the existing IL tests through the interpreter would find most mistakes;
   this prototype only has its own tests.

## Remaining work

1. Put the interpreter into the runtime build and a package, and replace `RuntimeAccess.cs` and `access` by direct calls.
2. An MSBuild item, for example `<PluginReference Include="Plugin.dll" />`, and documentation.
3. Run the IL tests of the repository through the interpreter in CI, and fix what they find.
4. The list of what does not work, above.

## Running the tests

They need Python, a clang that can make WebAssembly, and the ILCompiler of this repository (`build.cmd clr.llvmjit+clr.aot -c Release`):

```powershell
bash native/build.sh
dotnet publish test/Host -c Release -r browser-wasm -p:WasmEnableThreads=true "-p:IlcToolsPath=<repo>/artifacts/bin/ILCompiler_inbuild/x64/Release"
```

Set `CLANG` for `build.sh` if `clang` is not in the path, and `WASM_FLAGS` to nothing for an app without SIMD. The app takes an argument: `wide` runs the wider C# tests, `random`
the random functions, `gcstress` many collections at the same time, `bench` compares with compiled code, and `compare` the
two loops. `loop=1` or `loop=2` before it picks the loop. Use `-r wasi-wasm` or `-r win-x64 -p:NativeCodeGen=llvm` for the
other targets, and `-p:Variant=Hello`, `Referenced`, `Small` or `Framework` for the apps of the size table.
