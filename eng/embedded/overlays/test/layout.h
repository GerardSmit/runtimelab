// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
#define SLOT_COUNT 2
#define SLOT_BYTES 128
#define MAX_DEPTH 8
#define BANK_COUNT 4
#define ENTRY_COUNT 4
#ifdef TEST_PREFETCH
#define PREFETCH_COUNT 1
static const uint16_t prefetch_rules[PREFETCH_COUNT][3] = {{0, 0, 3}};
static const uint16_t prefetch_banks[] = {1, 2, 3};
#endif
#ifdef TEST_PREFIX
#define PREFIX_COUNT 2
static const uint8_t prefix_bank[PREFIX_COUNT] = {0, 1};
#endif
static const bool locked[BANK_COUNT] = {false};
static const unsigned first[BANK_COUNT+1] = {0, 1, 2, 3, 4};
