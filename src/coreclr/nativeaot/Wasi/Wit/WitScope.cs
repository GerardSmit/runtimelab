// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.Collections.Generic;
using System.ComponentModel;
using System.Text;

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
            this = default;
        }

        /// <summary>
        /// Hands the memory of the scope over to the caller of an export. The generated code has the result itself in a static
        /// area, after the place for a pointer to this memory.
        /// </summary>
        public int ReturnResult(nint result)
        {
            *(byte**)(result - HeaderSize) = _blocks;
            this = default;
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

        /// <summary>The exception for a case that a variant does not have.</summary>
        public static Exception InvalidCase() => new InvalidOperationException("The variant does not have this case.");
    }
}
