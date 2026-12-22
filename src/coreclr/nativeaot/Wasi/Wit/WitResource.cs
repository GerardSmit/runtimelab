// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.ComponentModel;

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>A handle of a component, for the constructors of generated classes.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
#if WASI_LIBRARY
    public
#endif
    readonly struct WitHandle
    {
        /// <summary>Wraps a handle.</summary>
        public WitHandle(int value) => Value = value;

        /// <summary>The index in the handle table of the component.</summary>
        public int Value { get; }
    }

    /// <summary>A resource that another component or the host implements.</summary>
    /// <remarks>
    /// The object owns its handle. <see cref="Dispose"/> drops it, and passing the object to a function that takes ownership
    /// takes it away. A handle that is still there when the object is collected is dropped then.
    /// <para>
    /// A resource can depend on the ones that it came from: the hosts of WASI trap when a stream outlives its body. Finalizers
    /// have no order, so an object keeps the objects that it was created from, and their finalizers leave it to the last of
    /// those to drop the handle. <see cref="Dispose"/> does not wait: dispose the resources that came from others first.
    /// </para>
    /// </remarks>
#if WASI_LIBRARY
    public
#endif
    abstract class WitResource : IDisposable
    {
        private int _handle;
        // How many objects were created from this one and still have their handle.
        private int _dependents;
        private bool _isFinalized;
        private WitResource[]? _origins;

        /// <summary>Creates an object that gets its handle from <see cref="SetHandle"/>.</summary>
        protected WitResource()
        {
        }

        /// <summary>Creates an object that owns a handle.</summary>
        protected WitResource(WitHandle handle) => _handle = handle.Value;

        /// <summary>Drops the handle if the object still has it.</summary>
        ~WitResource()
        {
            _isFinalized = true;
            if (_dependents == 0)
            {
                Release();
            }
        }

        /// <summary>Whether the handle was dropped or passed on.</summary>
        public bool IsDisposed => _handle == 0;

        /// <summary>The handle, to lend it to a function.</summary>
        /// <exception cref="ObjectDisposedException">The handle was dropped or passed on.</exception>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int Handle
        {
            get
            {
                ObjectDisposedException.ThrowIf(_handle == 0, this);
                return _handle;
            }
        }

        /// <summary>Sets the handle that the constructor of the resource returned.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected void SetHandle(int handle) => _handle = handle;

        /// <summary>Calls the function that drops a handle of the resource.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected abstract void DropHandle(int handle);

        /// <summary>Takes the handle away from the object, to pass on its ownership.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int TakeHandle()
        {
            int handle = Handle;
            _handle = 0;
            GC.SuppressFinalize(this);
            LeaveOrigins();
            return handle;
        }

        // Undoes TakeHandle, when the handle did not reach the other side.
        internal void TakeBack(int handle)
        {
            _handle = handle;
            GC.ReRegisterForFinalize(this);
        }

        /// <summary>Drops the handle.</summary>
        public void Dispose()
        {
            GC.SuppressFinalize(this);
            Release();
        }

        internal void SetOrigins(WitResource[] origins)
        {
            _origins = origins;
            foreach (WitResource origin in origins)
            {
                origin._dependents++;
            }
        }

        private void Release()
        {
            int handle = _handle;
            if (handle != 0)
            {
                _handle = 0;
                DropHandle(handle);
                LeaveOrigins();
            }
        }

        private void LeaveOrigins()
        {
            WitResource[]? origins = _origins;
            if (origins is not null)
            {
                _origins = null;
                foreach (WitResource origin in origins)
                {
                    if (--origin._dependents == 0 && origin._isFinalized)
                    {
                        origin.Release();
                    }
                }
            }
        }
    }

    /// <summary>A resource that the application implements.</summary>
    /// <remarks>
    /// An object that an export returns belongs to the caller. It is kept alive until the caller drops its handle, which calls
    /// <see cref="Dispose(bool)"/>. An object that an export receives as its own has to be disposed.
    /// </remarks>
#if WASI_LIBRARY
    public
#endif
    abstract class WitExportedResource : IDisposable
    {
        // The representation of the resource in the component: a GCHandle, while there is a handle somewhere.
        private nint _representation;
        // The handle, while the component owns it.
        private int _handle;
        private bool _isDisposed;

        /// <summary>Calls the function that creates a handle of the resource.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected abstract int NewHandle(int representation);

        /// <summary>Calls the function that drops a handle of the resource.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected abstract void DropHandle(int handle);

        /// <summary>Returns the handle that passes the ownership of the object to the caller of an export.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int TakeHandle()
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            int handle = _handle;
            if (handle != 0)
            {
                _handle = 0;
                return handle;
            }
            if (_representation != 0)
            {
                throw new InvalidOperationException("The resource already belongs to another component.");
            }
            _representation = GCHandle.ToIntPtr(GCHandle.Alloc(this));
            return NewHandle((int)_representation);
        }

        /// <summary>Returns the object of a representation, which is what a borrowed handle is to the component of the resource.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static WitExportedResource FromRepresentation(int representation) =>
            (WitExportedResource)GCHandle.FromIntPtr(representation).Target!;

        /// <summary>Returns the object of a handle that the component owns from now on.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static WitExportedResource FromHandle(int handle, int representation) => FromHandle(FromRepresentation(representation), handle);

        internal static WitExportedResource FromHandle(WitExportedResource resource, int handle)
        {
            resource._handle = handle;
            return resource;
        }

        /// <summary>Ends an object whose handle was dropped: the "[dtor]" export of the resource.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static void Destroy(int representation)
        {
            WitExportedResource resource = FromRepresentation(representation);
            GCHandle.FromIntPtr(representation).Free();
            resource._representation = 0;
            resource._handle = 0;
            resource.DisposeOnce();
        }

        /// <summary>Releases what the object holds, once.</summary>
        /// <param name="disposing">Whether it is not called by a finalizer.</param>
        protected virtual void Dispose(bool disposing)
        {
        }

        /// <summary>Ends the object, and drops its handle when the component owns it.</summary>
        public void Dispose()
        {
            int handle = _handle;
            if (handle != 0)
            {
                // Calls Destroy.
                _handle = 0;
                DropHandle(handle);
            }
            else
            {
                DisposeOnce();
            }
        }

        private void DisposeOnce()
        {
            if (!_isDisposed)
            {
                _isDisposed = true;
                Dispose(true);
                GC.SuppressFinalize(this);
            }
        }
    }
}
