// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

#include "inlinepolicy.h"

// The policy for the calls in a method, "nullptr" to use the one that the JIT picks by itself.
InlinePolicy* GetLlvmInlinePolicy(Compiler* compiler, bool isPrejitRoot);
