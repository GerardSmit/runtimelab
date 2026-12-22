// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>Marks the class that implements an export of a WIT world, which is a generated interface.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
#if WASI_LIBRARY
    public
#endif
    sealed class WitExportAttribute : Attribute
    {
    }
}
