// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Included in WasmGCHeap's namespace. libWasmGCSimd.o builds the collector with
// -msimd128 and uses the vector loops; libWasmGC.o uses the scalar ones.

// Only read complete groups in this reference series. Stop at the first
// different slot, even if several targets change in the same group.
static uint8_t** SkipEqualSlots(uint8_t** slot, uint8_t** end, uint8_t* target)
{
    static_assert(sizeof(uint8_t*) == 4);
#ifdef __wasm_simd128__
    v128_t repeated = wasm_i32x4_splat((int32_t)(uintptr_t)target);
    while (end - slot >= 16)
    {
        v128_t a = wasm_v128_xor(wasm_v128_load(slot), repeated);
        v128_t b = wasm_v128_xor(wasm_v128_load(slot + 4), repeated);
        v128_t c = wasm_v128_xor(wasm_v128_load(slot + 8), repeated);
        v128_t d = wasm_v128_xor(wasm_v128_load(slot + 12), repeated);
        if (wasm_v128_any_true(wasm_v128_or(wasm_v128_or(a, b), wasm_v128_or(c, d))))
        {
            // Reuse the differences already in registers. Only the first
            // nonzero vector needs a lane mask. If a, b and c were all
            // zero, the group test guarantees a nonzero mask for d.
            v128_t zero = wasm_i32x4_splat(0);
            if (wasm_v128_any_true(a))
                return slot + __builtin_ctz(wasm_i32x4_bitmask(wasm_i32x4_ne(a, zero)));
            if (wasm_v128_any_true(b))
                return slot + 4 + __builtin_ctz(wasm_i32x4_bitmask(wasm_i32x4_ne(b, zero)));
            if (wasm_v128_any_true(c))
                return slot + 8 + __builtin_ctz(wasm_i32x4_bitmask(wasm_i32x4_ne(c, zero)));
            return slot + 12 + __builtin_ctz(wasm_i32x4_bitmask(wasm_i32x4_ne(d, zero)));
        }
        slot += 16;
    }
    while (end - slot >= 4)
    {
        uint32_t mask = wasm_i32x4_bitmask(wasm_i32x4_ne(wasm_v128_load(slot), repeated));
        if (mask)
            return slot + __builtin_ctz(mask);
        slot += 4;
    }
#else
    uint64_t repeated = (uintptr_t)target * UINT64_C(0x100000001);
    // Amortize the bounds check across six unaligned Wasm loads. Use
    // pairs below to finish a partial group or find the first mismatch.
    while (end - slot >= 12)
    {
        uint64_t words[6];
        memcpy(words, slot, sizeof(words));
        if ((words[0] ^ repeated) | (words[1] ^ repeated) | (words[2] ^ repeated) |
            (words[3] ^ repeated) | (words[4] ^ repeated) | (words[5] ^ repeated))
            break;
        slot += 12;
    }
    while (end - slot >= 2)
    {
        uint64_t pair;
        memcpy(&pair, slot, sizeof(pair));
        if (pair != repeated)
            break;
        slot += 2;
    }
#endif
    while (slot < end && *slot == target)
        ++slot;
    return slot;
}

static size_t NextDirtyCard(const uint8_t* table, size_t card, size_t lastCard)
{
#ifdef __wasm_simd128__
    while (card + 16 <= lastCard + 1)
    {
        v128_t cards = wasm_v128_load(table + card);
        if (wasm_v128_any_true(cards))
        {
            uint32_t dirty = wasm_i8x16_bitmask(wasm_i8x16_ne(cards, wasm_i8x16_splat(0)));
            return card + __builtin_ctz(dirty);
        }
        card += 16;
    }
#endif
    // Wasm permits unaligned little-endian loads. Skip clean groups with
    // one load, stopping at the last card even at the end of the table.
    while (card + sizeof(uint64_t) <= lastCard + 1)
    {
        uint64_t bits;
        memcpy(&bits, table + card, sizeof(bits));
        if (bits)
            return card + __builtin_ctzll(bits) / 8;
        card += sizeof(bits);
    }
    while (card <= lastCard && !table[card])
        ++card;
    return card;
}
