// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>
    /// A WIT <c>result</c> that is part of another value. A function that returns one returns the value or throws
    /// <see cref="WitException{TError}"/> instead. <see cref="ValueTuple"/> stands for a missing type.
    /// </summary>
#if WASI_LIBRARY
    public
#endif
    readonly struct WitResult<T, TError>
    {
        private readonly T _value;
        private readonly TError _error;

        private WitResult(bool isOk, T value, TError error)
        {
            IsOk = isOk;
            _value = value;
            _error = error;
        }

        /// <summary>Creates a result with a value.</summary>
        public static WitResult<T, TError> Ok(T value) => new(true, value, default!);

        /// <summary>Creates a result with an error.</summary>
        public static WitResult<T, TError> Err(TError error) => new(false, default!, error);

        /// <summary>Whether there is a value rather than an error.</summary>
        public bool IsOk { get; }

        /// <summary>The value.</summary>
        /// <exception cref="WitException{TError}">The result is an error.</exception>
        public T Value => IsOk ? _value : throw new WitException<TError>(_error);

        /// <summary>The error.</summary>
        /// <exception cref="InvalidOperationException">The result has a value.</exception>
        public TError Error => !IsOk ? _error : throw new InvalidOperationException("The result has a value.");
    }

    /// <summary>A WIT <c>option</c> of an <c>option</c>, for which a nullable type is not enough.</summary>
#if WASI_LIBRARY
    public
#endif
    readonly struct WitOption<T>
    {
        private readonly T _value;

        /// <summary>Creates an option with a value.</summary>
        public WitOption(T value)
        {
            _value = value;
            HasValue = true;
        }

        /// <summary>Whether there is a value.</summary>
        public bool HasValue { get; }

        /// <summary>The value.</summary>
        /// <exception cref="InvalidOperationException">There is no value.</exception>
        public T Value => HasValue ? _value : throw new InvalidOperationException("The option has no value.");
    }
}
