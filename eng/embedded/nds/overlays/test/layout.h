// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
#define SLOT_COUNT 2
#define SLOT_BYTES 32
#define MAX_DEPTH 8
#define BANK_COUNT 4
#define ENTRY_COUNT 4
static const bool locked[BANK_COUNT] = {false};
static const Entry entries[] = {{0, 0}, {1, 0}, {2, 0}, {3, 0}};
