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

## Async imports on WASI preview 3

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

`eng/pipelines/runtimelab/smoke-test-wasi-p3` has the declarations for `wasi:cli/stdout`.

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

`eng/pipelines/runtimelab/smoke-test-wasi-p3-exports` has these exports, and one for the `wasi:http` handler of `wasmtime serve`.

## WIT bindings on WASI

A `wasi-wasm` application is a WebAssembly component, whose imports and exports are described by a WIT world. The build
generates the C# side of a world with [wit-bindgen](https://github.com/bytecodealliance/wit-bindgen): the declarations,
the conversion of strings, lists, records, variants and results, and the classes of resources. Install wit-bindgen (its
releases have executables for all hosts; the tests use version 0.64.1), put it on the path or set `WitBindgenPath` or the
`WIT_BINDGEN_PATH` environment variable, and name the WIT files:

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

The generated files are in `obj`, under `wit`. The build compiles them and gives the linker the world, so a
`WasmComponentTypeWit` item is not needed. An interface or function that the application does not use is not imported.

### Imports and exports

An imported interface `example:shop/orders` of the world `my-world` becomes `MyWorldWorld.wit.Imports.example.shop.IOrdersImports`,
with a static method for each function. A `result` returns its value, and throws `WitException` for its error.

For an exported interface, the application writes the class that the generated code calls, `OrdersExportsImpl` in the
namespace `MyWorldWorld.wit.Exports.example.shop`, which implements the generated `IOrdersExports`. Functions that the
world exports itself are static methods of `MyWorldWorldExportsImpl`, in the namespace `MyWorldWorld`. An application with
exports is a library (`OutputType` `Library`, `NativeLib` `Shared`).

### Resources

- An **imported resource** is a class with a constructor and methods. The object owns its handle: `Dispose` drops it, once.
  Passing the object to a function that takes ownership (`own<T>`) takes the handle away from the object.
- An object that is not disposed drops its handle when it is collected. Resources of the `wasi` packages are the
  exception, because their hosts trap when a resource is dropped before the ones that were created from it, and finalizers
  have no order: always dispose those. Set `WasmWitFinalizeResources` to `false` to turn this off for all resources, when
  the resources of another package have the same rule.
- A **borrowed handle** (`borrow<T>`) that an export receives is only valid for the call: the object has no handle after it.
- An **exported resource** is a class nested in the implementation of its interface, which derives from the generated class
  of the resource and implements its interface. The runtime keeps the object alive in a handle table until the other side
  drops its handle, and then calls `Dispose`.

### The source generator

With `WasmWitGenerator`, a source generator writes the bindings instead of wit-bindgen. It is in the package
[`Microsoft.DotNet.ILCompiler.LLVM.Wasi`](compiling.md#wasi-host-services), so there is nothing else to install, and an IDE
sees the types without a build. Errors in a WIT file have their file and line. Functions that are `async` or have a `stream`
or `future` are left out with the warning `WIT0002` for now.

```xml
<PropertyGroup>
  <WasmWitGenerator>true</WasmWitGenerator>
</PropertyGroup>
<ItemGroup>
  <WasmWitBindings Include="wit" World="my-world" />
</ItemGroup>
```

The namespace is the one of the WIT package: `example:shop` is `Example.Shop`. It gets the version of the package, as in
`Example.Shop.V1_0_0`, only when the project uses more than one. The metadata `Namespace` puts another one in front.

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

- An exported function returns the error of its `result` by throwing `WitException<E>`. Any other exception ends the component.
- A name that C# does not allow in its place changes: a function with the name of its interface is `Invoke`, and a type gets
  its kind, as `Network.NetworkResource`.
- An **imported resource** that is not disposed drops its handle when it is collected. One that came from another resource
  goes first, as the hosts of WASI need for a stream and its body. This holds for the finalizers only: dispose them in that
  order too.
- An **exported resource** is an abstract class in the generated interface, which the application derives from. Its constructor
  and static functions are functions of the interface: `CreateBasket`, and `BasketMerge` for a static function `merge`. The
  object is kept alive until the other side drops its handle, which calls `Dispose(bool)` once.

`src/tests/nativeaot/SmokeTests/WitBindings` has an example of each.
