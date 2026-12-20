/*
 * Source of the self-test of the ExpandI64Shifts plugin (see build-o32-sysroot.sh): 64-bit shifts by an amount that
 * is only known at run time, among them the one that float formatting uses to normalize a mantissa, which puts the
 * highest set bit of x at bit 63 whatever the upper half of x is.
 */
typedef unsigned long long u64;
typedef long long i64;

u64 normalize(u64 x) { return x << __builtin_clzll(x | 1); }
u64 shift_left(u64 x, unsigned n) { return x << (n & 63); }
u64 shift_right(u64 x, unsigned n) { return x >> (n & 63); }
i64 shift_right_arithmetic(i64 x, unsigned n) { return x >> (n & 63); }
