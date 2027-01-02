# Interpreter for NativeAOT-LLVM: feasibility

This folder has a working prototype for the request "Interpreter support": an app compiled with NativeAOT-LLVM loads a
.NET assembly from bytes at run time, and runs it without compiling it. It is not part of any build, and no existing file
of the repository was changed for it.

## Result

**It is possible, also in the browser with threads.** The prototype gets through all four steps:

1. Static methods from an assembly that the app was not compiled with: arithmetic, locals, branches, arrays, strings.
2. Interpreted code calls compiled code (`Console.WriteLine`, `List<T>`, LINQ), and compiled code calls interpreted code
   through delegates.
3. A plugin class implements an interface of the app or derives from a class of the app. The app uses it like any object.
4. Exceptions pass between interpreted and compiled code in both directions, with filters and `finally`. Objects that only
   interpreted code refers to survive garbage collections, also with several threads that interpret at the same time.

| Target | Tests passed |
|---|---|
| `wasi-wasm` (wasmtime 45) | 27 of 27 |
| `browser-wasm` (Node.js) | 27 of 27 |
| `browser-wasm` with threads (Node.js, Chrome 156) | 28 of 28 |
| `win-x64` with LLVM | 28 of 28 (with the thread test) |

These runs need the ILC switch `--noscan`. Without it the app can crash; see the first risk.

## Route

| | Port the CoreCLR interpreter | Own interpreter in C# (chosen) |
|---|---|---|
| Code | about 29,500 lines of C++ in the tree, tied to the CoreCLR VM: `FEATURE_INTERPRETER` is in 69 VM files, and its compiler asks the VM 61 kinds of questions | about 4,200 lines of C#, without generated code |
| Types, casts, GC, exceptions | needs `MethodDesc`, `MethodTable`, `Frame` and `Thread` of CoreCLR, which NativeAOT does not have | uses those of NativeAOT directly |
| Switch to and from compiled code | CoreCLR passes a hidden argument in every managed call. NativeAOT would have to do that in all compiled code, which costs size in every app | uses the reflection thunks that NativeAOT already makes, and small entry stubs for the other direction |
| Threads in the browser | stays to be solved | works |

So CoreCLR's switch itself cannot be reused. One idea from it can: one piece of glue code for each signature, not for each
method.

A third route is to generate WebAssembly at run time. It would be much faster, but it only works in browsers, not in WASI
or on Cloudflare Workers, and every thread has its own function table. It can be added later on top of this interpreter.

## How it works

- `LoadedAssembly` reads the metadata with System.Reflection.Metadata, which .NET has.
- `Translator` turns the IL of a method into simpler instructions when it is first called, and `Loop` runs them.
- `MethodTableBuilder` makes a real NativeAOT type for each plugin type. Compiled code, casts, interface calls and the GC
  don't notice a difference.
- Each interpreted call is also a normal compiled call, so exceptions, GC and threads need no special code. The values are
  in memory that the GC of the LLVM targets scans conservatively, on 32-bit and 64-bit.
- Interpreted to compiled: the thunks for reflection calls.
- Compiled to interpreted: WebAssembly cannot make functions at run time, so entry stubs have to be in the app. In the
  prototype the app lists the signatures by hand (`InterpreterStubs.Add<int, int>()`).

## Numbers

Size of a small browser app (`Hello, World!`), wasm and JavaScript together:

| App | Raw | gzip | brotli |
|---|---|---|---|
| Without the interpreter | 908 KiB | 332 KiB | 270 KiB |
| With a reference to it, not used | 908 KiB | 332 KiB | 270 KiB |
| One interpreted method | 2,083 KiB | 775 KiB | 584 KiB |
| The same, and keep what the test plugin uses of .NET | 3,581 KiB | 1,286 KiB | 888 KiB |
| The same with `--noscan` | 3,953 KiB | 1,401 KiB | 977 KiB |

- **Off, it adds nothing.** The first two modules have the same size and only differ in one block of 16 bytes, the size of
  the module ID.
- **On, it adds about 310 KiB (brotli)**, or 1.15 MiB raw. That includes the test plugin itself, which is in the app.
- The rest depends on what plugins may use. The test plugin uses much: LINQ, `List`, `Dictionary`, `decimal`, string
  formatting, `async`.

Speed, interpreted against compiled (best of five runs; two or more measurements gave about the same):

| | Browser build (Node.js) | `win-x64` |
|---|---|---|
| Integer loop | 22-24 times slower | 20 times |
| Primes (array access) | 12-13 times | 13 times |
| Recursive calls (`Fib`) | 22-24 times | 11 times |
| Mandelbrot (`double`) | 21-22 times | 19 times |

The wasmtime and threaded builds were measured once, and were up to 38 times slower in the integer loop. A call from
compiled into interpreted code takes about 70 ns. This is fine for game logic that mostly calls the engine. It is not for
heavy calculations.

## What an app must keep

The trimmer removes what the app itself does not use, so plugins would miss it. The app needs:

- **Metadata and code** of each .NET and app method that a plugin calls. A missing one gives an exception that names it.
- **Generic types over value types**, such as `Func<int, string, string>` or `List<int>`. For reference types, one version
  for `object` is enough for all, including classes of the plugin.
- **Entry stubs** for the signatures of the interface methods, overrides and delegates that compiled code calls.

The tool in `keep` does the first two: it reads plugins and writes an `rd.xml` file with exactly what they use. That was
also smaller than keeping whole types by hand (4.9 MB against 7.1 MB for the WASI test app). For plugins that are not
known when the app is built, the author has to give a sample plugin or a list, which is then the API for plugins.

## What does not work yet

24 of 29 small tests of other C# features pass: LINQ on plugin types, iterators, records, tuples, spans, `lock`, string
interpolation, nullable values, default interface methods. These five don't:

- `async` methods: the compiled `AsyncTaskMethodBuilder` needs code for the plugin's own struct.
- A plugin struct or enum in a compiled generic type, such as `List<PluginStruct>`.
- Names of plugin types: `GetType().Name`, `ToString()` of a plugin enum, and `ToString()` of a plugin exception. They throw
  an exception now.

Also missing, from reading the code and not from tests: P/Invokes, finalizers, generic virtual methods and static abstract
methods in plugins, plugin delegates to compiled methods, structs in the hand-made stubs, unloading, and debugging. Stack
traces don't show interpreted methods. `typeof(T)` in a compiled generic *method* sees `object` for a plugin class, so
`ToArray()` on plugin objects gives an `object[]`.

## Risks

1. **ILC assumes that it knows all types.** If nothing in the app overrides a virtual method, or only one class implements
   an interface, it calls the method directly and ignores the plugin. The test crashed on this. `--noscan` avoids it but
   costs 89 KiB (brotli) in the small app. The right fix is in `ScannedDevirtualizationManager` (`ILScanner.cs`): treat types
   that the app opens for plugins as if unknown types derive from them. That hook is not written or tested.
2. **It depends on internals of the runtime**, such as the layout of `MethodTable` and `OpenMethodResolver`. It has to live
   in this repository, be built with CoreLib, and have tests that run on each upstream merge.
3. **Size.** The interpreter is a fixed cost, but the .NET API for plugins can become larger than the app.
4. **Security.** There is no sandbox. A plugin from the network can do all that the app can do, and wrong IL can damage
   memory. Apps should only load plugins they trust, for example with a signature check.
5. **Wide surface.** IL has many rare cases. Running the existing IL tests through the interpreter would find most mistakes;
   this prototype only has its own tests.

## Remaining work, one pull request each

1. ILC: an option or attribute that marks types as open for plugins (risk 1), with tests. Small, and needed first.
2. Move the interpreter into the runtime build behind a feature switch that is off by default, and replace
   `RuntimeAccess.cs` and `access` by direct calls.
3. ILC: generate the entry stubs for the open types, also for structs, instead of the list by hand.
4. Names for plugin types: a small hook in reflection, so that `ToString()` of exceptions and enums works.
5. Run the IL tests of the repository through the interpreter in CI, and fix what they find.
6. `async` methods, and generic types over plugin structs (with interpreted versions of the common collections).
7. The keep tool as an MSBuild item, for example `<PluginReference Include="Plugin.dll" />`, and documentation.
8. The rest of the missing list, and stack traces.
9. Speed: merge common instruction pairs, and maybe later generate WebAssembly in browsers.

After 1 to 4, a browser game can use it for simple plugins.

## Running the tests

In `test/Host`, with the SDK of the repository or a .NET 11 SDK. The packages come from nuget.org:

```powershell
dotnet publish -c Release -r wasi-wasm -p:OpenWorld=true
wasmtime run ../../../../../../artifacts/interp/bin/Host/Release/net11.0/wasi-wasm/publish/Host.wasm
```

The app takes an argument: `wide` runs the 29 other C# features, `bench` measures the speed. Use `-r browser-wasm`,
`-p:WasmEnableThreads=true`, or `-r win-x64 -p:NativeCodeGen=llvm` for the other targets, and `-p:Variant=Hello`,
`Referenced`, `Small` or `Framework` for the apps of the size table. Run `gen-ops.py` and `gen-stubs.py` after a change of
the instructions or stubs.
