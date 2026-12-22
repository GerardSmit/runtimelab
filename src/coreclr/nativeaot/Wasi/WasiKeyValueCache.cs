// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Extensions.Caching.Distributed
{
    /// <summary>A distributed cache in a bucket of the WASI host, over <c>wasi:keyvalue/store</c>.</summary>
    /// <remarks>
    /// The host calls are synchronous, so the asynchronous methods complete before they return. The interface cannot
    /// expire a value: entry options which ask for it are rejected.
    /// </remarks>
    public sealed unsafe class WasiKeyValueCache : IDistributedCache, IDisposable
    {
        private const string Store = "wasi:keyvalue/store@0.2.0-draft";

        private int _bucket;
        private bool _disposed;

        /// <summary>Opens a bucket of the host.</summary>
        /// <param name="bucket">The name of the bucket. The empty name is the default bucket of Wasmtime.</param>
        /// <exception cref="PlatformNotSupportedException">The application does not run on WASI.</exception>
        public WasiKeyValueCache(string bucket = "")
        {
            // The imports only exist on WASI. The check also removes them from applications for other platforms.
            if (!OperatingSystem.IsWasi())
            {
                throw new PlatformNotSupportedException();
            }

            ArgumentNullException.ThrowIfNull(bucket);

            // result<bucket, error>
            int* result = stackalloc int[4];
            byte[] name = Encoding.UTF8.GetBytes(bucket);
            fixed (byte* pointer = name)
            {
                Open(pointer, name.Length, result);
            }

            ThrowIfError(result);
            _bucket = result[1];
        }

        /// <summary>Releases the bucket.</summary>
        ~WasiKeyValueCache() => Close();

        /// <inheritdoc />
        public void Dispose()
        {
            Close();
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc />
        public byte[]? Get(string key)
        {
            if (!OperatingSystem.IsWasi())
            {
                throw new PlatformNotSupportedException();
            }

            // result<option<list<u8>>, error>
            int* result = stackalloc int[4];
            byte[] name = Encode(key);
            fixed (byte* pointer = name)
            {
                BucketGet(_bucket, pointer, name.Length, result);
            }

            GC.KeepAlive(this);
            ThrowIfError(result);
            if (*(byte*)(result + 1) == 0)
            {
                return null;
            }

            byte[] value = new ReadOnlySpan<byte>((void*)result[2], result[3]).ToArray();
            if (result[3] != 0)
            {
                NativeMemory.Free((void*)result[2]);
            }

            return value;
        }

        /// <inheritdoc />
        /// <exception cref="NotSupportedException">The options ask for an expiration.</exception>
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            if (!OperatingSystem.IsWasi())
            {
                throw new PlatformNotSupportedException();
            }

            ArgumentNullException.ThrowIfNull(value);
            ArgumentNullException.ThrowIfNull(options);
            if (options.AbsoluteExpiration is not null || options.AbsoluteExpirationRelativeToNow is not null || options.SlidingExpiration is not null)
            {
                throw new NotSupportedException("wasi:keyvalue cannot expire values.");
            }

            // result<_, error>
            int* result = stackalloc int[4];
            byte[] name = Encode(key);
            fixed (byte* namePointer = name)
            fixed (byte* valuePointer = value)
            {
                BucketSet(_bucket, namePointer, name.Length, valuePointer, value.Length, result);
            }

            GC.KeepAlive(this);
            ThrowIfError(result);
        }

        /// <inheritdoc />
        public void Remove(string key)
        {
            if (!OperatingSystem.IsWasi())
            {
                throw new PlatformNotSupportedException();
            }

            // result<_, error>
            int* result = stackalloc int[4];
            byte[] name = Encode(key);
            fixed (byte* pointer = name)
            {
                BucketDelete(_bucket, pointer, name.Length, result);
            }

            GC.KeepAlive(this);
            ThrowIfError(result);
        }

        /// <inheritdoc />
        /// <remarks>There is no sliding expiration to reset.</remarks>
        public void Refresh(string key) => ArgumentNullException.ThrowIfNull(key);

        /// <inheritdoc />
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
            token.IsCancellationRequested ? Task.FromCanceled<byte[]?>(token) : Task.FromResult(Get(key));

        /// <inheritdoc />
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            if (token.IsCancellationRequested)
            {
                return Task.FromCanceled(token);
            }

            Set(key, value, options);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task RefreshAsync(string key, CancellationToken token = default)
        {
            if (token.IsCancellationRequested)
            {
                return Task.FromCanceled(token);
            }

            Refresh(key);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            if (token.IsCancellationRequested)
            {
                return Task.FromCanceled(token);
            }

            Remove(key);
            return Task.CompletedTask;
        }

        private byte[] Encode(string key)
        {
            ArgumentNullException.ThrowIfNull(key);
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Encoding.UTF8.GetBytes(key);
        }

        private void Close()
        {
            // The finalizer also runs when the constructor threw, without a bucket.
            if (!_disposed && _bucket != 0 && OperatingSystem.IsWasi())
            {
                BucketDrop(_bucket);
            }

            _disposed = true;
        }

        private static void ThrowIfError(int* result)
        {
            if (*(byte*)result == 0)
            {
                return;
            }

            // variant error { no-such-store, access-denied, other(string) }
            string message = *(byte*)(result + 1) switch
            {
                0 => "no such store",
                1 => "access denied",
                _ => Take(result[2], result[3]),
            };
            throw new InvalidOperationException("wasi:keyvalue/store failed: " + message);
        }

        private static string Take(int pointer, int length)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            string value = Encoding.UTF8.GetString((byte*)pointer, length);
            NativeMemory.Free((void*)pointer);
            return value;
        }

        [DllImport(Store, EntryPoint = "open"), WasmImportLinkage]
        private static extern void Open(byte* name, int nameLength, int* result);

        [DllImport(Store, EntryPoint = "[method]bucket.get"), WasmImportLinkage]
        private static extern void BucketGet(int bucket, byte* key, int keyLength, int* result);

        [DllImport(Store, EntryPoint = "[method]bucket.set"), WasmImportLinkage]
        private static extern void BucketSet(int bucket, byte* key, int keyLength, byte* value, int valueLength, int* result);

        [DllImport(Store, EntryPoint = "[method]bucket.delete"), WasmImportLinkage]
        private static extern void BucketDelete(int bucket, byte* key, int keyLength, int* result);

        [DllImport(Store, EntryPoint = "[resource-drop]bucket"), WasmImportLinkage]
        private static extern void BucketDrop(int bucket);
    }
}
