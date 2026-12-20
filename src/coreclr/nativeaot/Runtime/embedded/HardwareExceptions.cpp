// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The embedded platforms have no signals: the kernel ends the process on a fault. Managed code checks for null
// references, division by zero and stack overflow explicitly, so there is nothing to translate.

bool InitializeLlvmHardwareExceptions()
{
    return true;
}

void InitializeLlvmExceptionStack()
{
}

void DestroyLlvmExceptionStack()
{
}
