// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <stdarg.h>

DLL_EXPORT double __cdecl SumArgs(int count, ...)
{
    va_list list;
    va_start(list, count);
    double result = va_arg(list, double);
    for (int i = 1; i < count; ++i)
        result += va_arg(list, int);
    va_end(list);
    return result;
}

// The C ABIs of WebAssembly, Unix and x86 let the callee expect small integers that are extended to 32 bits, and
// the compiler uses it: none of these functions narrows its arguments or the result of the callback.
DLL_EXPORT int __cdecl PackSmallIntegers(int8_t a, uint8_t b, int16_t c, uint16_t d)
{
    return (a == -2) + (b == 0x41) * 2 + (c / 2 == 1) * 4 + (d == 0x2345) * 8;
}

DLL_EXPORT int __cdecl CheckSmallResults(int8_t (__cdecl *a)(int), uint8_t (__cdecl *b)(int), int16_t (__cdecl *c)(int),
    uint16_t (__cdecl *d)(int), int value)
{
    return (a(value) == (int8_t)value) + (b(value) == (uint8_t)value) * 2 + (c(value) == (int16_t)value) * 4 +
        (d(value) == (uint16_t)value) * 8;
}

struct IntPair
{
    int32_t x, y;
};

struct FloatWrapper
{
    float value;
};

struct BytePair
{
    uint8_t x, y;
};

struct ByteTriple
{
    uint8_t x, y, z;
};

struct MixedValue
{
    double x;
    int64_t y;
};

struct FloatTriple
{
    float x, y, z;
};

#if defined(_M_IX86) || defined(_M_X64)
DLL_EXPORT FloatTriple __vectorcall TransformVectorCall(FloatTriple first, FloatTriple second, float tail)
{
    return { first.x + second.x, first.y + second.y, first.z + second.z + tail };
}

DLL_EXPORT int __fastcall FastMultiplyAdd(int x, int y, int z)
{
    return x * y + z;
}
#endif

struct LargeValue
{
    int64_t x, y, z;
};

DLL_EXPORT IntPair __stdcall TransformPair(IntPair value, IntPair (__stdcall *callback)(IntPair))
{
    value.x++;
    value = callback(value);
    value.x += 3;
    return value;
}

DLL_EXPORT FloatWrapper __stdcall TransformFloat(FloatWrapper value)
{
    value.value *= 2;
    return value;
}

DLL_EXPORT BytePair __stdcall TransformBytes(BytePair value)
{
    return { value.y, value.x };
}

DLL_EXPORT ByteTriple __stdcall TransformOdd(ByteTriple value, ByteTriple (__stdcall *callback)(ByteTriple))
{
    value.z++;
    return callback(value);
}

DLL_EXPORT int __cdecl ReadSpilledBytes(int a, int b, int c, int d, int e, int f, int g, int h,
    BytePair pair, ByteTriple triple, int tail)
{
    return a + b + c + d + e + f + g + h + pair.x + pair.y + triple.x + triple.y + triple.z + tail;
}

DLL_EXPORT MixedValue __stdcall TransformMixed(MixedValue value)
{
    return { value.x * 2, value.y + 1 };
}

DLL_EXPORT int64_t __stdcall TransformSpilled(int64_t a, int64_t b, int64_t c, int64_t d, int64_t e, int64_t f,
    MixedValue value, double tail,
    int64_t (__stdcall *callback)(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, MixedValue, double))
{
    return callback(a, b, c, d, e, f, value, tail + 1);
}

DLL_EXPORT FloatTriple __stdcall TransformTriple(FloatTriple value)
{
    return { value.y, value.z, value.x };
}

DLL_EXPORT LargeValue __stdcall TransformLarge(LargeValue value)
{
    volatile int64_t* x = &value.x;
    *x = value.x + value.y + value.z;
    return value;
}

#ifdef __SIZEOF_INT128__
DLL_EXPORT __int128 __cdecl Int128MulAdd(__int128 a, int b, __int128 c)
{
    return a * b + c;
}

DLL_EXPORT __int128 __cdecl CallInt128Callback(__int128 (__cdecl *callback)(int, __int128, double, unsigned __int128), __int128 a)
{
    return callback(7, a, 2.5, (unsigned __int128)a << 1);
}
#elif defined(_M_X64) || defined(_M_IX86)
// MSVC has no __int128. Clang passes it on Windows x64 by reference and returns it in XMM0, which is what MSVC does
// for a __m128i. On x86 it is a 16-byte aggregate: on the stack, returned through a hidden pointer.
#ifdef _M_X64
#include <emmintrin.h>
typedef __m128i Int128Value;
#else
typedef struct { uint32_t w[4]; } Int128Value;
#endif

static Int128Value Int128Value_Mul32Add(Int128Value a, int b, Int128Value c)
{
    uint32_t aw[4], cw[4], bw[4], r[4] = {};
    memcpy(aw, &a, 16);
    memcpy(cw, &c, 16);
    for (int i = 0; i < 4; i++)
        bw[i] = i == 0 ? (uint32_t)b : (b < 0 ? 0xFFFFFFFFu : 0);
    for (int i = 0; i < 4; i++)
    {
        uint64_t carry = 0;
        for (int j = 0; i + j < 4; j++)
        {
            uint64_t t = (uint64_t)aw[i] * bw[j] + r[i + j] + carry;
            r[i + j] = (uint32_t)t;
            carry = t >> 32;
        }
    }
    uint64_t carry = 0;
    for (int i = 0; i < 4; i++)
    {
        uint64_t t = (uint64_t)r[i] + cw[i] + carry;
        r[i] = (uint32_t)t;
        carry = t >> 32;
    }
    Int128Value result;
    memcpy(&result, r, 16);
    return result;
}

static Int128Value Int128Value_Shl1(Int128Value a)
{
    uint32_t w[4];
    memcpy(w, &a, 16);
    for (int i = 3; i > 0; i--)
        w[i] = (w[i] << 1) | (w[i - 1] >> 31);
    w[0] <<= 1;
    Int128Value result;
    memcpy(&result, w, 16);
    return result;
}

DLL_EXPORT Int128Value __cdecl Int128MulAdd(Int128Value a, int b, Int128Value c)
{
    return Int128Value_Mul32Add(a, b, c);
}

DLL_EXPORT Int128Value __cdecl CallInt128Callback(Int128Value (__cdecl *callback)(int, Int128Value, double, Int128Value), Int128Value a)
{
    return callback(7, a, 2.5, Int128Value_Shl1(a));
}
#endif
