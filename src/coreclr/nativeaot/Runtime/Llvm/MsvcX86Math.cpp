// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <math.h>

// LLVM can emit calls to the float functions that the x86 UCRT only defines
// inline. Take their addresses so the compiler emits linkable copies with the
// same COMDAT linkage as copies in other UCRT objects.
#define KEEP_FLOAT(name) auto volatile keep_##name = &name;
KEEP_FLOAT(acosf)
KEEP_FLOAT(asinf)
KEEP_FLOAT(atanf)
KEEP_FLOAT(atan2f)
KEEP_FLOAT(ceilf)
KEEP_FLOAT(cosf)
KEEP_FLOAT(coshf)
KEEP_FLOAT(expf)
KEEP_FLOAT(floorf)
KEEP_FLOAT(fmodf)
KEEP_FLOAT(logf)
KEEP_FLOAT(log10f)
KEEP_FLOAT(modff)
KEEP_FLOAT(sinf)
KEEP_FLOAT(sinhf)
KEEP_FLOAT(sqrtf)
KEEP_FLOAT(tanf)
KEEP_FLOAT(tanhf)
