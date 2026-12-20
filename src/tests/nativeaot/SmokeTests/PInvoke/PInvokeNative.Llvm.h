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
#endif
