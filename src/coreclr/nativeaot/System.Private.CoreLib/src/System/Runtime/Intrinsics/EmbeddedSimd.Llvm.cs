// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics
{
    // Pass the addresses of local copies. The native helpers overwrite the first
    // operand and never retain a pointer or cross the ABI with a vector value.
    internal static class EmbeddedSimd
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryAdd<T>(ref Vector128<T> left, ref Vector128<T> right)
        {
#if FEATURE_EMBEDDED_SIMD_FLOAT
            if (typeof(T) == typeof(float))
            {
                AddSingle(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }
#endif
#if FEATURE_EMBEDDED_SIMD_PACKED
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte))
            {
                AddByte(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }

            if (typeof(T) == typeof(short) || typeof(T) == typeof(ushort))
            {
                AddInt16(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }
#endif
#if FEATURE_EMBEDDED_SIMD_NEON
            if (typeof(T) == typeof(int) || typeof(T) == typeof(uint) || typeof(T) == typeof(nint) || typeof(T) == typeof(nuint))
            {
                AddInt32(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }
#endif
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TrySubtract<T>(ref Vector128<T> left, ref Vector128<T> right)
        {
#if FEATURE_EMBEDDED_SIMD_FLOAT
            if (typeof(T) == typeof(float))
            {
                SubtractSingle(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }
#endif
#if FEATURE_EMBEDDED_SIMD_PACKED
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte))
            {
                SubtractByte(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }

            if (typeof(T) == typeof(short) || typeof(T) == typeof(ushort))
            {
                SubtractInt16(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }
#endif
#if FEATURE_EMBEDDED_SIMD_NEON
            if (typeof(T) == typeof(int) || typeof(T) == typeof(uint) || typeof(T) == typeof(nint) || typeof(T) == typeof(nuint))
            {
                SubtractInt32(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }
#endif
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryMultiply<T>(ref Vector128<T> left, ref Vector128<T> right)
        {
#if FEATURE_EMBEDDED_SIMD_FLOAT
            if (typeof(T) == typeof(float))
            {
                MultiplySingle(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }
#endif
#if FEATURE_EMBEDDED_SIMD_NEON
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte))
            {
                MultiplyByte(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }

            if (typeof(T) == typeof(short) || typeof(T) == typeof(ushort))
            {
                MultiplyInt16(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }

            if (typeof(T) == typeof(int) || typeof(T) == typeof(uint) || typeof(T) == typeof(nint) || typeof(T) == typeof(nuint))
            {
                MultiplyInt32(ref Unsafe.As<Vector128<T>, byte>(ref left), ref Unsafe.As<Vector128<T>, byte>(ref right));
                return true;
            }
#endif
            return false;
        }

#if FEATURE_EMBEDDED_SIMD_FLOAT
        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdAddSingle")]
        private static extern void AddSingle(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdSubtractSingle")]
        private static extern void SubtractSingle(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdMultiplySingle")]
        private static extern void MultiplySingle(ref byte left, ref byte right);
#endif
#if FEATURE_EMBEDDED_SIMD_PACKED
        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdAddByte")]
        private static extern void AddByte(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdAddInt16")]
        private static extern void AddInt16(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdSubtractByte")]
        private static extern void SubtractByte(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdSubtractInt16")]
        private static extern void SubtractInt16(ref byte left, ref byte right);
#endif
#if FEATURE_EMBEDDED_SIMD_NEON
        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdAddInt32")]
        private static extern void AddInt32(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdSubtractInt32")]
        private static extern void SubtractInt32(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdMultiplyByte")]
        private static extern void MultiplyByte(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdMultiplyInt16")]
        private static extern void MultiplyInt16(ref byte left, ref byte right);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSimdMultiplyInt32")]
        private static extern void MultiplyInt32(ref byte left, ref byte right);
#endif
    }
}
