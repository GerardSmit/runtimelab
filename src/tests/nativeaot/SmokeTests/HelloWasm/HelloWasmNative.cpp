// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifdef TARGET_WINDOWS
#define DLL_EXPORT extern "C" __declspec(dllexport)
#else
#define DLL_EXPORT extern "C" __attribute((visibility("default")))
#endif

DLL_EXPORT int GetNativeFunctionToCall()
{
    return 1;
}

DLL_EXPORT double NativeIntToDouble(int a)
{
    return a;
}

DLL_EXPORT int GetMemCpyLength()
{
    return 255;
}

// Marked as DirectPInvoke.
DLL_EXPORT int SimpleDirectPInvokeTestFunc(int a)
{
    return a;
}

// NAOT-LLVM: Int128 in the native ABI (TestInt128NativeAbi).
DLL_EXPORT __int128 Int128MulAdd(__int128 a, int b, __int128 c)
{
    return a * b + c;
}

typedef __int128 (*Int128Callback)(int, __int128, double, unsigned __int128);

DLL_EXPORT __int128 CallInt128Callback(Int128Callback callback, __int128 a)
{
    return callback(7, a, 2.5, (unsigned __int128)a << 1);
}

// Also used for the common ABI test.
DLL_EXPORT int CommonStaticFunctionName(int a)
{
    return a;
}
