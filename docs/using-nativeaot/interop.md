# Managed/Native Interop in AOT

## Direct PInvoke Calls

The PInvoke calls in AOT compiled binaries are bound lazily at runtime by default for better compatibility. The AOT compiler
can be configured to generate direct calls for selected PInvoke methods that are bound during startup. The unmanaged libraries 
and entrypoints referenced via direct calls have to be always available at runtime, otherwise the native binary fails to start.

The benefits of direct PInvoke calls are:
- Direct PInvoke calls have *better steady state performance*
- Direct PInvoke calls make it possible to *link the unmanaged dependencies statically*

The direct PInvoke generation can be configured using `<DirectPInvoke>` items in your .csproj file. The item name can be either `modulename`
that enables direct calls for all module entrypoints, or `modulename!entrypointname` that enables direct call for specific module and entrypoint
only.

`<DirectPInvokeList>filename</DirectPInvokeList>` items in your .csproj file allow specifying a list in external file. It is useful when
specification of PInvoke direct calls is long and it is not practical to specify it using individual `<DirectPInvoke>` items. The file can
contain empty lines and comments starting with `#`.

Examples:

```xml
<ItemGroup>
  <!-- Generate direct PInvoke calls for everything in __Internal -->
  <!-- This option is replicates Mono AOT behavior that generates direct PInvoke calls for __Internal -->
  <DirectPInvoke Include="__Internal" />
  <!-- Generate direct PInvoke calls for everything in libc (also matches libc.so on Linux or libc.dylib on macOS --> 
  <DirectPInvoke Include="libc" />
  <!-- Generate direct PInvoke calls for Sleep in kernel32 (also matches kernel32.dll on Windows) -->
  <DirectPInvoke Include="kernel32!Sleep" />
  <!-- Generate direct PInvoke for all APIs listed in DirectXAPIs.txt -->
  <DirectPInvokeList Include="DirectXAPIs.txt" />
</ItemGroup>
```

### Linking

To statically link against a unmanaged library, you'll need to specify `<NativeLibrary Include="filename" />` pointing to `.lib` file on Windows and `.a` file on Unix

Examples:

```xml
<ItemGroup>
  <!-- Generate direct PInvokes for Dependency -->
  <DirectPInvoke Include="Dependency" />
  <!-- Specify library to link against -->
  <NativeLibrary Include="Dependency.lib" Condition="$(RuntimeIdentifier.StartsWith('win'))" />
  <NativeLibrary Include="Dependency.a" Condition="!$(RuntimeIdentifier.StartsWith('win'))" />
</ItemGroup>
```

## Native Exports

The native AOT compiler will export methods annotated with `UnmanagedCallersOnlyAttribute` and explicitly specified name as
public C entrypoints. It makes it possible to either dynamically or statically link the AOT compiled modules into external
programs. More details are in [NativeLibrary Sample](../../samples/NativeLibrary).

## WIT bindings on WASI

A `wasi-wasm` application is a WebAssembly component, whose imports and exports are described by a WIT world. A source generator
writes the C# side of a world. It is in the package [`Microsoft.DotNet.ILCompiler.LLVM.Wasi`](compiling.md#wasi-host-services),
so there is nothing else to install, and an IDE sees the types without a build. Name the WIT files:

```xml
<ItemGroup>
  <WasmWitBindings Include="wit" World="my-world" />
</ItemGroup>
```

The item is a `.wit` file, or a directory with the files of a package and its dependencies in `deps`. Its metadata is
optional:

- `World`: the world to generate, when the package has more than one.
- `Features`: the `@unstable` features to include, separated by commas.
- `Public`: `true` makes the generated types `public` instead of `internal`.
- `Namespace`: a namespace in front of the ones of the packages.

The build gives the linker the world too, so a `WasmComponentTypeWit` item is not needed. An interface or function that the
application does not use is not imported. Errors in a WIT file have their file and line. An application with exports is a
library (`OutputType` `Library`, `NativeLib` `Shared`).

The namespace is the one of the WIT package: `example:shop` is `Example.Shop`. It gets the version of the package, as in
`Example.Shop.V1_0_0`, only when the project uses more than one.

```wit
package example:shop;

interface orders {
  enum problem { sold-out, unknown }
  resource basket {
    constructor(customer: string);
    add: func(product: string, count: u32) -> result<u32, problem>;
  }
  order: func(basket: basket) -> result<string, problem>;
}

world my-world {
  import orders;
  export greet: func(name: option<string>) -> string;
}
```

An imported interface is a static class. Its types are nested in it. An exported interface `orders`, or a world with exported
functions, is a C# interface, which a class with the attribute `[WitExport]` implements:

```csharp
using Example.Shop;
using System.Runtime.InteropServices.Wasi;

[WitExport]
class Greeter : IMyWorld
{
    public static string Greet(string? name)
    {
        using var basket = new Orders.Basket("Ada");
        try
        {
            basket.Add("tea", 2);
            return Orders.Order(basket);
        }
        catch (WitException<Orders.Problem> exception)
        {
            return $"No order: {exception.Error}";
        }
    }
}
```

| WIT | C# |
|---|---|
| `u8`, `s32`, `f64`, `string`, `bool`, ... | `byte`, `int`, `double`, `string`, `bool`, ... |
| `char` | `System.Text.Rune` |
| `list<T>` | `T[]` |
| `option<T>` | `T?`, or `WitOption<T>` for an option of an option |
| `tuple<A, B>` | `(A, B)` |
| `record` | a struct, with a constructor and properties |
| `variant` | a struct: `Shape.Circle(5)` creates a case, `Tag` is the case, and `AsCircle` is its value |
| `enum`, `flags` | an enum |
| `result<T, E>` | the function returns `T`, and throws `WitException<E>`. Inside another type, it is a `WitResult<T, E>` |
| `resource` | a class that implements `IDisposable` |
| `async func` | a method with the suffix `Async` and a `CancellationToken`, which returns `Task` or `Task<T>` |
| `stream<u8>` | `System.IO.Stream` |
| `stream<T>` | `IAsyncEnumerable<T>` |
| `future<T>` | `Task<T>`. For `future<result<T, E>>`, a `Task<T>` that fails with `WitException<E>` |

- An exported function returns the error of its `result` by throwing `WitException<E>`. Any other exception ends the component.
- A name that C# does not allow in its place changes: a function with the name of its interface is `Invoke`, and a type gets
  its kind, as `Network.NetworkResource`.
- An **imported resource** that is not disposed drops its handle when it is collected. One that came from another resource
  goes first, as the hosts of WASI need for a stream and its body. This holds for the finalizers only: dispose them in that
  order too.
- An **exported resource** is an abstract class in the generated interface, which the application derives from. Its constructor
  and static functions are functions of the interface: `CreateBasket`, and `BasketMerge` for a static function `merge`. The
  object is kept alive until the other side drops its handle, which calls `Dispose(bool)` once.

`src/tests/nativeaot/SmokeTests/WitBindings` has an example of each. Maps, lists with a fixed length and error contexts are not
supported: functions with them are left out, with a warning.

### Async functions, streams and futures

These need WASI preview 3 (`WasiVersion=p3`); for another version, they are an error. They share the event loop of the runtime
with timers, `HttpClient` and the rest of .NET.

```csharp
// download: async func(name: string) -> result<stream<u8>, problem>
using Stream stream = await Feed.DownloadAsync("a.txt", cancellationToken);

// upload: async func(name: string, data: stream<u8>) -> result<u64, problem>
ulong size = await Feed.UploadAsync("b.txt", File.OpenRead("b.txt"), cancellationToken);

// watch: func(products: list<string>) -> stream<price>
await foreach (Feed.Price price in Feed.Watch(["tea"])) { ... }
```

- **Cancelling the token** of an import cancels the call. A stream that was passed to it is not read any further then. The token
  of an export is cancelled when the caller cancels the call. If the method ends with an `OperationCanceledException` then, the
  call ends without a result.
- **What the app receives** is read when it asks for it. The items of a stream can be enumerated once. Disposing a `Stream`, or
  ending the enumeration, drops the stream. One that is not used at all is dropped when it is collected, and so is a `Task` that
  nobody awaits. Its error is ignored.
- **What the app passes on** can be any `Stream`, `IAsyncEnumerable<T>` or `Task<T>`. The generated code copies it until the
  source ends or the reader has enough, and then **disposes the source**. The copy can go on after the call returned.
  Elements of an `IAsyncEnumerable<T>` that are ready without waiting are written together, up to 1 KB, so the source can be
  some elements ahead of the reader.
- **When a source fails**, the reader only sees the end of the stream: the component model has no error for it. The exception goes
  to the standard error of the component. An interface that has to pass on errors has a `future<result<_, E>>` next to the stream.
- **When a passed `Task` fails** with `WitException<E>`, and the future has a `result<_, E>`, the reader gets the error. Any other
  exception ends the component, because a future cannot end without a value.
- **An async export** that returned stays alive until the streams and futures that it passed on are written, in its result as well
  as in resources such as the body of an HTTP response. While it waits, other calls run in the same instance.
- **An export that is not async** can return a stream or future too, but ends when it returns: what is left to write is only
  written while an async export runs. The generator warns about it.
- **A read can outlive its export**, such as the one of a future that nobody awaits. It pauses when the export ends, and goes on
  when the next async export runs, since a value that arrives in between would make wasmtime (48.0.12) fail.
- **A blocking wait** works in an async export, but no other call can go on until it ends. In a synchronous export it throws.

`eng/pipelines/runtimelab/smoke-test-wasi-p3-streams` has two components that call each other this way.

## Async imports on WASI preview 3

The [generated bindings](#wit-bindings-on-wasi) do all of this. It is only needed for a declaration that an app writes itself.

An app with `WasiVersion=p3` can await the async functions (`async func` in WIT) that it imports. Declare the import with its
async ABI, whose name has the prefix `[async-lower]`, and turn what it returns into a task with `WasiAsync.FromSubtask`. The
class is in the package [`Microsoft.DotNet.ILCompiler.LLVM.Wasi`](compiling.md#wasi-host-services); an app that uses it without
the reference does not build. Timers, `HttpClient` and the rest of .NET don't need the package.

```csharp
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;

[WasmImportLinkage]
[DllImport("wasi:clocks/monotonic-clock@0.3.0", EntryPoint = "[async-lower]wait-until")]
static extern int WaitUntil(ulong when);

await WasiAsync.FromSubtask(WaitUntil(when), cancellationToken);
```

- The app's WIT world, in `WasmComponentTypeWit`, imports the interface. Definitions of the same interface in several WIT files
  are merged, and have to use the same types.
- A function with a result, or with more than four flat parameters, takes pointers to memory for them. That memory has to stay
  valid until the task completes, so allocate it with `NativeMemory`. Read the result after the `await`.
- Cancelling the token cancels the call. The task is cancelled once the function confirms it, or completes when the function
  returned anyway.

### Streams and futures

A `stream<T>` or `future<T>` is a handle to one of its two ends. The functions that work on it are imports named after the
function that has it in its type, with its position among the streams and futures there: `[async-lower][stream-read-0]write-via-stream`.
Declare the ones you need and pass them to `WasiAsync`:

- `OpenRead` and `OpenWrite` return a `System.IO.Stream` for an end of a `stream<u8>`. A read returns what is there, and 0 at the
  end. Disposing the writer ends the stream; a write throws `IOException` after the reader has closed. The synchronous `Read`
  and `Write` work where a [blocking wait](limitations.md) does.
- `ReadFuture` returns a `Task<T>` for the value of a `future<T>`, and `WriteFuture` completes one. They take a function that
  reads or writes the value in the memory layout of the canonical ABI.

### Async exports

A method that returns a task can be an `async func` export of a component. It takes two exports, which the host calls: one that
starts the method, and a callback for the events that it waits for. `WasiAsync` does the work for both. For
`add-later: async func(a: u32, b: u32) -> u32` in the world of a library (`NativeLib=Shared`):

```csharp
[UnmanagedCallersOnly(EntryPoint = "[async-lift]add-later")]
static int AddLater(uint a, uint b) => WasiAsync.Export(token => AddLaterAsync(a, b, token), ReturnAddLater);

[UnmanagedCallersOnly(EntryPoint = "[callback][async-lift]add-later")]
static int AddLaterCallback(int code, int waitable, int payload) => WasiAsync.ExportCallback(code, waitable, payload);

[WasmImportLinkage]
[DllImport("[export]$root", EntryPoint = "[task-return]add-later")]
static extern void ReturnAddLater(uint result);

static async Task<uint> AddLaterAsync(uint a, uint b, CancellationToken cancellationToken) { ... }
```

For a function of an interface, the names are `[async-lift]<interface>#<function>`, with `[export]<interface>` as the module of
`[task-return]<function>`.

- While the method waits, the component returns to the host, which can call it again: several calls run at the same time, on one
  thread. They share the event loop, the thread pool and static state.
- The token is cancelled when the caller cancels the call. When the method then ends with an `OperationCanceledException`, the
  call ends without a result.
- An exception that the method does not handle ends the component, as in other exports. Catch the ones that the caller should
  see, and return them as the error of a WIT `result`.
- `afterReturn` runs after the result went to the caller, for example to write a stream that is part of it. The export ends
  when its task does.
- Blocking waits work in an async export, but no other call can go on until they end. In a synchronous export they throw.
- Work that is left when the last export has ended goes on with the next call.
