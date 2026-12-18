// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// TODO-LLVM: replaces newlib's fma, which rounds the product like ARM11 VFP2 VMLA; remove once the
// devkitARM newlib fma is exact. See issue #460.
// ARM11 VFP2 VMLA and newlib's fma round the product before the add.
// Keep the exact 106-bit product and the addend aligned in one 128-bit
// significand. The extra low bits retain cancellation and the sticky bit.
#include <math.h>
#include <stdint.h>

typedef unsigned _BitInt(128) Wide;

static Wide shiftRightSticky(Wide value, unsigned shift)
{
    if (shift >= 128)
        return value != 0;
    Wide high = value >> shift;
    return high | ((high << shift) != value);
}

// Round to nearest, ties to even. The caller supplies the target precision
// and the exponent of the least positive subnormal.
static double fused(double x, double y, double z, int precision, int minExponent)
{
    if (!isfinite(x) || !isfinite(y) || x == 0 || y == 0 || z == 0)
        return x * y + z;
    if (!isfinite(z))
        return z;

    int ex, ey, ez;
    uint64_t mx = (uint64_t)ldexp(frexp(fabs(x), &ex), 53);
    uint64_t my = (uint64_t)ldexp(frexp(fabs(y), &ey), 53);
    uint64_t mz = (uint64_t)ldexp(frexp(fabs(z), &ez), 53);
    int ep = ex + ey;
    int exponent = ep > ez ? ep : ez;
    Wide product = shiftRightSticky(((Wide)mx * my) << 20, exponent - ep);
    Wide addend = shiftRightSticky((Wide)mz << 73, exponent - ez);
    int negative = !!signbit(x) != !!signbit(y);
    Wide sum;
    if (negative == !!signbit(z))
        sum = product + addend;
    else if (product >= addend)
        sum = product - addend;
    else
    {
        sum = addend - product;
        negative = !negative;
    }
    if (!sum)
        return 0;

    // The value is sum * 2^(exponent - 126).
    uint64_t high = (uint64_t)(sum >> 64);
    int bits = high ? 128 - __builtin_clzll(high) : 64 - __builtin_clzll((uint64_t)sum);
    int scale = exponent - 126;
    int discard = bits - precision;
    if (discard < minExponent - scale)
        discard = minExponent - scale;
    if (discard > 127)
        return negative ? -0.0 : 0.0;
    if (discard > 0)
    {
        Wide half = (Wide)1 << (discard - 1);
        Wide remainder = sum & ((half << 1) - 1);
        sum >>= discard;
        sum += remainder > half || (remainder == half && (sum & 1));
        scale += discard;
    }
    double result = ldexp((double)(uint64_t)sum, scale);
    return negative ? -result : result;
}

double fma(double x, double y, double z) { return fused(x, y, z, 53, -1074); }
float fmaf(float x, float y, float z) { return (float)fused(x, y, z, 24, -149); }
