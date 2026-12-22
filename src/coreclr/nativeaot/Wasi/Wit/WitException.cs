// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>The error of a WIT function whose <c>result</c> has no value for it.</summary>
    /// <remarks>
    /// An imported function throws it, and an exported one can throw it to return the error. See <see cref="WitException{TError}"/>
    /// for a <c>result</c> with a value.
    /// </remarks>
#if WASI_LIBRARY
    public
#endif
    class WitException : Exception
    {
        /// <summary>Creates the error.</summary>
        public WitException() : base("The function returned an error.")
        {
        }

        /// <summary>Creates the error with a message, which the other component does not see.</summary>
        public WitException(string message) : base(message)
        {
        }
    }

    /// <summary>The error of a WIT function that returns a <c>result</c>.</summary>
#if WASI_LIBRARY
    public
#endif
    sealed class WitException<TError> : WitException
    {
        /// <summary>Creates the error.</summary>
        public WitException(TError error) => Error = error;

        /// <summary>The value of the error.</summary>
        public TError Error { get; }

        /// <inheritdoc/>
        public override string Message => $"The function returned the error '{Error}'.";
    }
}
