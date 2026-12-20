// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A C host that links the static library of a managed assembly and calls its exports. The runtime starts
// on the first call. The test exits with 100 on success, like the other native smoke tests.

int StaticLibraryAdd(int left, int right);
int StaticLibraryGreetingLength(void);
int StaticLibraryCatch(void);

int main(void)
{
    if (StaticLibraryAdd(40, 2) != 42)
        return 1;

    if (StaticLibraryGreetingLength() != 13)
        return 2;

    if (StaticLibraryCatch() != 7)
        return 3;

    return 100;
}
