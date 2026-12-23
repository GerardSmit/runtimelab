// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>What a call through generated bindings holds: the memory of its parameters or result, and its borrowed handles.</summary>
    /// <remarks>For generated code.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
#if WASI_LIBRARY
    public
#endif
    unsafe struct WitScope
    {
        private const int BlockSize = 1024;
        // The size of a block's link to the block before it, with the alignment of the canonical ABI.
        private const int HeaderSize = 8;

        private byte* _blocks;
        private byte* _next;
        private int _available;
        private List<WitResource>? _borrowed;
        private WitResource[]? _origins;
        // For async functions.
        private List<WitCopy>? _copies;
        private List<WitCopy>? _runningCopies;
        private List<(object Resource, int Handle)>? _given;
        private List<object>? _kept;

        /// <summary>Allocates memory that <see cref="Free"/>, or <see cref="FreeResult"/> for a result, frees.</summary>
        public nint Allocate(int size, int alignment)
        {
            int padding = (int)(-(nint)_next & (alignment - 1));
            if (size > _available - padding)
            {
                int blockSize = Math.Max(size, BlockSize - HeaderSize);
                byte* block = (byte*)NativeMemory.Alloc((nuint)blockSize + HeaderSize);
                *(byte**)block = _blocks;
#if WIT_FILL_FREED_MEMORY
                *(int*)(block + sizeof(int)) = blockSize;
#endif
                _blocks = block;
                _next = block + HeaderSize;
                _available = blockSize;
                padding = 0;
            }
            byte* result = _next + padding;
            _next = result + size;
            _available -= padding + size;
            return (nint)result;
        }

        /// <summary>Allocates memory for the elements of a list.</summary>
        public nint AllocateList(int count, int size, int alignment) => count == 0 ? alignment : Allocate(checked(count * size), alignment);

        /// <summary>Frees the memory.</summary>
        public void Free()
        {
            FreeBlocks(_blocks);
            ForgetBlocks();
        }

        private void ForgetBlocks()
        {
            _blocks = null;
            _next = null;
            _available = 0;
        }

        /// <summary>
        /// Hands the memory of the scope over to the caller of an export. The generated code has the result itself in a static
        /// area, after the place for a pointer to this memory.
        /// </summary>
        public int ReturnResult(nint result)
        {
            *(byte**)(result - HeaderSize) = _blocks;
            ForgetBlocks();
            return (int)result;
        }

        /// <summary>
        /// Frees the memory that a result refers to: the "cabi_post_" function of an export. The result itself stays, since
        /// some hosts (jco) call this before they read the numbers in it.
        /// </summary>
        public static void FreeResult(int result) => FreeBlocks(*(byte**)((nint)result - HeaderSize));

        private static void FreeBlocks(byte* block)
        {
            while (block != null)
            {
                byte* previous = *(byte**)block;
#if WIT_FILL_FREED_MEMORY
                // For tests: shows a read of freed memory whatever the allocator does with it.
                NativeMemory.Fill(block, (nuint)(*(int*)(block + sizeof(int)) + HeaderSize), 0xDD);
#endif
                NativeMemory.Free(block);
                block = previous;
            }
        }

        /// <summary>Writes the characters of a string.</summary>
        public int LowerString(string value, out int length)
        {
            length = Encoding.UTF8.GetByteCount(value);
            nint result = AllocateList(length, 1, 1);
            Encoding.UTF8.GetBytes(value, new Span<byte>((void*)result, length));
            return (int)result;
        }

        /// <summary>Writes the characters of a string, and their address and number to <paramref name="target"/>.</summary>
        public void LowerString(string value, nint target)
        {
            *(int*)target = LowerString(value, out int length);
            *(int*)(target + 4) = length;
        }

        /// <summary>Copies an array of numbers.</summary>
        public int LowerArray<T>(T[] value) where T : unmanaged
        {
            nint result = AllocateList(value.Length, sizeof(T), sizeof(T));
            value.CopyTo(new Span<T>((void*)result, value.Length));
            return (int)result;
        }

        /// <summary>Copies an array of numbers, and writes the address and the length to <paramref name="target"/>.</summary>
        public void LowerArray<T>(T[] value, nint target) where T : unmanaged
        {
            *(int*)target = LowerArray(value);
            *(int*)(target + 4) = value.Length;
        }

        /// <summary>Reads a string, and frees its memory.</summary>
        public static string LiftString(int address, int length)
        {
            string result = Encoding.UTF8.GetString((byte*)(nint)address, length);
            FreeList(address, length);
            return result;
        }

        /// <summary>Reads an array of numbers, and frees its memory.</summary>
        public static T[] LiftArray<T>(int address, int length) where T : unmanaged
        {
            T[] result = new ReadOnlySpan<T>((void*)(nint)address, length).ToArray();
            FreeList(address, length);
            return result;
        }

        /// <summary>Creates the array for the elements of a list.</summary>
        public static T[] CreateArray<T>(int length) => length == 0 ? Array.Empty<T>() : new T[length];

        /// <summary>Frees the memory of a list that the component got. An empty list has none.</summary>
        public static void FreeList(int address, int length)
        {
            if (length != 0)
            {
                NativeMemory.Free((void*)(nint)address);
            }
        }

        /// <summary>Adds a resource that the call borrows, and that the resources it returns can depend on.</summary>
        public void AddOrigin(WitResource resource)
        {
            WitResource[] origins = _origins ?? Array.Empty<WitResource>();
            Array.Resize(ref origins, origins.Length + 1);
            origins[^1] = resource;
            _origins = origins;
        }

        /// <summary>Makes a returned resource depend on the ones that the call borrowed.</summary>
        public readonly T Own<T>(T resource) where T : WitResource
        {
            if (_origins is not null)
            {
                resource.SetOrigins(_origins);
            }
            return resource;
        }

        /// <summary>Adds a resource that is lent to an export.</summary>
        public T Borrow<T>(T resource) where T : WitResource
        {
            (_borrowed ??= new List<WitResource>()).Add(resource);
            return resource;
        }

        /// <summary>Gives the borrowed handles back, which an export has to do before it returns.</summary>
        public void EndBorrows()
        {
            if (_borrowed is not null)
            {
                foreach (WitResource resource in _borrowed)
                {
                    if (!resource.IsDisposed)
                    {
                        resource.Dispose();
                    }
                }
                _borrowed = null;
            }
        }

        /// <summary>Keeps an object, with the handle that it owns, until an async call ends.</summary>
        public void Keep(object value) => (_kept ??= new List<object>()).Add(value);

        /// <summary>Passes on the ownership of a resource, unless the other side does not take it.</summary>
        public int Give(WitResource resource)
        {
            int handle = resource.TakeHandle();
            (_given ??= new List<(object, int)>()).Add((resource, handle));
            return handle;
        }

        /// <summary>Passes on the ownership of a resource of the application. It is disposed if the other side does not take it.</summary>
        public int Give(WitExportedResource resource)
        {
            int handle = resource.TakeHandle();
            (_given ??= new List<(object, int)>()).Add((resource, handle));
            return handle;
        }

        /// <summary>Passes on a <c>stream&lt;u8&gt;</c>.</summary>
        public int Pass(WitChannel channel, Stream source) => Pass(new WitByteCopy(channel, source));

        /// <summary>Passes on a <c>stream</c>.</summary>
        public int Pass<T>(WitChannel<T> channel, IAsyncEnumerable<T> source) => Pass(new WitItemCopy<T>(channel, source));

        /// <summary>Passes on a <c>future</c>.</summary>
        public int Pass<T>(WitChannel<T> channel, Task<T> source) => Pass(new WitValueCopy<T>(channel, source));

        /// <summary>Passes on a <c>future</c> without a value.</summary>
        public int Pass(WitChannel<ValueTuple> channel, Task source) => Pass(new WitValueCopy<ValueTuple>(channel, source.ContinueWith(static task =>
        {
            task.GetAwaiter().GetResult();
            return default(ValueTuple);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)));

        private int Pass(WitCopy copy)
        {
            (_copies ??= new List<WitCopy>()).Add(copy);
            return copy.Readable;
        }

        internal readonly bool HasCopies => _copies is not null;

        // Whether one more element of a stream can go into the same write. Not after one with handles, which the scope takes
        // back when the reader does not get to it, and not when the strings and lists need a second block.
        internal readonly bool CanTakeMore => _copies is null && _given is null && (_blocks == null || *(byte**)_blocks == null);

        /// <summary>Starts to write the streams and futures that were passed on, and returns when they end, or null without any.</summary>
        public Task? RunCopies(CancellationToken cancellationToken = default)
        {
            List<WitCopy>? copies = _copies;
            if (copies is null)
            {
                return null;
            }
            _copies = null;
            _runningCopies = copies;
            Task[] tasks = new Task[copies.Count];
            for (int i = 0; i < tasks.Length; i++)
            {
                tasks[i] = copies[i].RunAsync(cancellationToken);
            }
            Task result = Task.WhenAll(tasks);
            WitCall.OnCopiesStarted(result);
            return result;
        }

        /// <summary>Takes back what was passed on, when the other side did not take it.</summary>
        internal readonly void TakeBack()
        {
            // A call that waits until the other side accepts it already runs its copies.
            if ((_copies ?? _runningCopies) is List<WitCopy> copies)
            {
                foreach (WitCopy copy in copies)
                {
                    copy.DropReadable();
                }
            }
            if (_given is not null)
            {
                foreach ((object resource, int handle) in _given)
                {
                    if (resource is WitResource imported)
                    {
                        imported.TakeBack(handle);
                    }
                    else
                    {
                        WitExportedResource.FromHandle((WitExportedResource)resource, handle).Dispose();
                    }
                }
            }
        }

        /// <summary>The exception for a case that a variant does not have.</summary>
        public static Exception InvalidCase() => new InvalidOperationException("The variant does not have this case.");
    }
}
